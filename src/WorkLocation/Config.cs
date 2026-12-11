using System.Text.RegularExpressions;
using CalendarDays;
using PyCompat;
using ReviewQueue;
using Tomlyn;
using Tomlyn.Model;
using WinBackground;

namespace WorkLocation;

/// <summary>Settings that can't be used, or a request that can't be met: the command line reports the message and
/// exits 2.</summary>
public class UsageException(string message) : Exception(message);

/// <summary>join_days: "week" puts consecutive days wanting the same entry, within a Monday-to-Sunday week, in one entry;
/// "off" writes one entry a day.</summary>
public enum JoinDays { Week, Off }

/// <summary>How one kind of day's entry looks: its title, show-as and categories.</summary>
public sealed record EntryStyle(string Title, string ShowAs, IReadOnlyList<string> Categories);

/// <summary>The settings file. See the README and <see cref="Template"/>. Read strictly: an unknown key, or a value of
/// the wrong type, is an error that names it.</summary>
public sealed class Config
{
    public const string EnvConfig = "WORK_LOCATION_CONFIG";

    public static readonly string[] ShowAsValues = ["free", "tentative", "busy", "oof", "workingElsewhere"];

    // Explicit "\n" (a raw literal would take the .cs file's line endings), written with CRLF.
    public const string Template =
        "# calendar-work-location settings. See the README.\n" +
        "# base = \"base-config.toml\"        # settings shared with other tools\n" +
        "# login_hint = \"you@example.com\"\n" +
        "# tenant = \"organizations\"          # or your organisation's tenant id\n" +
        "# time_zone = \"GMT Standard Time\"   # default: this PC's\n" +
        "\n" +
        "enabled = true                     # false: runs do nothing (`remove` takes its entries out)\n" +
        "weeks_ahead = 4                    # today and this many weeks on\n" +
        "# join_days = \"week\"              # \"week\": consecutive days alike in a Mon-Sun week share one entry\n" +
        "                                   # (Mon-Wed \"Working from home\"); \"off\": one entry a day\n" +
        "\n" +
        "[schedule]                         # when the task runs (background-tools-lib's shared keys)\n" +
        "every_minutes = 15\n" +
        "at_logon = true\n" +
        "after_unlock_minutes = 0           # 0: no run after unlocking\n" +
        "\n" +
        "[office]\n" +
        "title = \"Working from the office\"\n" +
        "# show_as = \"free\"\n" +
        "# categories = []\n" +
        "\n" +
        "[remote]\n" +
        "title = \"Working from home\"\n" +
        "\n" +
        "[elsewhere]\n" +
        "title = \"At {subject}\"\n" +
        "# subjects = 'conference|summit|expo'   # all-day events with these in the subject\n" +
        "# show_as_signals = [\"workingElsewhere\"]   # and events shown as these\n";

    public static readonly string[] KnownKeys =
    [
        "login_hint", "tenant", "msal_cache", "log_file", "state_file", "time_zone", "enabled", "weeks_ahead", "calendar_months_ahead",
        "every_minutes", "after_unlock_minutes", "notify", "max_deletes", "body", "office", "remote", "elsewhere", "leave",
        "schedule", "journal_file", "join_days", Settling.SettingName,
        Pause.SettingName, BackgroundTools.Outbound.OutboundGuard.OrgDomainsSetting, "review",
    ];

    /// <summary>The task's schedule when the settings don't give one: every 15 minutes and at logon, no unlock run.</summary>
    public static readonly ScheduleSettings ScheduleDefaults = new() { EveryMinutes = 15, AtLogon = true, AfterUnlockMinutes = 0 };

    /// <summary>The schedule keys this tool took at the top level before [schedule] (0.5.0): still read, logged as deprecated.</summary>
    public static readonly string[] OldScheduleKeys = ["every_minutes", "after_unlock_minutes"];

