using M365Graph;
using WinBackground;

namespace WorkLocation.Tests;

/// <summary>The machine's wakes, made up: the last wake and no logon.</summary>
internal sealed class FakeWakes(Func<DateTime?> wake) : IWakeSource
{
    public DateTime? LastWakeUtc() => wake();
    public DateTime? LogonUtc() => null;
}

/// <summary>Settling.Window is one per process (from settle_minutes), so these run on their own.</summary>
[CollectionDefinition("Settling", DisableParallelization = true)]
public sealed class SettlingCollection;

/// <summary>A run just after a wake or logon (background-tools-lib's Settle): a network or sign-in failure is tried
/// again quietly within settle_minutes, and counted only once they've passed.</summary>
[Collection("Settling")]
public sealed class SettleTests : IDisposable
{
    /// <summary>For tests that aren't about settling: never a window, whatever the machine did a moment ago.</summary>
    internal static readonly SettleOptions Off = new() { Window = TimeSpan.Zero };

    private readonly string dir = Path.Combine(Path.GetTempPath(), "calendar-work-location-settle-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCalendar calendar = new();
    private DateTime utc = new(2026, 11, 23, 8, 0, 0, DateTimeKind.Utc);
    private readonly List<TimeSpan> waits = [];
    private readonly List<string> notes = [];

    private const string Settings = """
        time_zone = "GMT Standard Time"
        weeks_ahead = 1
        [office]
        title = "Working from SBP"
        [remote]
        title = "Working from home"

        """;

    public SettleTests()
    {
        Directory.CreateDirectory(dir);
        calendar.Week("2026-11-23", "remote");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(dir, true);
        }
        catch (IOException)
        {
        }
    }

    private string Log => File.Exists(Path.Combine(dir, "wl.log")) ? File.ReadAllText(Path.Combine(dir, "wl.log")) : "";

    /// <param name="sleep">Asleep this long in the first wait (the machine's clock runs on, its time awake doesn't, and
    /// the System log has the wake at its end); the run's time is then an AwakeClock's, as a scheduled run's is.</param>
    private (int Code, string Err) Run(string settings, DateTime? wokeUtc = null, int clearAfter = int.MaxValue, bool taskLimit = false,
        TimeSpan? sleep = null)
    {
        var path = Path.Combine(dir, "config.toml");
        File.WriteAllText(path, $"log_file = '{dir}\\wl.log'\nstate_file = '{dir}\\state.json'\n" + settings + Settings);
        var errors = new StringWriter();
        var woke = wokeUtc ?? utc.AddMinutes(-1);
        var elapsed = TimeSpan.Zero;
        var monotonic = TimeSpan.Zero;
        using var clock = new AwakeClock(() => monotonic, tick: TimeSpan.Zero);
        var settling = new Settling(new FakeWakes(() => woke), () => utc, TimeSpan.Zero);
        Task Delay(TimeSpan wait, CancellationToken cancel)
        {
            waits.Add(wait);
            if (sleep is { } asleep && waits.Count == 1)
            {
                utc += asleep;
                monotonic += asleep;
                woke = utc;
            }
            for (var second = TimeSpan.Zero; second < wait; second += TimeSpan.FromSeconds(1))
            {
                monotonic += TimeSpan.FromSeconds(1);
                _ = clock.Elapsed;   // the clock's own tick
            }
            utc += wait;
            elapsed += wait;
            if (waits.Count >= clearAfter)
                calendar.Fail = null;
            return Task.CompletedTask;
        }
        var code = Cli.Run(["--config", path, "run"], new CliHost
        {
            Out = new StringWriter(), Err = errors, Env = _ => null, Now = () => new DateTime(2026, 11, 23, 8, 0, 0), Lock = false,
            Calendar = _ => calendar, Notify = (title, lines) => notes.Add(title + ": " + string.Join(" | ", lines)),
            Settle = taskLimit
                ? Cli.RunSettle(Cli.TaskTimeLimit, sleep is null ? () => elapsed : () => clock.Elapsed, settling, Delay)
                : new SettleOptions { What = "run", Settling = settling, Delay = Delay },
        });
        return (code, errors.ToString());
    }

