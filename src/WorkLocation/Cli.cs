using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using BackgroundTools.WriteDoor;
using M365Graph;
using WinBackground;

namespace WorkLocation;

/// <summary>Everything the command line touches outside itself, so tests can give it fakes.</summary>
public sealed class CliHost
{
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
    public Func<string, string?> Env { get; init; } = Config.Environment;
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;
    public Func<Config, ICalendar> Calendar { get; init; } = config => new GraphCalendar(GraphCalendar.Client(config), config.TimeZone);
    public Action<Config> SignIn { get; init; } = config =>
        GraphCalendar.Client(config).TokenAsync(GraphCalendar.Scopes, true).GetAwaiter().GetResult();
    public Action<string, IEnumerable<string>> Notify { get; init; } = Toast.Notify;
    public Func<ITask> Task { get; init; } = () => new ScheduledTask(Cli.TaskName,
        "Puts an all-day entry in your calendar for where you're working each day (calendar-work-location run).");
    public string ProgramDir { get; init; } = AppContext.BaseDirectory;
    public bool Lock { get; init; } = true;
    /// <summary>How a run retries just after a wake or logon (background-tools-lib's Settle): the machine's own wakes,
    /// within the task's time limit.</summary>
    public SettleOptions Settle { get; init; } = Cli.RunSettle(Cli.TaskTimeLimit);
}

/// <summary>calendar-work-location: an all-day entry in your calendar for each working day, saying where you're working, from
/// your work plan and calendar. Exit codes: 0 done; 1 failed; 2 settings, arguments or sign-in.</summary>
public static class Cli
{
    public const string Prog = "calendar-work-location";
    public const string TaskName = "calendar-work-location run";
    public const string BackgroundExe = "calendar-work-location-background.exe";

    private const string Usage = "usage: calendar-work-location [-h] [--version] [--config CONFIG] {plan,run,remove,autostart,sign-in,config,capabilities} ...";

    // Explicit "\n" throughout (a raw literal would take the .cs file's line endings).
    public const string Help =
        Usage + "\n\n" +
        "calendar-work-location: an all-day entry in your Outlook calendar for each working day, saying where you're working\n" +
        "(\"Working from home\", \"Working from the office\", \"At <conference>\"), from your work plan and your calendar.\n" +
        "It changes only the entries it wrote.\n\n" +
        "    calendar-work-location plan               each day: where you are, why, and what a run would change\n" +
        "    calendar-work-location run                make the calendar match (--dry-run: say what, change nothing)\n" +
        "    calendar-work-location remove             take out its entries from today on (--dry-run)\n" +
        "    calendar-work-location autostart on       run every few minutes and at logon (off, restart, status)\n" +
        "    calendar-work-location sign-in            sign in to Microsoft (once; opens a browser)\n" +
        "    calendar-work-location config             create the settings file (if missing) and say where it is\n" +
        "    calendar-work-location capabilities       what this version honours: pause, outbound-guard\n\n" +
        "options:\n" +
        "  -h, --help       show this help message and exit\n" +
        "  --version        show program's version number and exit\n" +
        "  --config CONFIG  settings file (default %APPDATA%\\calendar-work-location\\config.toml)\n";

    private static readonly string[] Commands = ["plan", "run", "remove", "autostart", "sign-in", "config", "capabilities"];
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    public static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    internal sealed class Options
    {
        public string? Config;
        public string Command = "";
        public List<string> Args = [];
        public bool DryRun;
    }

    private sealed class ArgumentsException(string message) : Exception(message);

    /// <summary>A run that stopped itself rather than write something that looks wrong.</summary>
    public sealed class SafetyStop(string message) : Exception(message);

    /// <summary>How long the scheduled task lets a run take before Task Scheduler stops it.</summary>
    public static readonly TimeSpan TaskTimeLimit = TimeSpan.FromMinutes(5);

