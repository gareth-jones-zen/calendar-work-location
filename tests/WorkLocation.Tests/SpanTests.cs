using System.Text.Json.Nodes;
using ActivityJournal;

namespace WorkLocation.Tests;

/// <summary>0.9.0: join_days = "week" (the default) writes one entry for consecutive days alike within a Monday-to-Sunday
/// week; its own entries record their span; 0.8.0's one-day entries are merged without tripping max_deletes; an entry that
/// began before today keeps its past days; join_days = "off" is exactly 0.8.0. Every name here is made up.</summary>
public sealed class SpanTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "calendar-work-location-span-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCalendar calendar = new();
    private DateTime now = new(2026, 11, 23, 8, 0, 0);   // a Monday

    private const string Settings = """
        time_zone = "GMT Standard Time"
        weeks_ahead = 1
        [office]
        title = "Working from the office"
        [remote]
        title = "Working from home"
        [elsewhere]
        subjects = '\b(conference|examplecon)\b'
        """;

    public SpanTests() => Directory.CreateDirectory(dir);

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

    private (int Code, string Out, string Err) Run(string extra, params string[] args)
    {
        var path = Path.Combine(dir, "config.toml");
        var settings = extra.Contains("weeks_ahead", StringComparison.Ordinal) ? Settings.Replace("weeks_ahead = 1", "") : Settings;
        File.WriteAllText(path, $"log_file = '{dir}\\wl.log'\nstate_file = '{dir}\\state.json'\n" + extra + settings);
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", path, .. args], new CliHost
        {
            Out = output, Err = errors, Env = _ => null, Now = () => now, Calendar = _ => calendar, Lock = false, Notify = (_, _) => { },
            Settle = SettleTests.Off,
        });
        return (code, output.ToString(), errors.ToString());
    }

    private Config LoadConfig()
    {
        var path = Path.Combine(dir, "plain.toml");
        File.WriteAllText(path, Settings);
        return Config.Load(path, _ => null);
    }

    /// <summary>A one-day entry as 0.8.0 wrote it (the day property and the hash, no span).</summary>
    private void OldEntry(string id, string day, bool office = false)
    {
        var config = LoadConfig();
        calendar.Items.Add(FakeCalendar.OldOwned(id, Planner.Body(config, office ? config.Office : config.Remote, DateOnly.Parse(day), null)));
    }

    private static string LineFor(string output, string start) => output.Split('\n').First(l => l.StartsWith("  " + start, StringComparison.Ordinal));

    [Fact]
    public void Consecutive_days_alike_in_a_week_are_one_entry()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote", "office", "remote");
        var (code, output, error) = Run("", "plan");
        Assert.True(code == 0, error);
        Assert.Equal("  Mon 23 Nov – Wed 25 Nov  remote     Working from home                   add (3 days)  (work plan: remote)",
            LineFor(output, "Mon 23 Nov"));
        Assert.Equal("  Thu 26 Nov               office     Working from the office             add           (work plan: office)",
            LineFor(output, "Thu 26 Nov"));
        Assert.Contains("23/11 to 29/11: 3 to add, 0 to update, 0 to remove, 0 unchanged (nothing changed)", output);

        Assert.Equal(0, Run("", "run").Code);
        Assert.Equal([
            "create 2026-11-23/2026-11-25 Working from home free", "create 2026-11-26 Working from the office free",
            "create 2026-11-27 Working from home free",
        ], calendar.Writes);
        var span = calendar.Items.Single(e => e.OwnedDay == new DateOnly(2026, 11, 23));
        Assert.Equal(new DateOnly(2026, 11, 25), span.OwnedLast);
        Assert.Equal(new DateTime(2026, 11, 26), span.End);

        calendar.Writes.Clear();
        (_, output, _) = Run("", "plan");
        Assert.Contains("unchanged (3 days)", LineFor(output, "Mon 23 Nov"));
        Assert.Equal(0, Run("", "run").Code);
        Assert.Empty(calendar.Writes);
    }

    [Fact]
    public void A_bank_holiday_leave_a_different_title_or_the_weekend_breaks_a_run()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote", "remote", "remote");
        calendar.Items.Add(FakeCalendar.Event("Bank holiday", "2026-11-25T00:00", "2026-11-26T00:00", allDay: true, showAs: "free", categories: ["Bank holiday"]));
        calendar.Week("2026-11-30", "office", "office", "remote", "remote", "remote");
        calendar.Week("2026-12-07", "remote", "remote", "remote", "remote", "remote");
        calendar.Items.Add(FakeCalendar.Event("Annual leave", "2026-12-09T00:00", "2026-12-10T00:00", allDay: true, showAs: "oof"));
        var (code, _, error) = Run("weeks_ahead = 3\n", "run");
        Assert.True(code == 0, error);
        Assert.Equal([
            "create 2026-11-23/2026-11-24 Working from home free",       // the bank holiday on Wednesday
            "create 2026-11-26/2026-11-27 Working from home free",
            "create 2026-11-30/2026-12-01 Working from the office free", // a different title
            "create 2026-12-02/2026-12-04 Working from home free",       // and never across the weekend
            "create 2026-12-07/2026-12-08 Working from home free",       // leave on Wednesday
            "create 2026-12-10/2026-12-11 Working from home free",
        ], calendar.Writes);
    }

    [Fact]
    public void Three_one_day_entries_from_0_8_0_become_one_entry_updated_and_two_removed()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote", "office", "remote");
        OldEntry("a", "2026-11-23");
        OldEntry("b", "2026-11-24");
        OldEntry("c", "2026-11-25");
        OldEntry("d", "2026-11-26", office: true);
        OldEntry("e", "2026-11-27");
        Assert.All(calendar.Items, e => Assert.Equal(e.OwnedDay, e.OwnedLast));

        var (_, output, _) = Run("", "plan");
        Assert.Equal("  Mon 23 Nov – Wed 25 Nov  remote     Working from home                   update (3 days, was Mon 23 Nov, merging 2 more)  (work plan: remote)",
            LineFor(output, "Mon 23 Nov"));
        Assert.Equal("  Tue 24 Nov               remote     -                                   remove \"Working from home\"  (merged into Mon 23 Nov – Wed 25 Nov)",
            LineFor(output, "Tue 24 Nov"));
        Assert.Contains("unchanged", LineFor(output, "Thu 26 Nov"));
        Assert.Contains("23/11 to 29/11: 0 to add, 1 to update, 2 to remove (2 merged), 2 unchanged (nothing changed)", output);

        var (code, runOut, error) = Run("", "run");
        Assert.True(code == 0, error);
        Assert.Equal(["update 2026-11-23/2026-11-25 Working from home", "delete 2026-11-24 Working from home", "delete 2026-11-25 Working from home"],
            calendar.Writes);
        Assert.Contains("0 added, 1 updated, 2 removed (2 merged), 2 unchanged", runOut);
        var kept = calendar.Items.Single(e => e.Id == "a");
        Assert.Equal((new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 25)), (kept.OwnedDay!.Value, kept.OwnedLast!.Value));
        Assert.Equal(3, calendar.Items.Count);

        calendar.Writes.Clear();
        Assert.Equal(0, Run("", "run").Code);
        Assert.Empty(calendar.Writes);
    }

    [Fact]
    public void A_change_ahead_in_an_entry_that_began_in_the_past_ends_it_and_keeps_its_past_days()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote", "remote", "remote");
        Assert.Equal(0, Run("", "run").Code);
        var id = calendar.Items.Single().Id;

        now = new DateTime(2026, 11, 25, 8, 0, 0);   // Wednesday: Monday and Tuesday are past
        calendar.Plan.RemoveAll(s => s.Start.Day == 26);
        calendar.Day("2026-11-26", "office");
        calendar.Writes.Clear();
        var (_, output, _) = Run("", "plan");
        Assert.Contains("update (3 days, was Mon 23 Nov – Fri 27 Nov, split)", LineFor(output, "Mon 23 Nov – Wed 25 Nov"));
        Assert.Equal(0, Run("", "run").Code);
        Assert.Equal(["update 2026-11-23/2026-11-25 Working from home", "create 2026-11-26 Working from the office free",
            "create 2026-11-27 Working from home free"], calendar.Writes);
        var kept = calendar.Items.Single(e => e.Id == id);   // the same entry, its start and title as they were
        Assert.Equal((new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 25), "Working from home"),
            (kept.OwnedDay!.Value, kept.OwnedLast!.Value, kept.Subject));

        // Today changes too: the entry ends yesterday rather than being rewritten, and is never removed.
        calendar.Plan.RemoveAll(s => s.Start.Day == 25);
        calendar.Day("2026-11-25", "office");
        calendar.Writes.Clear();
        (_, output, _) = Run("max_deletes = 0\n", "plan");
        Assert.Equal("  Mon 23 Nov – Tue 24 Nov  remote     Working from home                   update (ends yesterday, was Mon 23 Nov – Wed 25 Nov)  (began before today: its past days kept)",
            LineFor(output, "Mon 23 Nov"));
        var (code, _, error) = Run("max_deletes = 0\n", "run");
        Assert.True(code == 0, error);
        Assert.Equal(["update 2026-11-23/2026-11-24 Working from home", "update 2026-11-25/2026-11-26 Working from the office"], calendar.Writes);
        kept = calendar.Items.Single(e => e.Id == id);
        Assert.Equal((new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 24), "Working from home"),
            (kept.OwnedDay!.Value, kept.OwnedLast!.Value, kept.Subject));
        Assert.Equal(new DateTime(2026, 11, 25), kept.End);
    }

    [Fact]
    public void An_entry_that_began_in_the_past_is_never_removed_when_the_days_ahead_go()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote", "remote", "remote");
        Run("", "run");
        now = new DateTime(2026, 11, 25, 8, 0, 0);
        for (var d = 25; d <= 27; d++)
            calendar.Items.Add(FakeCalendar.Event("Annual leave", $"2026-11-{d}T00:00", $"2026-11-{d + 1}T00:00", allDay: true, showAs: "oof"));
        calendar.Writes.Clear();
        var (code, _, error) = Run("max_deletes = 0\n", "run");
        Assert.True(code == 0, error);
        Assert.Equal(["update 2026-11-23/2026-11-24 Working from home"], calendar.Writes);
        Assert.Single(calendar.Items, e => e.OwnedDay is not null);
    }

    [Fact]
    public void An_entry_that_began_in_the_past_runs_on_when_today_is_the_same()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote", "office", "office");
        Run("", "run");
        now = new DateTime(2026, 11, 24, 8, 0, 0);
        calendar.Plan.RemoveAll(s => s.Start.Day == 26);
        calendar.Day("2026-11-26", "remote");   // Thursday now joins Monday to Wednesday
        calendar.Writes.Clear();
        var (code, _, error) = Run("", "run");
        Assert.True(code == 0, error);
        Assert.Equal(["update 2026-11-23/2026-11-26 Working from home", "update 2026-11-27 Working from the office"], calendar.Writes);
    }

    [Fact]
    public void Off_is_exactly_as_0_8_0()
    {
        // Captured from 0.8.0 (v0.8.0, the same scenario and fake): its plan, run, plan again, writes and log.
        const string expected = """
            == plan 0
              Mon 23 Nov  remote     Working from home                   unchanged     (work plan: remote)
              Tue 24 Nov  remote     -                                   remove "Working from home"  (a second entry for the day)
              Tue 24 Nov  remote     Working from home                   unchanged     (work plan: remote)
              Wed 25 Nov  office     Working from the office             update (now "Working from home")  (work plan: office)
              Thu 26 Nov  office     Working from the office             add           (work plan: office)
              Fri 27 Nov  leave      -                                   remove "Working from home"  (leave: Annual leave)
              Sat 28 Nov  none       -                                                 (weekend)
              Sun 29 Nov  none       -                                                 (weekend)
              Mon 30 Nov  remote     Working from home                   leave alone   (work plan: remote; already in by hand)
              Tue 01 Dec  elsewhere  At ExampleCon                       add           (all-day "ExampleCon")
              Wed 02 Dec  remote     Working from home                   add           (work plan: remote)
              Thu 03 Dec  leave      -                                                 (bank holiday: Bank holiday)
              Fri 04 Dec  remote     Working from home                   add           (work plan: remote)
              Sat 05 Dec  none       -                                                 (weekend)
              Sun 06 Dec  none       -                                                 (weekend)
            23/11 to 06/12: 4 to add, 1 to update, 2 to remove, 2 unchanged (nothing changed)
            == run 0
            23/11 to 06/12: 4 added, 1 updated, 2 removed, 2 unchanged
            == plan 0
              Mon 23 Nov  remote     Working from home                   unchanged     (work plan: remote)
              Tue 24 Nov  remote     Working from home                   unchanged     (work plan: remote)
              Wed 25 Nov  office     Working from the office             unchanged     (work plan: office)
              Thu 26 Nov  office     Working from the office             unchanged     (work plan: office)
              Fri 27 Nov  leave      -                                                 (leave: Annual leave)
              Sat 28 Nov  none       -                                                 (weekend)
              Sun 29 Nov  none       -                                                 (weekend)
              Mon 30 Nov  remote     Working from home                   leave alone   (work plan: remote; already in by hand)
              Tue 01 Dec  elsewhere  At ExampleCon                       unchanged     (all-day "ExampleCon")
              Wed 02 Dec  remote     Working from home                   unchanged     (work plan: remote)
              Thu 03 Dec  leave      -                                                 (bank holiday: Bank holiday)
              Fri 04 Dec  remote     Working from home                   unchanged     (work plan: remote)
              Sat 05 Dec  none       -                                                 (weekend)
              Sun 06 Dec  none       -                                                 (weekend)
            23/11 to 06/12: 0 to add, 0 to update, 0 to remove, 7 unchanged (nothing changed)
            == writes
            delete 2026-11-24 Working from home
            delete 2026-11-27 Working from home
            update 2026-11-25 Working from the office
            create 2026-11-26 Working from the office free
            create 2026-12-01 At ExampleCon free
            create 2026-12-02 Working from home free
            create 2026-12-04 Working from home free
            == log
            removed 2026-11-24 "Working from home" (a second entry for the day)
            removed 2026-11-27 "Working from home" (leave: Annual leave)
            updated 2026-11-25 "Working from the office" (work plan: office)
            added 2026-11-26 "Working from the office" (work plan: office)
            added 2026-12-01 "At ExampleCon" (all-day "ExampleCon")
            added 2026-12-02 "Working from home" (work plan: remote)
            added 2026-12-04 "Working from home" (work plan: remote)
            23/11 to 06/12: 4 added, 1 updated, 2 removed, 2 unchanged
            """;
        calendar.Week("2026-11-23", "remote", "remote", "office", "office", "remote");
        calendar.Week("2026-11-30", "remote", "remote", "remote", "office", "remote");
        calendar.Items.Add(FakeCalendar.Event("Annual leave", "2026-11-27T00:00", "2026-11-28T00:00", allDay: true, showAs: "oof"));
        calendar.Items.Add(FakeCalendar.Event("ExampleCon", "2026-12-01T00:00", "2026-12-02T00:00", allDay: true, showAs: "free"));
        calendar.Items.Add(FakeCalendar.Event("Working from home", "2026-11-30T00:00", "2026-12-01T00:00", allDay: true, showAs: "free"));
        calendar.Items.Add(FakeCalendar.Event("Bank holiday", "2026-12-03T00:00", "2026-12-04T00:00", allDay: true, showAs: "free", categories: ["Bank holiday"]));
        OldEntry("o1", "2026-11-23");
        OldEntry("o2", "2026-11-24");
        OldEntry("o3", "2026-11-24");
        OldEntry("o4", "2026-11-25");
        OldEntry("o5", "2026-11-27");

        var all = new StringWriter { NewLine = "\n" };
        foreach (var command in new[] { "plan", "run", "plan" })
        {
            var (code, output, error) = Run("join_days = \"off\"\nweeks_ahead = 2\n", command);
            all.Write($"== {command} {code}\n{output}{error}");
        }
        all.Write("== writes\n" + string.Join("\n", calendar.Writes) + "\n");
        // Each log line without its time stamp (the first two words).
        all.Write("== log\n" + string.Join("\n", File.ReadAllLines(Path.Combine(dir, "wl.log"))
            .Select(l => l[(l.IndexOf(' ', l.IndexOf(' ') + 1) + 1)..].TrimStart())));
        Assert.Equal(expected.ReplaceLineEndings("\n"), all.ToString());
    }

    [Fact]
    public void An_unconfirmed_add_of_a_span_is_kept_when_it_landed_and_a_second_copy_removed()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote", "office", "office");
        OldEntry("a", "2026-11-23");
        OldEntry("b", "2026-11-24");
        OldEntry("c", "2026-11-25");
        calendar.CreateFail = new M365Graph.GraphDeliveryUnknownException("POST", "/me/events", System.Net.HttpStatusCode.ServiceUnavailable, "busy");
        calendar.CreateLands = true;
        var (code, _, _) = Run("", "run");
        Assert.Equal(1, code);
        // Updates and additions first; the addition stopped the run before the merged entries were removed.
        Assert.Equal(["update 2026-11-23/2026-11-25 Working from home", "create 2026-11-26/2026-11-27 Working from the office free"], calendar.Writes);
        Assert.Contains("couldn't confirm: create 2026-11-26 to 2026-11-27 \"Working from the office\" may have gone",
            File.ReadAllText(Path.Combine(dir, "wl.log")));

        // As if it landed twice.
        var landed = calendar.Items.Single(e => e.OwnedDay == new DateOnly(2026, 11, 26));
        calendar.Items.Add(landed with { Id = "twin" });
        calendar.Writes.Clear();
        var (_, output, _) = Run("", "plan");
        Assert.Contains("(a second entry for the day)", LineFor(output, "Thu 26 Nov – Fri 27 Nov  office     -"));
        (code, _, _) = Run("", "run");
        Assert.Equal(0, code);
        Assert.DoesNotContain(calendar.Writes, w => w.StartsWith("create", StringComparison.Ordinal));
        Assert.Equal(["delete 2026-11-24 Working from home", "delete 2026-11-25 Working from home", "delete 2026-11-26/2026-11-27 Working from the office"],
            calendar.Writes.Order());
        Assert.Equal(2, calendar.Items.Count);
        Assert.Single(calendar.Items, e => e.OwnedDay == new DateOnly(2026, 11, 26) && e.OwnedLast == new DateOnly(2026, 11, 27));
    }

    [Fact]
    public void An_unconfirmed_add_of_a_span_that_never_landed_is_added_by_the_next_run()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote");
        calendar.CreateFail = new M365Graph.GraphDeliveryUnknownException("POST", "/me/events", new TaskCanceledException("timed out"));
        Assert.Equal(1, Run("", "run").Code);
        Assert.Empty(calendar.Items);
        Assert.Equal(0, Run("", "run").Code);
        Assert.Single(calendar.Items, e => e.OwnedDay == new DateOnly(2026, 11, 23) && e.OwnedLast == new DateOnly(2026, 11, 25));
    }

    [Fact]
    public void The_first_run_after_upgrading_merges_four_weeks_of_one_day_entries_within_the_default_max_deletes()
    {
        for (var week = new DateOnly(2026, 11, 23); week < new DateOnly(2026, 12, 21); week = week.AddDays(7))
        {
            calendar.Week(week.ToString("yyyy-MM-dd"), "remote", "remote", "remote", "remote", "remote");
            for (var d = 0; d < 5; d++)
                OldEntry($"{week:MMdd}-{d}", week.AddDays(d).ToString("yyyy-MM-dd"));
        }
        Assert.Equal(20, calendar.Items.Count);
        // Sixteen removals with the default max_deletes (10): every one a merge, so none counted.
        var (code, output, error) = Run("weeks_ahead = 4\n", "run");
        Assert.True(code == 0, error);
        Assert.Contains("23/11 to 20/12: 0 added, 4 updated, 16 removed (16 merged), 0 unchanged", output);
        Assert.Equal(4, calendar.Items.Count);
        Assert.All(calendar.Items, e => Assert.Equal(e.OwnedDay!.Value.AddDays(4), e.OwnedLast));

        // Real removals still count: four weeks of leave would remove four entries.
        for (var week = new DateOnly(2026, 11, 23); week < new DateOnly(2026, 12, 21); week = week.AddDays(7))
            calendar.Items.Add(FakeCalendar.Event("Annual leave", $"{week:yyyy-MM-dd}T00:00", $"{week.AddDays(5):yyyy-MM-dd}T00:00", allDay: true, showAs: "oof"));
        calendar.Writes.Clear();
        (code, _, error) = Run("weeks_ahead = 4\nmax_deletes = 3\n", "run");
        Assert.Equal(1, code);
        Assert.Contains("A run would remove 4 entries, more than max_deletes (3)", error);
        Assert.Empty(calendar.Writes);
    }

    [Fact]
    public void The_journal_has_a_line_an_entry_with_its_days()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote");
        OldEntry("a", "2026-11-23");
        OldEntry("b", "2026-11-24");
        var journal = Path.Combine(dir, "journal.jsonl");
        Assert.Equal(0, Run($"journal_file = '{journal}'\n", "run").Code);
        var lines = new Journal(journal).Read();
        Assert.Equal(["update", "remove"], lines.Select(l => l.What));
        Assert.Equal("Working from home, Mon 23 Nov – Wed 25 Nov 2026", lines[0].Subject);
        Assert.Equal("work plan: remote", lines[0].Why);
        Assert.Equal("Working from home, Tue 24 Nov 2026", lines[1].Subject);
        Assert.Equal("merged into Mon 23 Nov – Wed 25 Nov", lines[1].Why);
        Assert.Equal("Mon 28 Dec 2026 – Fri 1 Jan 2027", Planner.JournalSpan(new DateOnly(2026, 12, 28), new DateOnly(2027, 1, 1)));
    }

    [Fact]
    public void The_hidden_property_records_the_span_and_0_8_0s_day_alone_is_one_day()
    {
        var config = LoadConfig();
        var body = Planner.Body(config, config.Remote, new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 25), null);
        var props = GraphCalendar.Stamped(body)["singleValueExtendedProperties"]!.AsArray();
        Assert.Equal(["2026-11-23", Planner.Digest(body), "2026-11-23/2026-11-25"], props.Select(p => (string)p!["value"]!));

        JsonObject Event(params (string Id, string Value)[] stamp) => new()
        {
            ["id"] = "x", ["subject"] = "Working from home", ["isAllDay"] = true, ["showAs"] = "free",
            ["start"] = new JsonObject { ["dateTime"] = "2026-11-23T00:00:00.0000000" }, ["end"] = new JsonObject { ["dateTime"] = "2026-11-26T00:00:00.0000000" },
            ["singleValueExtendedProperties"] = new JsonArray(stamp.Select(s => (JsonNode?)new JsonObject { ["id"] = s.Id, ["value"] = s.Value }).ToArray()),
        };
        var read = GraphCalendar.Read(Event((GraphCalendar.DayProp, "2026-11-23"), (GraphCalendar.SpanProp, "2026-11-23/2026-11-25")));
        Assert.Equal((new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 25)), (read.OwnedDay!.Value, read.OwnedLast!.Value));
        read = GraphCalendar.Read(Event((GraphCalendar.DayProp, "2026-11-23")));
        Assert.Equal((new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 23)), (read.OwnedDay!.Value, read.OwnedLast!.Value));
        // A span that disagrees with the day property (rewritten by a build that writes only the day): the day alone.
        read = GraphCalendar.Read(Event((GraphCalendar.DayProp, "2026-11-24"), (GraphCalendar.SpanProp, "2026-11-23/2026-11-25")));
        Assert.Equal((new DateOnly(2026, 11, 24), new DateOnly(2026, 11, 24)), (read.OwnedDay!.Value, read.OwnedLast!.Value));
        Assert.Null(GraphCalendar.Read(Event()).OwnedDay);
    }

    [Fact]
    public void Join_days_is_week_or_off()
    {
        var (code, _, error) = Run("join_days = \"month\"\n", "plan");
        Assert.Equal(2, code);
        Assert.Contains("join_days should be \"week\" or \"off\", not \"month\"", error);
        Assert.Equal(JoinDays.Week, LoadConfig().JoinDays);
        Assert.Contains("# join_days = \"week\"", Config.Template);
    }

    [Fact]
    public void Joined_the_period_runs_to_the_end_of_its_last_week()
    {
        now = new DateTime(2026, 11, 24, 8, 0, 0);   // a Tuesday
        Assert.Contains("24/11 to 06/12", Run("", "plan").Out);
        Assert.Contains("24/11 to 30/11", Run("join_days = \"off\"\n", "plan").Out);
    }

    [Fact]
    public void Remove_ends_an_entry_that_began_before_today_at_yesterday()
    {
        calendar.Week("2026-11-23", "remote", "remote", "remote", "remote", "remote");
        calendar.Week("2026-11-30", "office", "office");
        Assert.Equal(0, Run("weeks_ahead = 2\n", "run").Code);
        Assert.Equal(2, calendar.Items.Count);

        now = new DateTime(2026, 11, 25, 8, 0, 0);
        calendar.Writes.Clear();
        var (code, output, _) = Run("weeks_ahead = 2\n", "remove");
        Assert.Equal(0, code);
        Assert.Contains("  Mon 23 Nov – Fri 27 Nov  Working from home  (began before today: ends yesterday)", output);
        Assert.Contains("1 removed, 1 ended yesterday (begun before today).", output);
        Assert.Equal(["update 2026-11-23/2026-11-24 Working from home", "delete 2026-11-30/2026-12-01 Working from the office"], calendar.Writes);
    }
}
