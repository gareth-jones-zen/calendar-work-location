using System.Text.Json.Nodes;
using WinBackground;

namespace WorkLocation.Tests;

/// <summary>The outbound guard's kit tier beside a test's settings, as the kit writes it (without it a run writes
/// nothing).</summary>
internal static class Guard
{
    public static void KitTier(string settingsPath) =>
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(settingsPath)!, "outbound-guard-kit.toml"), BackgroundTools.Outbound.OutboundGuard.KitTierText);
}

/// <summary>The write door: the pause (held and counted once a pause, written on resume, by hand under soft and hard,
/// unreadable) and the outbound guard on entries' titles, with the fixture term never in any output. Made-up names and
/// terms only.</summary>
public sealed class GateTests : IDisposable
{
    private const string Term = "Bluebell";
    private const string Alias = "code name A";

    private readonly string dir = TestTemp.NewFolder("gates");
    private readonly FakeCalendar calendar = new();
    private readonly DateTime now = new(2026, 11, 23, 8, 0, 0);   // a Monday

    private const string Settings = """
        time_zone = "GMT Standard Time"
        weeks_ahead = 1
        pause_file = "pause.json"
        journal_file = "journal.jsonl"
        org_domains = ["example.com"]
        [office]
        title = "Working from the office"
        [remote]
        title = "Working from home"
        [elsewhere]
        subjects = '\b(conference|examplecon)\b'
        [review]
        file = "pending.json"
        source = "calendar-work-location"
        """;

    private const string OwnerTier = """
        [[term]]
        alias = "code name A"
        term = "Bluebell"
        heard = ["blue bell"]
        why = "A made-up need-to-know term for the tests"
        """;

    public GateTests()
    {
        File.WriteAllText(Path.Combine(dir, "outbound-guard.toml"), OwnerTier);
        calendar.Week("2026-11-23", "remote", "remote", "office", "remote", "remote");
    }