    /// <summary>Settle's options for a run: no try is held once the run has gone on for two minutes less than the task's
    /// time limit (less the next wait), so the last try, and its notification, finish before Task Scheduler stops the run.
    /// Without it a failure that lasts the whole settling window (an expired sign-in at logon) could be stopped
    /// mid-run and never notified. The run's time is its time awake, as Task Scheduler's limit is (0.10.5,
    /// background-tools-lib's SettleOptions.ForRun and AwakeClock): on 3 Dec 2026 a run slept 85 minutes in the
    /// middle of its retries, a Stopwatch counted them, and a passing "no such host" on waking was notified.</summary>
    /// <param name="elapsed">The run's time awake so far; an AwakeClock started now when null (tests give their own).</param>
    public static SettleOptions RunSettle(TimeSpan taskLimit, Func<TimeSpan>? elapsed = null, Settling? settling = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        SettleOptions.ForRun(taskLimit, "run", elapsed, settling, delay);

    public static int Run(IReadOnlyList<string> argv, CliHost? host = null)
    {
        host ??= new CliHost();
        Options options;
        try
        {
            var parsed = Parse(argv, host);
            if (parsed is null)
                return 0;
            options = parsed;
        }
        catch (ArgumentsException error)
        {
            host.Err.WriteLine(Usage);
            host.Err.WriteLine($"{Prog}: error: {error.Message}");
            return 2;
        }

        Config? config = null;
        try
        {
            if (options.Command == "config")
            {
                var created = WorkLocation.Config.CreateDefault(options.Config ?? host.Env(WorkLocation.Config.EnvConfig), host.Env);
                host.Out.WriteLine(created);
                if (WorkLocation.Config.EnsureGuardKitTier(created) is { } kit)
                    host.Out.WriteLine($"Wrote the outbound guard's kit tier beside it: {kit}");
                return 0;
            }
            if (options.Command == "capabilities")
            {
                // For right-hand's pause status: the tools that honour the pause, and those whose writes run the guard.
                foreach (var capability in WriteDoor.Capabilities)
                    host.Out.WriteLine(capability);
                return 0;
            }
            config = WorkLocation.Config.Load(options.Config, host.Env);
            switch (options.Command)
            {
                case "sign-in":
                    host.SignIn(config);
                    host.Out.WriteLine("Signed in.");
                    return 0;
                case "autostart":
                    return Autostart(config, options.Args[0], host);
            }
            var loaded = config;
            int Work()
            {
                // The lock is taken inside, so it's free while Settle waits between tries.
                using var held = host.Lock ? Locks.Exclusive("calendar-work-location-" + Locks.Key(loaded.Path), 300) : null;
                return options.Command switch
                {
                    "plan" => Apply(loaded, host, dryRun: true, show: true),
                    "run" => Apply(loaded, host, options.DryRun, show: options.DryRun),
                    _ => Remove(loaded, host, options.DryRun),
                };
            }
            // A run just after a wake or logon that fails on the network or the sign-in is tried again quietly (after
            // 15 s, then every 30 s) until settle_minutes have passed, and only then counted as a failure.
            var code = options.Command == "run" && !options.DryRun
                ? Settle.Run(Work, Logger.Create(config.LogFile, null, clock: host.Now), host.Settle)
                : Work();
            if (options.Command == "run" && !options.DryRun)
                ForgetFailure(config);
            return code;
        }
        catch (Exception error) when (error is UsageException or SignInNeededException)
        {
            host.Err.WriteLine(error.Message);
            if (options.Command == "run" && config is not null && !options.DryRun)
                Failed(config, host, error);
            return 2;
        }
        catch (Exception error)
        {
            host.Err.WriteLine(error is SafetyStop ? error.Message : $"{error.GetType().Name}: {error.Message}");
            if (options.Command == "run" && config is not null && !options.DryRun)
                Failed(config, host, error);
            return 1;
        }
    }

    private static (DateOnly First, DateOnly Last) Period(Config config, CliHost host)
    {
        var today = DateOnly.FromDateTime(host.Now());
        return config.MonthsAhead is { } months
            ? (today, today.AddMonths(months))
            : (today, today.AddDays(Math.Max(1, config.WeeksAhead * 7) - 1));
    }

    private static int Apply(Config config, CliHost host, bool dryRun, bool show)
    {
        var log = dryRun ? (_ => { }) : Logger.Create(config.LogFile, null, clock: host.Now);
        if (!config.Enabled)
        {
            host.Out.WriteLine("Switched off (enabled = false in the settings): nothing done. `calendar-work-location remove` takes its entries out.");
            return 0;
        }
        if (config.DeprecatedScheduleKeys.Count > 0)
            log($"settings: {string.Join(" and ", config.DeprecatedScheduleKeys)} at the top level are deprecated: move them to [schedule]");
        foreach (var note in config.LeaveNotes)
            log(note);
        if (!dryRun && !config.Schedule.IsActive(host.Now(), out var why))
        {
            host.Out.WriteLine($"Outside the [schedule] ({why}): nothing done.");
            return 0;
        }
        var (first, last) = Period(config, host);
        var week = config.JoinDays == JoinDays.Week;
        if (week)
            last = Planner.EndOfWeek(last);   // the last week's entries written whole, not grown a day at a time
        var calendar = host.Calendar(config);
        var workPlan = calendar.WorkPlan(first, last);
        var events = calendar.Events(first, last);
        // An entry of its own reaching past the period (the period was shortened since, or join_days changed) is planned to
        // its last day, so its days are decided rather than dropped.
        var reach = events.Where(e => e.OwnedDay is not null && e.OwnedDay <= last && e.OwnedLast > last)
            .Select(e => e.OwnedLast!.Value).DefaultIfEmpty(last).Max();
        if (reach > last)
        {
            last = reach < last.AddDays(7) ? reach : last.AddDays(7);
            workPlan = calendar.WorkPlan(first, last);
            events = calendar.Events(first, last);
        }
        var plans = Planner.Plan(config, workPlan, events, first, last);
        // The write door: the pause, then the outbound guard on each entry's title (it can quote one of your events).
        var gates = Gates.Open(config, host.Now, log);
        var safe = gates.Safe;

        var weekdays = Enumerable.Range(0, last.DayNumber - first.DayNumber + 1)
            .Count(n => first.AddDays(n).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
        if (workPlan.Count == 0 && weekdays > 0 && plans.Any(p => p.Action == Action.Delete))
            throw new SafetyStop($"Your work plan came back empty for {first:dd/MM} to {last:dd/MM}, so nothing was changed "
                                 + "(it would have removed entries). Set one in Outlook, or turn calendar-work-location off.");
        // An entry merged into a longer one isn't counted: each of its days keeps an entry.
        var deletes = plans.Count(p => p.Action == Action.Delete && !p.Merged);
        if (deletes > config.MaxDeletes)
            throw new SafetyStop($"A run would remove {deletes} entries, more than max_deletes ({config.MaxDeletes}), so nothing was "
                                 + "changed. Check `calendar-work-location plan`; raise max_deletes if it's right.");

        if (show)
        {
            // A pause holds a run's writes: said first.
            if (gates.Pause().Note(Actor.Auto, Gates.Offset(config, host.Now()), config.TimeZone) is { } paused)
                host.Out.WriteLine(paused + " A run writes nothing while it lasts.");
            var width = plans.Max(p => Planner.Span(p.First, p.Last).Length);
            foreach (var p in plans)
                host.Out.WriteLine(safe(Line(p, dryRun, width)));
        }
        // The guard fails closed: with its settings unreadable, nothing is written, and the run fails (notified at once).
        if (!dryRun && gates.GuardProblem is { } problem && plans.Any(p => p.Action is Action.Create or Action.Update))
            throw new SafetyStop($"Nothing was changed: {problem}.");
        var state = dryRun ? null : LoadState(config.StateFile);
        var held = new Dictionary<HoldReason, int>();

        // One entry a day: removals, updates, then additions. Joined: updates and additions first, so no day is left
        // without an entry part way through, then removals (an unconfirmed addition stops the run before them, and the
        // next run reads the calendar back).
        int Order(Action a) => week
            ? a == Action.Update ? 0 : a == Action.Create ? 1 : 2
            : a == Action.Delete ? 0 : a == Action.Update ? 1 : 2;
        var counts = new Dictionary<Action, int>();
        foreach (var p in plans.OrderBy(p => Order(p.Action)))
        {
            if (p.Action is Action.Keep or Action.Skip)
                continue;
            if (dryRun)
            {
                counts[p.Action] = counts.GetValueOrDefault(p.Action) + 1;
                continue;
            }
            // A removal after an entry the guard held waits too: its days may be meant for that entry.
            if (p.Action == Action.Delete && held.ContainsKey(HoldReason.Findings))
            {
                held[HoldReason.Findings]++;
                log($"{p.Action.ToString().ToLowerInvariant()} {Planner.LogSpan(p.First, p.Last)}: waits, as an entry before it was held by the outbound guard");
                continue;
            }
            // One door per write, right before it: the same rules, whether the task runs them or you do.
            var key = $"{p.Action.ToString().ToLowerInvariant()} {Planner.LogSpan(p.First, p.Last)} {p.Where.ToString().ToLowerInvariant()}";
            var pass = p.Action == Action.Delete ? gates.Removal(Actor.Auto, key, state!) : gates.Entry(Actor.Auto, p.Want!, key, state!);
            if (!pass.Go)
            {
                var reason = pass.Reason is HoldReason.PauseUnreadable ? HoldReason.Paused : pass.Reason;
                held[reason] = held.GetValueOrDefault(reason) + 1;
                continue;
            }
            try
            {
                var item = Write(calendar, p, log, safe);
                Activity.Changed(config, host.Now, log, p, item, safe: safe);
                counts[p.Action] = counts.GetValueOrDefault(p.Action) + 1;
            }
            catch (GraphDeliveryUnknownException)
            {
                // It may have landed: not sent again. The next run reads the calendar back by the stamp, so it is
                // kept if it did, and written if it didn't. The run stops here and fails, through Failed.
                log($"couldn't confirm: {p.Action.ToString().ToLowerInvariant()} {Planner.LogSpan(p.First, p.Last)} \"{safe((string?)p.Want?["subject"] ?? p.Have?.Subject ?? "")}\" "
                    + "may have gone; not sent again, and the next run reads the calendar back to check");
                Activity.Changed(config, host.Now, log, p, p.Have?.Id, unconfirmed: true, safe: safe);
                SaveState(config.StateFile, state!);
                throw;
            }
        }
        if (state is not null)
            SaveState(config.StateFile, state);
        var merged = plans.Count(p => p.Action == Action.Delete && p.Merged);
        var summary = $"{first:dd/MM} to {last:dd/MM}: {counts.GetValueOrDefault(Action.Create)} to add, "
                      + $"{counts.GetValueOrDefault(Action.Update)} to update, {counts.GetValueOrDefault(Action.Delete)} to remove"
                      + (merged > 0 ? $" ({merged} merged)" : "") + ", "
                      + $"{plans.Count(p => p.Action == Action.Keep && p.Have is not null)} unchanged"
                      + (held.Count == 0 ? "" : ", " + string.Join(", ", held.OrderBy(h => h.Key).Select(h =>
                          $"{h.Value} held {(h.Key == HoldReason.Paused ? "while paused" : "by the outbound guard")}")));
        if (dryRun)
            host.Out.WriteLine(summary + " (nothing changed)");
        else
        {
            host.Out.WriteLine(summary.Replace(" to add", " added").Replace(" to update", " updated").Replace(" to remove", " removed"));
            log(summary.Replace(" to add", " added").Replace(" to update", " updated").Replace(" to remove", " removed"));
        }
        return 0;
    }

    /// <summary>Makes one entry's change; the entry's id.</summary>
    private static string? Write(ICalendar calendar, EntryPlan p, System.Action<string> log, Func<string, string> safe)
    {
        var days = Planner.LogSpan(p.First, p.Last);
        switch (p.Action)
        {
            case Action.Delete:
                calendar.Delete(p.Have!.Id);
                log(safe($"removed {days} \"{p.Have.Subject}\" ({p.Why})"));
                return p.Have.Id;
            case Action.Update:
                calendar.Update(p.Have!.Id, p.Want!);
                log(safe($"updated {days} \"{p.Want!["subject"]}\" ({p.Why})"));
                return p.Have.Id;
            case Action.Create:
                var id = calendar.Create(p.Want!);
                log(safe($"added {days} \"{p.Want!["subject"]}\" ({p.Why})"));
                return id;
        }
        return null;
    }

    /// <summary>A plan line: the days (padded to <paramref name="width"/>), where, the entry, what a run does, and why.</summary>
    internal static string Line(EntryPlan p, bool dryRun, int width = 10)
    {
        var what = p.Want is { } w && p.Action != Action.Delete ? (string)w["subject"]! : "-";
        var note = p.Note is { } n ? $" ({n})" : "";
        var doing = p.Action switch
        {
            Action.Create => (dryRun ? "add" : "added") + note,
            Action.Update when p.Note is not null => (dryRun ? "update" : "updated")
                + (dryRun && p.Have!.Subject != what ? $" (now \"{p.Have.Subject}\", {p.Note})" : note),
            Action.Update => dryRun ? $"update (now \"{p.Have!.Subject}\")" : "updated",
            Action.Delete => dryRun ? $"remove \"{p.Have!.Subject}\"" : "removed",
            Action.Skip => "leave alone",
            _ => p.Have is null ? "" : "unchanged" + note,
        };
        return $"  {Planner.Span(p.First, p.Last).PadRight(width)}  {p.Where.ToString().ToLowerInvariant(),-9}  {Clip(what, 34),-34}  {doing,-12}  ({p.Why})".TrimEnd();
    }

    private static string Clip(string text, int width) => text.Length <= width ? text : text[..(width - 1)] + "…";

    private static int Remove(Config config, CliHost host, bool dryRun)
    {
        var log = dryRun ? (_ => { }) : Logger.Create(config.LogFile, null, clock: host.Now);
        var first = DateOnly.FromDateTime(host.Now());
        var calendar = host.Calendar(config);
        var owned = calendar.Events(first, first.AddDays(7 * 53)).Where(e => e.OwnedDay is not null && e.OwnedLast >= first)
            .OrderBy(e => e.Start).ToList();
        var yesterday = first.AddDays(-1);
        var ended = 0;
        // remove is yours, by hand: a soft pause lets it go (said once), a hard one or a pause file that won't read
        // holds it (exit 2). It writes no new text, so the guard isn't asked.
        var gates = Gates.Open(config, host.Now, log);
        var safe = gates.Safe;
        var said = new HashSet<string>();
        foreach (var e in owned)
        {
            var (from, to) = (e.OwnedDay!.Value, e.OwnedLast!.Value);
            if (!dryRun)
            {
                var pass = gates.Removal(Actor.Hand, $"remove {Planner.LogSpan(from, to)}", []);
                foreach (var line in pass.Lines.Where(said.Add))
                    (pass.Go ? host.Out : host.Err).WriteLine(line);
                if (!pass.Go)
                    return pass.ExitCode;
            }
            if (from < first)
            {
                // It began before today: its past days keep it, so it ends yesterday instead of going.
                ended++;
                host.Out.WriteLine(safe($"  {Planner.Span(from, to)}  {e.Subject}  (began before today: ends yesterday)"));
                if (!dryRun)
                {
                    calendar.Update(e.Id, Planner.Body(config, new EntryStyle(e.Subject, e.ShowAs, e.Categories), from, yesterday, null));
                    log(safe($"updated {Planner.LogSpan(from, yesterday)} \"{e.Subject}\" (remove: ends yesterday)"));
                    Activity.Removed(config, host.Now, log, e, endsYesterday: true, safe: safe);
                }
                continue;
            }
            host.Out.WriteLine(safe($"  {Planner.Span(from, to)}  {e.Subject}"));
            if (!dryRun)
            {
                calendar.Delete(e.Id);
                log(safe($"removed {Planner.LogSpan(from, to)} \"{e.Subject}\" (remove)"));
                Activity.Removed(config, host.Now, log, e, safe: safe);
            }
        }
        var gone = owned.Count - ended;
        host.Out.WriteLine(owned.Count == 0 ? "None of its entries from today on."
            : $"{gone} {(dryRun ? "to remove" : "removed")}"
              + (ended > 0 ? $", {ended} {(dryRun ? "to end" : "ended")} yesterday (begun before today)" : "")
              + (dryRun ? " (nothing changed)." : "."));
        return 0;
    }

    /// <summary>A run that failed: logged, and notified once until a run succeeds again.</summary>
    private static void Failed(Config config, CliHost host, Exception error)
    {
        try
        {
            Logger.Create(config.LogFile, null, clock: host.Now)($"run failed: {FailureText.Line(error)}{Settle.Note(error)}");
            // Notified on the third failure in a row (0.1.1), as the other tools do: a run on waking can find the network
            // not up yet (19 Nov 2026, 21:54: "Couldn't find login.microsoftonline.com"), and the next run is fine. A sign-in
            // or a safety stop won't clear by itself, so those are notified at once. Once only, until a run succeeds.
            var state = LoadState(config.StateFile);
            var failures = (state["failures"]?.GetValue<int>() ?? 0) + 1;
            state["failures"] = failures;
            if (state["notified"] is null && (failures >= 3 || error is SignInNeededException or SafetyStop))
            {
                if (config.Notify)
                    host.Notify("calendar-work-location couldn't run", [error.Message + Settle.Note(error), $"Log: {config.LogFile}"]);
                state["notified"] = host.Now().ToString("yyyy-MM-ddTHH:mm:ss", En);
            }
            SaveState(config.StateFile, state);
        }
        catch (Exception)
        {
            // nothing more can be done: the exit code says it failed
        }
    }

    private static void ForgetFailure(Config config)
    {
        var state = LoadState(config.StateFile);
        if (state.Remove("failures") | state.Remove("notified") | state.Remove("failing"))
            SaveState(config.StateFile, state);
    }

    internal static JsonObject LoadState(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? [] : [];
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    internal static void SaveState(string path, JsonObject state)
    {
        AtomicFile.Write(path, System.Text.Encoding.UTF8.GetBytes(state.ToJsonString()), "calendar-work-location's state");
    }

    private static int Autostart(Config config, string action, CliHost host)
    {
        // A change Task Scheduler refused (or another copy's task) is one line, with "run it again in a minute" where
        // that may help, never a stack trace.
        try
        {
            return AutostartAction(config, action, host);
        }
        catch (TaskChangeException error)
        {
            return TaskChangeException.Report(error, host.Err, $"autostart {action}");
        }
    }

    private static int AutostartAction(Config config, string action, CliHost host)
    {
        var task = host.Task();
        switch (action)
        {
            case "on":
                var background = Path.Combine(host.ProgramDir, BackgroundExe);
                var exe = File.Exists(background) ? background : Path.Combine(host.ProgramDir, "calendar-work-location.exe");
                var schedule = config.Schedule.ToTaskSchedule(TaskKind.Job, TaskTimeLimit);
                var line = task.Enable(exe, ["--config", config.Path, "run"], Path.GetDirectoryName(config.Path), schedule);
                host.Out.WriteLine($"Autostart is on: '{TaskName}' runs {Describe(config.Schedule)}, and has run now.\n  {line}");
                return 0;
            case "off":
                host.Out.WriteLine(task.Disable() ? "Autostart is off." : "Autostart was already off.");
                return 0;
            case "restart":
                try
                {
                    host.Out.WriteLine(task.Restart() ? $"Started '{TaskName}' now." : "Autostart is off, so there's nothing to restart.");
                }
                catch (InvalidOperationException error) when (error is not TaskChangeException)
                {
                    host.Err.WriteLine(error.Message);
                    return 1;
                }
                return 0;
            default:
                var info = task.Status();
                if (info is null)
                    host.Out.WriteLine("Autostart is off. `calendar-work-location autostart on` turns it on.");
                else
                {
                    host.Out.WriteLine($"Autostart is on ('{TaskName}').");
                    foreach (var name in new[] { "state", "last_run", "last_result", "next_run", "command" })
                        host.Out.WriteLine($"  {name.Replace('_', ' '),-12} {info.GetValueOrDefault(name, "")}");
                    if (ScheduleDrift.Advice(ScheduleDrift.Check(info, config.Schedule.Fingerprint(TaskKind.Job)), "calendar-work-location") is { } advice)
                        host.Out.WriteLine($"  {advice}");
                }
                return 0;
        }
    }

    /// <summary>The task's triggers in words: "every 15 minutes, at logon" (and the unlock run, when there is one).</summary>
    internal static string Describe(ScheduleSettings s)
    {
        var parts = new List<string>();
        if (s.EveryMinutes is > 0 and var m)
            parts.Add($"every {m} minutes");
        else if (s.DailyAt is { } at)
            parts.Add($"daily at {at}");
        if (s.AtLogon)
            parts.Add("at logon");
        if (s.AfterUnlockMinutes > 0)
            parts.Add($"{s.AfterUnlockMinutes} minute(s) after each unlock");
        return string.Join(", ", parts);
    }

    private static Options? Parse(IReadOnlyList<string> argv, CliHost host)
    {
        var options = new Options();
        var i = 0;
        for (; i < argv.Count && argv[i].StartsWith('-'); i++)
        {
            var arg = argv[i];
            if (arg is "-h" or "--help")
            {
                host.Out.Write(Help);
                return null;
            }
            if (arg == "--version")
            {
                host.Out.WriteLine(Version);
                return null;
            }
            if (arg == "--config")
            {
                if (++i >= argv.Count)
                    throw new ArgumentsException("argument --config: expected one argument");
                options.Config = argv[i];
            }
            else if (arg.StartsWith("--config=", StringComparison.Ordinal))
                options.Config = arg["--config=".Length..];
            else
                throw new ArgumentsException($"unrecognized arguments: {arg}");
        }
        if (i >= argv.Count)
            throw new ArgumentsException("the following arguments are required: command");
        options.Command = argv[i++];
        if (!Commands.Contains(options.Command))
            throw new ArgumentsException($"argument command: invalid choice: '{options.Command}' (choose from {string.Join(", ", Commands.Select(c => $"'{c}'"))})");
        for (; i < argv.Count; i++)
        {
            var arg = argv[i];
            switch (options.Command, arg)
            {
                case (_, "-h" or "--help"):
                    host.Out.Write(Help);
                    return null;
                case ("run" or "remove", "--dry-run"):
                    options.DryRun = true;
                    break;
                default:
                    if (arg.StartsWith('-') && arg != "-")
                        throw new ArgumentsException($"unrecognized arguments: {arg}");
                    options.Args.Add(arg);
                    break;
            }
        }
        var max = options.Command == "autostart" ? 1 : 0;
        if (options.Command == "autostart" && options.Args.Count == 0)
            throw new ArgumentsException("the following arguments are required: action");
        if (options.Args.Count > max)
            throw new ArgumentsException($"unrecognized arguments: {string.Join(" ", options.Args.Skip(max))}");
        if (options.Command == "autostart" && options.Args[0] is not ("on" or "off" or "restart" or "status"))
            throw new ArgumentsException($"argument action: invalid choice: '{options.Args[0]}' (choose from 'on', 'off', 'restart', 'status')");
        return options;
    }
}
