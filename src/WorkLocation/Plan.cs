using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CalendarDays;

namespace WorkLocation;

/// <summary>One stretch of a day in your work plan (Graph's workLocationType: office, remote, timeOff), local time.</summary>
public sealed record Segment(DateTime Start, DateTime End, string Location);

/// <summary>A calendar event as read, local time. <see cref="OwnedDay"/> is set when calendar-work-location wrote it: the
/// first day it stands for, with <see cref="OwnedLast"/> the last (the same day for a one-day entry) and the hash of what
/// it wrote.</summary>
public sealed record CalEvent(string Id, string Subject, DateTime Start, DateTime End, bool AllDay, string ShowAs,
    IReadOnlyList<string> Categories, bool Mine, int Attendees, bool Cancelled, string? Response)
{
    private readonly DateOnly? ownedLast;

    public DateOnly? OwnedDay { get; init; }

    /// <summary>The last day it stands for (inclusive): <see cref="OwnedDay"/> unless it spans more.</summary>
    public DateOnly? OwnedLast { get => ownedLast ?? OwnedDay; init => ownedLast = value; }

    public string Hash { get; init; } = "";

    /// <summary>Whether it's one of calendar-work-location's and stands for the day.</summary>
    public bool Holds(DateOnly day) => OwnedDay <= day && day <= OwnedLast;

    /// <summary>This event as the shared day rules see it.</summary>
    public DayEvent ForRules() => new(Subject, Start, End, AllDay, ShowAs, Categories, Mine, Attendees);
}

public enum Where { None, Leave, Office, Remote, Elsewhere }

public enum Action { Keep, Create, Update, Delete, Skip }

/// <summary>One entry, or one day without one: its days (first to last), where you are, why, the entry it should be (null
/// for none), the one it has, and what to do. <see cref="Merged"/> marks a removal whose days all keep an entry (folded
/// into a longer one), which isn't counted against max_deletes; <see cref="Note"/> is what the plan line adds ("3 days",
/// "was ...", "merging 2 more", "split").</summary>
public sealed record EntryPlan(DateOnly First, DateOnly Last, Where Where, string Why, JsonObject? Want, CalEvent? Have, Action Action)
{
    public DateOnly Day => First;
    public int Days => Last.DayNumber - First.DayNumber + 1;
    public bool Merged { get; init; }
    public string? Note { get; init; }
}

public static class Planner
{
    /// <summary>Why a day's extra entry is removed (a create that landed twice).</summary>
    public const string SecondEntry = "a second entry for the day";

    /// <summary>Why an entry that began before today ends yesterday.</summary>
    public const string PastKept = "began before today: its past days kept";

    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// <summary>A day: where you are, why, and the style and subject of the entry it wants (none on a day off); Hand when
    /// an entry made by hand already says it.</summary>
    private sealed record DayWant(DateOnly Day, Where Where, string Why, EntryStyle? Style, string? Subject, bool Hand);

    /// <summary>Consecutive days wanting the same entry: one entry from first to last.</summary>
    private sealed record Run(DateOnly First, DateOnly Last, Where Where, string Why, EntryStyle Style, string? Subject, string Key)
    {
        public int Days => Last.DayNumber - First.DayNumber + 1;
        public bool Covers(DateOnly day) => First <= day && day <= Last;
    }