    public void Dispose() => TestTemp.Delete(dir);

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        var path = Path.Combine(dir, "config.toml");
        File.WriteAllText(path, $"log_file = '{dir}\\wl.log'\nstate_file = '{dir}\\state.json'\n" + Settings);
        Guard.KitTier(path);
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var notes = new List<string>();
        var code = Cli.Run(["--config", path, .. args], new CliHost
        {
            Out = output, Err = errors, Env = _ => null, Now = () => now, Calendar = _ => calendar, Lock = false,
            Notify = (title, lines) => notes.Add(title + ": " + string.Join(" | ", lines)), Settle = SettleTests.Off,
        });
        return (code, output + string.Concat(notes.Select(n => $"NOTIFIED {n}\n")), errors.ToString());
    }

    private string PausePath => Path.Combine(dir, "pause.json");

    private DateTimeOffset At => new(now, TimeSpan.Zero);   // November: GMT

    private void Pause(bool hard = false) => PauseFile.Pause(PausePath, null, At.AddHours(-1), reason: "a test", hard: hard);

    private List<JsonObject> Items(string source, string type)
    {
        var file = Path.Combine(dir, "pending.json");
        return File.Exists(file)
            ? (JsonNode.Parse(File.ReadAllText(file))!["items"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(i => i["source"]?.ToString() == source && i["type"]?.ToString() == type).ToList()
            : [];
    }

    private string Read(string name) => File.Exists(Path.Combine(dir, name)) ? File.ReadAllText(Path.Combine(dir, name)) : "";

    [Fact]
    public void Capabilities_names_the_pause_and_the_guard()
    {
        var (code, output, _) = Run("capabilities");
        Assert.Equal(0, code);
        Assert.Equal("pause\noutbound-guard\n", output);
    }

    [Fact]
    public void Paused_a_run_writes_nothing_counts_each_entry_once_and_writes_on_resume()
    {
        Pause();
        var (code, output, _) = Run("run");
        Assert.Equal(0, code);
        Run("run");
        Run("run");
        Assert.Empty(calendar.Writes);
        Assert.Contains("0 added, 0 updated, 0 removed, 0 unchanged, 3 held while paused", output);
        var held = Assert.Single(Items("pause", "held"));
        Assert.Equal("calendar-work-location: 3 work-location entries held while paused", held["title"]!.ToString());   // three runs, three entries

        PauseFile.Resume(PausePath, null, At);
        Assert.Equal(0, Run("run").Code);
        Assert.Equal(["create 2026-11-23/2026-11-24 Working from home free", "create 2026-11-25 Working from the office free",
            "create 2026-11-26/2026-11-27 Working from home free"], calendar.Writes);
        Assert.DoesNotContain("paused_held", Read("state.json"));
    }

    [Fact]
    public void Paused_a_removal_is_held_too()
    {
        Run("run");
        calendar.Writes.Clear();
        calendar.Items.Add(FakeCalendar.Event("Holiday (Example Role)", "2026-11-27T00:00", "2026-11-27T23:59"));
        Pause();
        Run("run");
        Assert.Empty(calendar.Writes);
        Assert.Contains("work-location entry", Assert.Single(Items("pause", "held"))["title"]!.ToString());
    }

    [Fact]
    public void Plan_says_a_run_would_be_held()
    {
        Pause();
        var (code, output, _) = Run("plan");
        Assert.Equal(0, code);
        Assert.StartsWith("Paused (all) since 07:00, until resumed: a test: held, nothing sent. A run writes nothing while it lasts.", output);
        Assert.Empty(Items("pause", "held"));
    }

    [Fact]
    public void Remove_by_hand_goes_through_a_soft_pause_and_stops_at_a_hard_one()
    {
        Run("run");
        calendar.Writes.Clear();
        Pause(hard: true);
        var (code, _, error) = Run("remove");
        Assert.Equal(2, code);
        Assert.Contains("`right-hand resume` first", error);
        Assert.Empty(calendar.Writes);

        PauseFile.Resume(PausePath, null, At);
        Pause();
        var (soft, output, _) = Run("remove");
        Assert.Equal(0, soft);
        Assert.Single(output.Split('\n'), l => l.Contains("this goes because you ran it by hand"));   // said once
        Assert.Equal(3, calendar.Writes.Count);
        Assert.Empty(Items("pause", "held"));
    }

    [Fact]
    public void A_pause_file_that_wont_read_holds_everything()
    {
        Run("run");
        calendar.Writes.Clear();
        calendar.Plan.Clear();
        calendar.Week("2026-11-23", "office", "office", "office", "office", "office");
        File.WriteAllText(PausePath, "{ not json");
        Run("run");
        Assert.Empty(calendar.Writes);
        Assert.Contains("can't be read", Assert.Single(Items("pause", "held"))["title"]!.ToString());
        Assert.Equal(2, Run("remove").Code);   // by hand too: fail closed
        Assert.Empty(calendar.Writes);
    }

    [Fact]
    public void A_title_naming_a_term_is_held_raised_once_and_never_printed()
    {
        calendar.Items.Add(FakeCalendar.Event($"{Term} examplecon", "2026-11-25T00:00", "2026-11-26T00:00", allDay: true, showAs: "free"));
        var (code, output, error) = Run("run");
        Assert.Equal(0, code);
        Run("run");
        Assert.DoesNotContain(calendar.Writes, w => w.Contains("2026-11-25"));
        Assert.Equal(2, calendar.Writes.Count);   // the other days are written
        Assert.Contains("1 held by the outbound guard", output);
        var held = Assert.Single(Items("outbound", "held"));
        Assert.Contains($"need-to-know {Alias}", held["title"]!.ToString());

        var (_, plan, _) = Run("plan");
        Assert.Contains($"At [{Alias}] examplecon", plan);
        var everything = output + error + plan + Read("wl.log") + Read("journal.jsonl") + Read("pending.json") + Read("state.json");
        Assert.DoesNotContain(Term, everything, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_removal_after_a_held_entry_waits()
    {
        // Two one-day entries at home (Monday, Tuesday); then both days at a conference whose title the guard holds: the
        // entry for both would take over Monday's and remove Tuesday's. The update is held, so the removal waits too.
        Run("plan");
        var config = Config.Load(Path.Combine(dir, "config.toml"), _ => null);
        calendar.Items.Add(FakeCalendar.Owned("mon", Planner.Body(config, config.Remote, new DateOnly(2026, 11, 23), null)));
        calendar.Items.Add(FakeCalendar.Owned("tue", Planner.Body(config, config.Remote, new DateOnly(2026, 11, 24), null)));
        calendar.Items.Add(FakeCalendar.Event($"{Term} examplecon", "2026-11-23T00:00", "2026-11-25T00:00", allDay: true, showAs: "free"));
        var (_, output, _) = Run("run");
        Assert.DoesNotContain(calendar.Writes, w => w.StartsWith("delete", StringComparison.Ordinal) || w.Contains("2026-11-23"));
        Assert.Contains("2 held by the outbound guard", output);
        Assert.Contains("waits, as an entry before it was held by the outbound guard", Read("wl.log"));
    }

    [Fact]
    public void Without_the_kit_tier_a_run_writes_nothing_and_says_so()
    {
        var path = Path.Combine(dir, "config.toml");
        File.WriteAllText(path, $"log_file = '{dir}\\wl.log'\nstate_file = '{dir}\\state.json'\n" + Settings);
        File.Delete(Path.Combine(dir, "outbound-guard-kit.toml"));
        var output = new StringWriter();
        var errors = new StringWriter();
        var notes = new List<string>();
        var code = Cli.Run(["--config", path, "run"], new CliHost
        {
            Out = output, Err = errors, Env = _ => null, Now = () => now, Calendar = _ => calendar, Lock = false,
            Notify = (title, _) => notes.Add(title), Settle = SettleTests.Off,
        });
        Assert.Equal(1, code);
        Assert.Contains("outbound-guard-kit.toml", errors.ToString());
        Assert.Empty(calendar.Writes);
        Assert.Single(notes);   // a safety stop is notified at once
    }

    [Fact]
    public void Config_writes_the_kit_tier_beside_a_new_settings_file()
    {
        var folder = TestTemp.NewFolder("config-guard");
        try
        {
            var path = Path.Combine(folder, "config.toml");
            var output = new StringWriter();
            Assert.Equal(0, Cli.Run(["--config", path, "config"], new CliHost { Out = output, Err = new StringWriter(), Env = _ => null }));
            Assert.Equal(BackgroundTools.Outbound.OutboundGuard.KitTierText, File.ReadAllText(Path.Combine(folder, "outbound-guard-kit.toml")));
            Assert.Contains("kit tier", output.ToString());
        }
        finally
        {
            TestTemp.Delete(folder);
        }
    }
}
