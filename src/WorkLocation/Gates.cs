using System.Globalization;
using System.Text.Json.Nodes;
using BackgroundTools.Outbound;
using BackgroundTools.WriteDoor;
using WinBackground;

namespace WorkLocation;

/// <summary>
/// calendar-work-location's write door (background-tools-lib's WriteDoor), asked before every change to an entry:
/// <b>the pause</b> (<c>pause_file</c>), then, for an entry added or updated, <b>the outbound guard</b> on its title and
/// body, as seen by colleagues (<c>org_domains</c>). A removal sends no text: the pause only.
/// <para><c>run</c> (the task, or the same rules run by hand) is <see cref="Actor.Auto"/>; <c>remove</c> is
/// <see cref="Actor.Hand"/>, which a soft pause lets through.</para>
/// <para>The door's <c>pause/held</c> item counts each held write, and a run works out the same entries again every
/// 15 minutes, so a write already counted in this pause is asked through a second door that raises nothing: the count
/// is of entries held, not of runs. Which ones are kept in the state file (<c>paused_held</c>: the action, the days and
/// the kind of day, never a title).</para>
/// </summary>
internal sealed class Gates
{
    public const string WhatEntry = "work-location entry";
    public const string WhatRemoval = "work-location entry removal";

    private readonly Config config;
    private readonly Func<DateTime> now;
    private readonly WriteDoor counting;
    private readonly WriteDoor quiet;

    private Gates(Config config, Func<DateTime> now, WriteDoor counting, WriteDoor quiet)
    {
        this.config = config;
        this.now = now;
        this.counting = counting;
        this.quiet = quiet;
    }

    /// <summary>Opens the door for one command: the guard's tiers are read here, once; the pause file at each write.</summary>
    public static Gates Open(Config config, Func<DateTime> now, Action<string> log)
    {
        DoorOptions Options(bool raise) => new()
        {
            Tool = Cli.Prog,
            PauseFile = config.PauseFile,
            GuardFolder = config.Folder,
            Guard = new GuardOptions { OrgDomains = config.OrgDomains },
            Queue = raise ? config.Review?.Open(now) : null,
            Log = log,
            Clock = () => Offset(config, now()),
            Zone = config.TimeZone,
        };
        return new Gates(config, now, WriteDoor.Open(Options(true)), WriteDoor.Open(Options(false)));
    }

    public static DateTimeOffset Offset(Config config, DateTime local) =>
        new(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), config.TimeZone.GetUtcOffset(local));

    /// <summary>Why the guard's tiers can't be read (every entry is held), or null.</summary>
    public string? GuardProblem => counting.GuardProblem;

    /// <summary>Each need-to-know term in some text as its alias (titles quote your own events): for the plan, the log
    /// and the journal.</summary>
    public string Safe(string text) => counting.Guard?.Redact(text) ?? text;

    /// <summary>The pause as it stands now (a read: nothing recorded).</summary>
    public PauseGate Pause() => counting.ReadPause().For(Cli.Prog, Offset(config, now()));

    /// <summary>An entry about to be added or updated: the pause, then the guard on its title and body.</summary>
    public DoorPass Entry(Actor by, JsonObject want, string key, JsonObject state) =>
        Door(by, key, state).Check(new OutboundMessage
        {
            Tool = Cli.Prog,
            Channel = "calendar-entry",
            Destination = "your calendar",
            Recipients = config.OrgDomains.Select(d => "colleagues@" + d).ToList(),
            Subject = (string?)want["subject"],
            Body = (string?)want["body"]?["content"],
            BodyFormat = TextFormat.Text,
            By = by,
        }, null, WhatEntry);

    /// <summary>An entry about to be removed (or shortened by <c>remove</c>): no new text, so the pause only.</summary>
    public DoorPass Removal(Actor by, string key, JsonObject state) => Door(by, key, state).Check(by, WhatRemoval);

    /// <summary>The door for one write: the counting one, unless it's an unattended write this pause has already
    /// counted. Out of a pause, the record of what was counted goes.</summary>
    private WriteDoor Door(Actor by, string key, JsonObject state)
    {
        if (by == Actor.Hand)
            return counting;
        var gate = Pause();
        if (!gate.Holds(Actor.Auto))
        {
            state.Remove("paused_held");
            return counting;
        }
        var since = gate.Problem is not null ? "unreadable"
            : $"{gate.Scope} {gate.Entry?.Since.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)}";
        if (state["paused_held"] is not JsonObject held || held["since"]?.GetValue<string>() != since)
            state["paused_held"] = held = new JsonObject { ["since"] = since, ["writes"] = new JsonArray() };
        var writes = (JsonArray)held["writes"]!;
        if (writes.Any(w => w?.GetValue<string>() == key))
            return quiet;
        writes.Add((JsonNode?)JsonValue.Create(key));
        return counting;
    }
}