    /// <summary>From first to last: where you are each day, and what to change, an entry at a time. Pure.
    /// <para>With join_days = "week", consecutive days whose entries would be the same in everything written (title, show
    /// as, categories) share one entry, within a Monday-to-Sunday week; a day with no entry, or a different one, breaks the
    /// run. Each wanted entry takes over one of its own that already holds its days (the same days first, then the same
    /// title, then any), so merging one-day entries updates one and removes the rest, and splitting one updates it and adds
    /// the rest. An entry that began before today keeps its start and title: it runs on into today's entry when that is the
    /// same in every way written, else it ends yesterday; it is never removed.</para></summary>
    public static List<EntryPlan> Plan(Config config, IReadOnlyList<Segment> workPlan, IReadOnlyList<CalEvent> events,
        DateOnly first, DateOnly last)
    {
        // Its own entries for any day from today on (one wholly in the past, by its property, is never touched).
        var owned = events.Where(e => e.OwnedDay is not null && e.OwnedLast >= first).ToList();
        var others = events.Where(e => e.OwnedDay is null && !e.Cancelled && e.Response != "declined").ToList();
        var join = config.JoinDays == JoinDays.Week;

        var days = new List<DayWant>();
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            var (where, why, subject) = Decide(config, workPlan, others, day);
            var style = where switch
            {
                Where.Office => config.Office,
                Where.Remote => config.Remote,
                Where.Elsewhere => config.Elsewhere,
                _ => null,
            };
            // An entry of yours already saying the same (made by hand): left alone, and none added.
            var hand = style is not null && !owned.Any(e => e.Holds(day)) && others.Any(e => e.Mine && e.Attendees == 0 && e.AllDay
                && Covers(e, day) && string.Equals(e.Subject.Trim(), Title(style.Title, subject), StringComparison.OrdinalIgnoreCase));
            days.Add(new DayWant(day, where, why, style, subject, hand));
        }

        var runs = new List<Run>();
        foreach (var d in days)
        {
            if (d.Style is not { } style || d.Hand)
                continue;
            var key = Key(Title(style.Title, d.Subject), style.ShowAs, style.Categories);
            if (join && runs.Count > 0 && runs[^1] is var previous && previous.Last.AddDays(1) == d.Day
                && d.Day.DayOfWeek != DayOfWeek.Monday && previous.Key == key)
                runs[^1] = previous with { Last = d.Day };
            else
                runs.Add(new Run(d.Day, d.Day, d.Where, d.Why, style, d.Subject, key));
        }

        var taken = new Dictionary<int, CalEvent>();
        var used = new HashSet<CalEvent>(ReferenceEqualityComparer.Instance);
        var rows = new List<(DateOnly Anchor, int Order, EntryPlan Plan)>();
        var yesterday = first.AddDays(-1);

        // An entry that began before today: never removed, and its past days keep their start and title.
        foreach (var e in owned.Where(e => e.OwnedDay < first).OrderBy(e => e.OwnedDay))
        {
            used.Add(e);
            var start = e.OwnedDay!.Value;
            var i = runs.FindIndex(r => r.First == first);
            if (i >= 0 && !taken.ContainsKey(i) && runs[i].Key == Key(e.Subject, e.ShowAs, e.Categories) && SameWeek(start, first))
            {
                taken[i] = e;
                runs[i] = runs[i] with { First = start };
                continue;
            }
            // It ends yesterday, as it is (its own title, show as and categories).
            var kept = Body(config, new EntryStyle(e.Subject, e.ShowAs, e.Categories), start, yesterday, null);
            rows.Add((start, 1, new EntryPlan(start, yesterday, Kind(config, e.Subject), PastKept, kept, e, Action.Update)
            {
                Note = $"ends yesterday, was {Span(start, e.OwnedLast!.Value)}",
            }));
        }

        // The same days first; then an entry holding some of its days, the same title before any other: the most days in
        // common, then the earliest.
        for (var i = 0; i < runs.Count; i++)
            if (!taken.ContainsKey(i) && owned.FirstOrDefault(e => !used.Contains(e) && e.OwnedDay == runs[i].First && e.OwnedLast == runs[i].Last) is { } same)
            {
                taken[i] = same;
                used.Add(same);
            }
        foreach (var sameTitle in new[] { true, false })
            for (var i = 0; i < runs.Count; i++)
            {
                if (taken.ContainsKey(i))
                    continue;
                var r = runs[i];
                var title = Title(r.Style.Title, r.Subject);
                var best = owned.Where(e => !used.Contains(e) && Overlap(e, r) > 0 && (!sameTitle || e.Subject == title))
                    .OrderByDescending(e => Overlap(e, r)).ThenBy(e => e.OwnedDay).FirstOrDefault();
                if (best is null)
                    continue;
                taken[i] = best;
                used.Add(best);
            }