    public required string Path { get; init; }
    public string? LoginHint { get; init; }
    public string Tenant { get; init; } = "organizations";
    public string? MsalCache { get; init; }
    public required string LogFile { get; init; }
    public required string StateFile { get; init; }
    /// <summary>The shared activity journal (0.8.0; journal_file, usually from the base): one line for each entry added,
    /// updated or removed. Null writes none.</summary>
    public string? JournalFile { get; init; }
    public required TimeZoneInfo TimeZone { get; init; }
    public bool Enabled { get; init; } = true;
    public int WeeksAhead { get; init; } = 4;
    /// <summary>Set when weeks_ahead isn't: today to the same date this many calendar months on (calendar_months_ahead,
    /// usually from a base file shared with other calendar tools).</summary>
    public int? MonthsAhead { get; init; }
    /// <summary>When the task runs ([schedule]; the shared keys are background-tools-lib's ScheduleSettings). No unlock
    /// run by default (GJ, 22 Nov 2026): every 15 minutes and logon are enough.</summary>
    public ScheduleSettings Schedule { get; init; } = ScheduleDefaults;
    /// <summary>The old top-level schedule keys this file still uses (empty when it uses [schedule]).</summary>
    public IReadOnlyList<string> DeprecatedScheduleKeys { get; init; } = [];
    public int EveryMinutes => Schedule.EveryMinutes ?? 15;
    public int? AfterUnlockMinutes => Schedule.AfterUnlockMinutes > 0 ? Schedule.AfterUnlockMinutes : null;
    public bool Notify { get; init; } = true;
    public int MaxDeletes { get; init; } = 10;
    /// <summary>join_days: one entry for consecutive days alike within a week (the default), or one a day.</summary>
    public JoinDays JoinDays { get; init; } = JoinDays.Week;
    public string Body { get; init; } = "Written by calendar-work-location from your work plan and calendar. Changes made here are overwritten.";
    public required EntryStyle Office { get; init; }
    public required EntryStyle Remote { get; init; }
    public required EntryStyle Elsewhere { get; init; }

    /// <summary>All-day events whose subject matches: elsewhere that day.</summary>
    public Regex? ElsewhereSubjects { get; init; }

    /// <summary>Events shown as one of these: elsewhere that day.</summary>
    public IReadOnlyList<string> ElsewhereShowAs { get; init; } = ["workingElsewhere"];

    /// <summary>The [leave] settings: background-tools-lib's shared LeaveSettings (subjects, categories, min_hours,
    /// half_day, bank_holiday_subjects, bank_holiday_categories), which a base file's [leave] can supply. Leave covering
    /// min_hours of a day (or all day) makes it a day off (a half day isn't); a bank holiday is a day off too.</summary>
    public LeaveSettings Leave { get; init; } = Defaults;

    /// <summary>This tool's defaults for [leave]: the shared ones, with Outlook's "Holiday" category as leave.</summary>
    public static readonly LeaveSettings Defaults = new() { Categories = ["Holiday"] };

    /// <summary>The leave settings as CalendarDays' rules.</summary>
    public LeaveRules LeaveRules => Leave.Rules;

    /// <summary>Notes on the [leave] settings for the log (bank holidays still given as leave).</summary>
    public IReadOnlyList<string> LeaveNotes { get; init; } = [];

    /// <summary>The elsewhere settings as CalendarDays' rules: a subject on an all-day event, or a show-as of any length.</summary>
    public ElsewhereRules ElsewhereRules => new(ElsewhereSubjects, ElsewhereShowAs);

    /// <summary>The pause file (<c>pause_file</c>, usually from the base: <c>right-hand pause</c> writes it). Null: never
    /// paused.</summary>
    public string? PauseFile { get; init; }

    /// <summary>The organisation's email domains (<c>org_domains</c>, usually from the base): an entry's title is
    /// checked by the outbound guard as seen by them. None: as seen outside.</summary>
    public IReadOnlyList<string> OrgDomains { get; init; } = [];

    /// <summary>The review queue (<c>[review]</c>): a write held by the pause or the outbound guard is raised there
    /// (<c>pause/held</c>, <c>outbound/held</c>). Null: only logged.</summary>
    public ReviewSettings? Review { get; init; }