    [Fact]
    public void A_run_that_slept_85_minutes_mid_retry_is_settled_from_the_new_wake_not_failed()
    {
        // 3 Dec 2026, 18:05: a run started in a battery-budget blip, failed, slept 85 minutes in its 15-second wait,
        // and on waking got "no such host": logged "run failed" and counted, because the guard's Stopwatch counted the
        // sleep. 0.10.5: the guard counts time awake (as Task Scheduler's limit does) and Settle settles again from the
        // new wake.
        calendar.Fail = new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known. (graph.microsoft.com:443)");
        var (code, error) = Run("", wokeUtc: utc.AddSeconds(-4), clearAfter: 2, taskLimit: true, sleep: TimeSpan.FromMinutes(85));
        Assert.True(code == 0, error);
        Assert.Equal([TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)], waits);
        Assert.Contains("settle: the machine slept during the retries and woke at", Log);
        Assert.Contains("settle: run worked on try 3", Log);
        Assert.DoesNotContain("run failed:", Log);
        Assert.Empty(notes);
        Assert.NotEmpty(calendar.Writes);
    }

    [Fact]
    public void A_network_failure_just_after_waking_is_retried_quietly_and_the_run_goes_through()
    {
        calendar.Fail = new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known. (login.microsoftonline.com:443)");
        var (code, error) = Run("", clearAfter: 2);
        Assert.True(code == 0, error);
        Assert.Equal([TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)], waits);
        Assert.Contains("settle: held, not notified: run failed", Log);
        Assert.Contains("settle: run worked on try 3", Log);
        Assert.DoesNotContain("run failed:", Log);
        Assert.Empty(notes);
        Assert.NotEmpty(calendar.Writes);
    }

    [Fact]
    public void Graph_throttling_just_after_waking_is_held_through_the_runs_own_classification()
    {
        // Every tool runs at once on a wake, and Graph throttles the burst (3 Dec 2026). RunSettle's Classify (the
        // task's time limit) still goes through Transient.Kind, so a 429 is held like the network.
        calendar.Fail = new GraphRequestException(System.Net.HttpStatusCode.TooManyRequests, "GET", "/me/calendarView",
            "{\"error\":{\"code\":\"ApplicationThrottled\"}}");
        var (code, error) = Run("", clearAfter: 2, taskLimit: true);
        Assert.True(code == 0, error);
        Assert.Equal([TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)], waits);
        Assert.Contains("settle: held, not notified: run failed", Log);
        Assert.Contains("(throttled:", Log);
        Assert.Contains("settle: run worked on try 3", Log);
        Assert.DoesNotContain("run failed:", Log);
        Assert.Empty(notes);
        Assert.NotEmpty(calendar.Writes);
    }

    [Fact]
    public void A_sign_in_still_failing_after_the_window_is_notified_once_with_when_it_started()
    {
        calendar.Fail = new SignInNeededException("No cached sign-in.");
        var (code, _) = Run("");
        Assert.Equal(2, code);
        Assert.True(utc >= new DateTime(2026, 11, 23, 8, 4, 0, DateTimeKind.Utc), "kept trying until the window had passed");
        Assert.Contains("run failed: SignInNeededException: No cached sign-in. (also failing since", Log);
        var note = Assert.Single(notes);
        Assert.Contains("No cached sign-in. (also failing since", note);
    }

    [Fact]
    public void Retries_stop_in_time_for_the_last_try_to_finish_inside_the_tasks_time_limit()
    {
        // The task stops a run after 5 minutes: nothing is held once 3 minutes (less the next wait) have gone.
        calendar.Fail = new SignInNeededException("No cached sign-in.");
        var (code, _) = Run("settle_minutes = 10\n", taskLimit: true);
        Assert.Equal(2, code);
        Assert.Equal([15, 30, 30, 30, 30, 30], waits.Select(w => (int)w.TotalSeconds));
        Assert.Contains("run failed: SignInNeededException: No cached sign-in. (also failing since", Log);
        Assert.Single(notes);
    }

    [Fact]
    public void Outside_the_window_a_failure_is_counted_at_once_and_settle_minutes_0_turns_it_off()
    {
        calendar.Fail = new HttpRequestException(HttpRequestError.NameResolutionError, "no network");
        var (code, _) = Run("", wokeUtc: utc.AddMinutes(-20));
        Assert.Equal(1, code);
        Assert.Empty(waits);
        Assert.Contains("run failed: HttpRequestException: no network", Log);

        (code, _) = Run("settle_minutes = 0\n");
        Assert.Equal(1, code);
        Assert.Empty(waits);
    }

    [Fact]
    public void Settle_minutes_out_of_range_is_a_settings_error()
    {
        var (code, error) = Run("settle_minutes = 61\n");
        Assert.Equal(2, code);
        Assert.Contains("settle_minutes should be a whole number of minutes from 0 to 60", error);
    }
}