        // What's left over is removed: a second entry for the same days, or one holding a day that wants none (both counted
        // against max_deletes); or one whose days all have an entry now (merged: not counted, as no day loses its entry).
        var held = used.Select(e => (e.OwnedDay!.Value, e.OwnedLast!.Value)).ToHashSet();
        var merges = new Dictionary<int, int>();
        foreach (var e in owned.Where(e => !used.Contains(e)))
        {
            var (from, to) = (e.OwnedDay!.Value, e.OwnedLast!.Value);
            var inPeriod = days.Where(d => d.Day >= from && d.Day <= to).ToList();
            if (inPeriod.Count == 0)
                continue;   // none of its days in the period (by its property): left alone
            if (!held.Add((from, to)))
            {
                rows.Add((inPeriod[0].Day, 0, new EntryPlan(from, to, inPeriod[0].Where, SecondEntry, null, e, Action.Delete)));
                continue;
            }
            if (inPeriod.FirstOrDefault(d => !runs.Any(r => r.Covers(d.Day))) is { } bare)
            {
                rows.Add((bare.Day, 1, new EntryPlan(from, to, bare.Where, bare.Why, null, e, Action.Delete)));
                continue;
            }
            var into = runs.FindIndex(r => r.Covers(inPeriod[0].Day));
            merges[into] = merges.GetValueOrDefault(into) + 1;
            rows.Add((runs[into].First, 2, new EntryPlan(from, to, runs[into].Where, $"merged into {Span(runs[into].First, runs[into].Last)}",
                null, e, Action.Delete) { Merged = true }));
        }

        for (var i = 0; i < runs.Count; i++)
        {
            var r = runs[i];
            var want = Body(config, r.Style, r.First, r.Last, r.Subject);
            var have = taken.GetValueOrDefault(i);
            var action = have is null ? Action.Create : Differs(have, want) ? Action.Update : Action.Keep;
            rows.Add((r.First, 1, new EntryPlan(r.First, r.Last, r.Where, r.Why, want, have, action)
            {
                Note = RunNote(r, have, merges.GetValueOrDefault(i), runs),
            }));
        }

        // A day with no entry: a day off, no work plan, or an entry already in by hand (unless a removal above stands for it).
        foreach (var d in days)
        {
            if (runs.Any(r => r.Covers(d.Day)) || rows.Any(x => x.Order == 1 && x.Anchor == d.Day && x.Plan.Action == Action.Delete))
                continue;
            rows.Add((d.Day, 1, d.Hand
                ? new EntryPlan(d.Day, d.Day, d.Where, d.Why + "; already in by hand", Body(config, d.Style!, d.Day, d.Subject), null, Action.Skip)
                : new EntryPlan(d.Day, d.Day, d.Where, d.Why, null, null, Action.Keep)));
        }