    /// <summary>The settings file's folder: the outbound guard's tiers are read from it.</summary>
    public string Folder => System.IO.Path.GetDirectoryName(Path)!;

    public const string DefaultElsewhere = @"\b(conference|summit|expo|exhibition|trade show|off-?site)\b";

    public static string? Environment(string name) =>
        string.IsNullOrEmpty(name) || name.Contains('\0') ? null : System.Environment.GetEnvironmentVariable(name);

    public static string Local(Func<string, string?>? env = null)
    {
        env ??= Environment;
        var local = env("LOCALAPPDATA");
        return PyPath.Pure(System.IO.Path.Combine(string.IsNullOrEmpty(local) ? PyPath.Home(env) : local, "calendar-work-location"));
    }

    public static string DefaultPath(Func<string, string?>? env = null)
    {
        env ??= Environment;
        var appData = env("APPDATA");
        return PyPath.Pure(System.IO.Path.Combine(string.IsNullOrEmpty(appData) ? PyPath.Home(env) : appData, "calendar-work-location", "config.toml"));
    }

    public static Config Load(string? path = null, Func<string, string?>? env = null)
    {
        env ??= Environment;
        var given = !string.IsNullOrEmpty(path) ? path : env(EnvConfig) is { Length: > 0 } fromEnv ? fromEnv : DefaultPath(env);
        var full = PyPath.Resolve(given);
        if (!File.Exists(full))
            throw new UsageException($"No settings file at {full}. Run `calendar-work-location config` to create one.");
        TomlTable raw;
        try
        {
            var text = PyStr.ReadText(full);
            if (text.StartsWith('﻿'))
                text = text[1..];
            var read = BaseSettings.Read(text, full, env, KnownKeys);
            raw = read.Raw;
            env = read.Env;
        }
        catch (TomlException error)
        {
            throw new UsageException($"{full}: {error.Message.TrimEnd()}");
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message.TrimEnd());
        }
        catch (Exception error) when (error is not (IOException or UnauthorizedAccessException or UsageException))
        {
            throw new UsageException($"{full}: {error.Message.TrimEnd()}");
        }
        foreach (var key in raw.Keys)
            if (!KnownKeys.Contains(key))
                throw new UsageException($"{full}: unknown setting '{key}' (known: {string.Join(", ", KnownKeys)}).");
        try
        {
            // settle_minutes (top level, usually from the base): how long after a wake or logon a failure is retried
            // quietly rather than counted (background-tools-lib's Settle); 5 by default, 0 off.
            Settling.Configure(raw, full);
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message);
        }

        var folder = System.IO.Path.GetDirectoryName(full)!;
        var expandWith = env;
        string PathSetting(string value)
        {
            var expanded = PyPath.ExpandVars(PyPath.ExpandUser(value, expandWith), expandWith);
            return PyPath.IsAbsolute(expanded) ? PyPath.Pure(expanded) : PyPath.ResolveAgainst(folder, expanded);
        }
        UsageException Bad(string message) => new($"{full}: {message}");
        void Strict(TomlTable table, string where, params string[] keys)
        {
            foreach (var key in table.Keys)
                if (!keys.Contains(key))
                    throw Bad($"[{where}] has an unknown setting '{key}' (known: {string.Join(", ", keys)}).");
        }
        string? Text(TomlTable table, string key, string where) =>
            table.TryGetValue(key, out var v) ? v as string is { Length: > 0 } s ? s : throw Bad($"{where} should be text, and not empty.") : null;
        bool Flag(string key, bool fallback) =>
            raw.TryGetValue(key, out var v) ? v as bool? ?? throw Bad($"{key} should be true or false.") : fallback;
        int Whole(string key, int fallback, int min, int max) =>
            raw.TryGetValue(key, out var v) ? v is long n && n >= min && n <= max ? (int)n : throw Bad($"{key} should be a whole number from {min} to {max}.") : fallback;
        IReadOnlyList<string>? Strings(TomlTable table, string key, string where) =>
            table.TryGetValue(key, out var v)
                ? v is TomlArray a && a.All(x => x is string) ? a.Select(x => (string)x!).ToList() : throw Bad($"{where} should be a list of text.")
                : null;
        Regex Pattern(string text, string where)
        {
            try
            {
                return new Regex(text, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException error)
            {
                throw Bad($"{where} isn't a valid pattern: {error.Message}");
            }
        }
        TomlTable Section(string name)
        {
            if (!raw.TryGetValue(name, out var v))
                return [];
            return v as TomlTable ?? throw Bad($"{name} should be a [{name}] section.");
        }
        EntryStyle Style(string name, TomlTable table, string title, params string[] extra)
        {
            Strict(table, name, ["title", "show_as", "categories", .. extra]);
            var showAs = Text(table, "show_as", $"{name}.show_as") ?? "free";
            if (!ShowAsValues.Contains(showAs))
                throw Bad($"{name}.show_as should be one of {string.Join(", ", ShowAsValues)}.");
            return new EntryStyle(Text(table, "title", $"{name}.title") ?? title, showAs, Strings(table, "categories", $"{name}.categories") ?? []);
        }

        TimeZoneInfo zone;
        var zoneName = Text(raw, "time_zone", "time_zone");
        try
        {
            zone = zoneName is null ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(zoneName);
        }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw Bad($"time_zone '{zoneName}' isn't a time zone this PC knows (a Windows name, such as \"GMT Standard Time\").");
        }

        var elsewhere = Section("elsewhere");
        LeaveSettings leaveSettings;
        try
        {
            leaveSettings = LeaveSettings.Parse(Section("leave"), full, defaults: Defaults);
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message);
        }
        var leaveNotes = new List<string>();
        if (leaveSettings.Categories.Any(c => leaveSettings.BankHolidayCategories.Contains(c, StringComparer.OrdinalIgnoreCase))
            || leaveSettings.Subjects.IsMatch("Bank holiday"))
            leaveNotes.Add("settings: [leave] subjects or categories still name bank holidays: they're recognised by " +
                           "bank_holiday_subjects / bank_holiday_categories now, so they can come out of subjects and categories");
        var signals = Strings(elsewhere, "show_as_signals", "elsewhere.show_as_signals") ?? ["workingElsewhere"];
        foreach (var s in signals)
            if (!ShowAsValues.Contains(s))
                throw Bad($"elsewhere.show_as_signals: '{s}' isn't one of {string.Join(", ", ShowAsValues)}.");
        var subjects = elsewhere.TryGetValue("subjects", out var sv)   // "" turns it off
            ? sv as string ?? throw Bad("elsewhere.subjects should be text (a pattern), or \"\" for none.")
            : DefaultElsewhere;

        ReviewSettings Review(object section)
        {
            try
            {
                return ReviewSettings.Read(section, full, PathSetting);
            }
            catch (FormatException error)
            {
                throw new UsageException(error.Message);
            }
        }

        var oldScheduleKeys = OldScheduleKeys.Where(raw.ContainsKey).ToList();
        ScheduleSettings schedule;
        try
        {
            if (raw.TryGetValue("schedule", out var scheduleTable))
            {
                if (oldScheduleKeys.Count > 0)
                    throw Bad($"{string.Join(" and ", oldScheduleKeys)} and [schedule] are both given: keep [schedule] only.");
                schedule = ScheduleSettings.Parse(scheduleTable as TomlTable ?? throw Bad("schedule should be a [schedule] section."),
                    ScheduleDefaults, TaskKind.Job, $"{full}: [schedule]");
            }
            else
            {
                var old = ScheduleDefaults;
                if (raw.ContainsKey("every_minutes"))
                    old = old with { EveryMinutes = Whole("every_minutes", 15, 1, 1440) };
                if (raw.ContainsKey("after_unlock_minutes"))
                    old = old with { AfterUnlockMinutes = Whole("after_unlock_minutes", 0, 0, 60) };
                schedule = ScheduleSettings.Parse(null, old, TaskKind.Job, $"{full}: [schedule]");
            }
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message);
        }

        return new Config
        {
            Path = full,
            LoginHint = Text(raw, "login_hint", "login_hint"),
            Tenant = Text(raw, "tenant", "tenant") ?? "organizations",
            MsalCache = Text(raw, "msal_cache", "msal_cache") is { } cache ? PathSetting(cache) : null,
            LogFile = Text(raw, "log_file", "log_file") is { } log ? PathSetting(log) : PyPath.Pure(System.IO.Path.Combine(Local(env), "calendar-work-location.log")),
            StateFile = Text(raw, "state_file", "state_file") is { } state ? PathSetting(state) : PyPath.Pure(System.IO.Path.Combine(Local(env), "state.json")),
            JournalFile = Text(raw, "journal_file", "journal_file") is { } journal ? PathSetting(journal) : null,
            TimeZone = zone,
            Enabled = Flag("enabled", true),
            WeeksAhead = Whole("weeks_ahead", 4, 0, 52),
            MonthsAhead = !raw.ContainsKey("weeks_ahead") && raw.ContainsKey("calendar_months_ahead") ? Whole("calendar_months_ahead", 3, 1, 12) : null,
            Schedule = schedule,
            DeprecatedScheduleKeys = oldScheduleKeys,
            Notify = Flag("notify", true),
            MaxDeletes = Whole("max_deletes", 10, 0, 1000),
            JoinDays = Text(raw, "join_days", "join_days") switch
            {
                null or "week" => JoinDays.Week,
                "off" => JoinDays.Off,
                var other => throw Bad($"join_days should be \"week\" or \"off\", not \"{other}\"."),
            },
            Body = Text(raw, "body", "body") ?? "Written by calendar-work-location from your work plan and calendar. Changes made here are overwritten.",
            Office = Style("office", Section("office"), "Working from the office"),
            Remote = Style("remote", Section("remote"), "Working from home"),
            Elsewhere = Style("elsewhere", elsewhere, "At {subject}", "subjects", "show_as_signals"),
            ElsewhereSubjects = subjects.Length == 0 ? null : Pattern(subjects, "elsewhere.subjects"),
            ElsewhereShowAs = signals,
            Leave = leaveSettings,
            LeaveNotes = leaveNotes,
            PauseFile = Text(raw, Pause.SettingName, Pause.SettingName) is { } pause ? PathSetting(pause) : null,
            OrgDomains = (Strings(raw, BackgroundTools.Outbound.OutboundGuard.OrgDomainsSetting, BackgroundTools.Outbound.OutboundGuard.OrgDomainsSetting) ?? [])
                .Select(d => d.Trim().TrimStart('@')).Where(d => d.Length > 0).ToList(),
            Review = raw.TryGetValue("review", out var review) ? Review(review) : null,
        };
    }

    public static string CreateDefault(string? path, Func<string, string?>? env = null)
    {
        var full = PyPath.Resolve(!string.IsNullOrEmpty(path) ? path : DefaultPath(env));
        if (!File.Exists(full))
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, Template.Replace("\n", "\r\n"), new System.Text.UTF8Encoding(false));
        }
        return full;
    }

    /// <summary>The outbound guard's kit tier beside the settings, written if there isn't one (its path, or null when
    /// it was there): without it a run writes nothing, as the guard fails closed. In a right-hand folder the kit writes
    /// and replaces it; this is for a settings file of its own.</summary>
    public static string? EnsureGuardKitTier(string settingsPath)
    {
        var kit = BackgroundTools.Outbound.GuardTiers.Find(System.IO.Path.GetDirectoryName(PyPath.Resolve(settingsPath))!)[0].Path;
        if (File.Exists(kit))
            return null;
        File.WriteAllText(kit, BackgroundTools.Outbound.OutboundGuard.KitTierText, new System.Text.UTF8Encoding(false));
        return kit;
    }
}