        return rows.Select((x, n) => (x, n)).OrderBy(y => y.x.Anchor).ThenBy(y => y.x.Order).ThenBy(y => y.n).Select(y => y.x.Plan).ToList();
    }

    /// <summary>What a run's plan line adds: its length, the days its entry stood for before (and "split" when some of
    /// those go to other entries), and how many entries are merged into it.</summary>
    private static string? RunNote(Run r, CalEvent? have, int merged, List<Run> runs)
    {
        var parts = new List<string>();
        if (r.Days > 1)
            parts.Add($"{r.Days} days");
        if (have is not null && (have.OwnedDay != r.First || have.OwnedLast != r.Last))
        {
            var (from, to) = (have.OwnedDay!.Value, have.OwnedLast!.Value);
            parts.Add($"was {Span(from, to)}");
            var dropped = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(n => from.AddDays(n)).Where(day => !r.Covers(day));
            if (dropped.Any(day => runs.Any(o => !ReferenceEquals(o, r) && o.Covers(day))))
                parts.Add("split");
        }
        if (merged > 0)
            parts.Add($"merging {merged} more");
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    /// <summary>The kind of day an entry's title says (for one whose days are past).</summary>
    private static Where Kind(Config config, string subject) =>
        subject == config.Office.Title ? Where.Office : subject == config.Remote.Title ? Where.Remote : Where.Elsewhere;

    /// <summary>Everything written but the dates: two days with the same key can share an entry.</summary>
    private static string Key(string subject, string showAs, IReadOnlyList<string> categories) =>
        string.Join('\u0001', [subject, showAs.ToLowerInvariant(), .. categories]);

    private static int Overlap(CalEvent e, Run r)
    {
        var from = e.OwnedDay!.Value > r.First ? e.OwnedDay.Value : r.First;
        var to = e.OwnedLast!.Value < r.Last ? e.OwnedLast.Value : r.Last;
        return Math.Max(0, to.DayNumber - from.DayNumber + 1);
    }

    /// <summary>The Monday of the day's week.</summary>
    public static DateOnly WeekOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    private static bool SameWeek(DateOnly a, DateOnly b) => WeekOf(a) == WeekOf(b);

    /// <summary>The Sunday ending the day's week.</summary>
    public static DateOnly EndOfWeek(DateOnly day) => WeekOf(day).AddDays(6);

    /// <summary>Days as the plan shows them: "Mon 04 Jan", or "Mon 04 Jan – Wed 06 Jan".</summary>
    public static string Span(DateOnly first, DateOnly last) =>
        first == last ? first.ToString("ddd dd MMM", En) : $"{first.ToString("ddd dd MMM", En)} – {last.ToString("ddd dd MMM", En)}";

    /// <summary>Days as the log shows them: "2027-01-04", or "2027-01-04 to 2027-01-06".</summary>
    public static string LogSpan(DateOnly first, DateOnly last) =>
        first == last ? first.ToString("yyyy-MM-dd", En) : $"{first.ToString("yyyy-MM-dd", En)} to {last.ToString("yyyy-MM-dd", En)}";

    /// <summary>Days as the journal shows them: "Mon 4 Jan 2027", "Mon 4 Jan – Wed 6 Jan 2027", or both years when a week
    /// crosses the new year.</summary>
    public static string JournalSpan(DateOnly first, DateOnly last) =>
        first == last ? first.ToString("ddd d MMM yyyy", En)
        : first.Year == last.Year ? $"{first.ToString("ddd d MMM", En)} – {last.ToString("ddd d MMM yyyy", En)}"
        : $"{first.ToString("ddd d MMM yyyy", En)} – {last.ToString("ddd d MMM yyyy", En)}";

    /// <summary>The span property's value: "yyyy-MM-dd/yyyy-MM-dd".</summary>
    public static string SpanValue(DateOnly first, DateOnly last) =>
        $"{first.ToString("yyyy-MM-dd", En)}/{last.ToString("yyyy-MM-dd", En)}";

    /// <summary>The days an entry's body covers: its start date to the day before its end.</summary>
    public static (DateOnly First, DateOnly Last) SpanOf(JsonObject body)
    {
        var start = DateOnly.ParseExact(((string)body["start"]!["dateTime"]!)[..10], "yyyy-MM-dd", En);
        var end = body["end"]?["dateTime"] is JsonValue e ? DateOnly.ParseExact(((string)e!)[..10], "yyyy-MM-dd", En) : start.AddDays(1);
        return (start, end > start ? end.AddDays(-1) : start);
    }

    /// <summary>Where you are on a day, and why: a bank holiday or leave first, then a sign in your calendar that you're elsewhere,
    /// then your work plan. The leave and elsewhere rules are background-tools-lib's CalendarDays, shared with
    /// out-of-office.</summary>
    public static (Where Where, string Why, string? Subject) Decide(Config config, IReadOnlyList<Segment> workPlan,
        IReadOnlyList<CalEvent> events, DateOnly day)
    {
        if (DayRules.Weekend(day))
            return (Where.None, "weekend", null);
        var start = day.ToDateTime(TimeOnly.MinValue);
        var end = start.AddDays(1);
        var days = events.Select(e => e.ForRules()).ToList();

        var bank = days.FirstOrDefault(e => DayRules.Covers(e, day) && config.Leave.IsBankHoliday(e));
        if (bank is not null)
            return (Where.Leave, $"bank holiday: {bank.Subject}", null);
        var leave = DayRules.Leave(config.LeaveRules, days, day);
        if (leave.DayOff)
            return (Where.Leave, $"leave: {leave.Entries[0].Subject}", null);

        var away = DayRules.Elsewhere(config.ElsewhereRules, days, day,
            e => string.Equals(e.Subject.Trim(), config.Office.Title, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(e.Subject.Trim(), config.Remote.Title, StringComparison.OrdinalIgnoreCase));
        if (away is not null)
            return (Where.Elsewhere, away.Why, away.Event.Subject);

        var today = workPlan.Where(s => s.Start < end && s.End > start).ToList();
        if (today.Any(s => s.Location == "office"))
            return (Where.Office, "work plan: office", null);
        if (today.Any(s => s.Location == "remote"))
            return (Where.Remote, "work plan: remote", null);
        return (Where.None, "no work plan", null);
    }

    private static bool Covers(CalEvent e, DateOnly day) => DayRules.Covers(e.ForRules(), day);

    /// <summary>The title for an elsewhere day: the template with {subject}, without a leading "At " the subject already
    /// has ("At XConf Europe, limited availability" doesn't become "At At ...").</summary>
    public static string Title(string template, string? subject)
    {
        if (subject is null)
            return template;
        var s = subject.Trim();
        if (template.TrimStart().StartsWith("At {subject}", StringComparison.OrdinalIgnoreCase) && s.StartsWith("At ", StringComparison.OrdinalIgnoreCase))
            s = s[3..].TrimStart();
        return template.Replace("{subject}", s, StringComparison.Ordinal);
    }

    /// <summary>What a day's entry should be: all day, no reminder, no one invited.</summary>
    public static JsonObject Body(Config config, EntryStyle style, DateOnly day, string? subject) => Body(config, style, day, day, subject);

    /// <summary>What an entry for the days first to last (inclusive) should be: all day, no reminder, no one invited.</summary>
    public static JsonObject Body(Config config, EntryStyle style, DateOnly first, DateOnly last, string? subject) => new()
    {
        ["subject"] = Title(style.Title, subject),
        ["start"] = new JsonObject { ["dateTime"] = first.ToString("yyyy-MM-dd", En) + "T00:00:00", ["timeZone"] = config.TimeZone.Id },
        ["end"] = new JsonObject { ["dateTime"] = last.AddDays(1).ToString("yyyy-MM-dd", En) + "T00:00:00", ["timeZone"] = config.TimeZone.Id },
        ["isAllDay"] = true,
        ["showAs"] = style.ShowAs,
        ["categories"] = new JsonArray(style.Categories.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
        ["sensitivity"] = "normal",
        ["isReminderOn"] = false,
        ["body"] = new JsonObject { ["contentType"] = "text", ["content"] = config.Body },
    };

    /// <summary>16 hex characters of the SHA-256 of the body's JSON: what was written, to tell when it changes.</summary>
    public static string Digest(JsonObject body) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())))[..16];

    /// <summary>Whether an entry needs rewriting: what it should say changed (its days among it, as the hash covers them),
    /// or someone edited its title or made it not all day (the body says edits are overwritten).</summary>
    public static bool Differs(CalEvent have, JsonObject want) =>
        have.Hash != Digest(want) || have.Subject != (string)want["subject"]! || !have.AllDay
        || !string.Equals(have.ShowAs, (string)want["showAs"]!, StringComparison.OrdinalIgnoreCase);
}
