# calendar-work-location

Puts an all-day entry in your Outlook calendar for your working days, saying where you're working, so colleagues see
it at a glance: **"Working from home"**, **"Working from the office"**, or **"At XConf Europe"** when you're at a
conference. Days in a row that say the same, within a week, share one entry (Monday to Wednesday "Working from home").
Outlook and Teams' work plan knows office and remote, but people looking at your calendar don't see it, and it has no
"elsewhere"; plenty of people keep entries like these by hand.

```
calendar-work-location plan
```

```
  Mon 23 Nov – Tue 24 Nov  remote     Working from home                   add (2 days)  (work plan: remote)
  Wed 25 Nov               elsewhere  At XConf Europe                     add           (all-day "XConf Europe")
  Thu 26 Nov               office     Working from the office             update (now "Working from home")  (work plan: office)
  Fri 27 Nov               leave      -                                                 (leave: Holiday)
  Sat 28 Nov               none       -                                                 (weekend)
  Sun 29 Nov               none       -                                                 (weekend)
  Mon 30 Nov – Wed 02 Dec  remote     Working from home                   unchanged (3 days)  (work plan: remote)
  ...
23/11 to 20/12: 2 to add, 1 to update, 0 to remove, 1 unchanged (nothing changed)
```

## Install

Windows (x64) only; nothing else is needed.

1. Download `calendar-work-location-<version>-win-x64.zip` from [Releases](https://github.com/gareth-jones-zen/calendar-work-location/releases).
2. Unzip it to a folder that will stay put, such as `%LOCALAPPDATA%\Programs\calendar-work-location`.
3. `calendar-work-location config` creates the settings file; edit the titles. `calendar-work-location sign-in` signs you in (once).
4. `calendar-work-location plan` shows what it would do; `calendar-work-location run` does it; `calendar-work-location autostart on` keeps it
   up to date by itself (when `[schedule]` says: every 15 minutes and at logon by default).

**It needs Calendars.ReadWrite** on Microsoft's "Graph Command Line Tools" app; `sign-in` asks for it.

### Upgrading from work-location (0.1.x)

The tool was called `work-location` until 0.2.0. Its calendar entries keep their hidden `work-location.day` property, so
the renamed tool recognises them and never duplicates them. To move an install: `work-location autostart off`; unzip
0.2.0 to `%LOCALAPPDATA%\Programs\calendar-work-location`; point `log_file` and `state_file` at the new names (or move
the files) and run `calendar-work-location plan`, which should show nothing to create or remove (the body text now
names the new tool, so existing entries are updated once); then `calendar-work-location autostart on` and delete the
old folder.

## How each day is decided

Today and the next `weeks_ahead` weeks (default 4), or, if `weeks_ahead` isn't set, to the same date
`calendar_months_ahead` calendar months on (usually shared from a base file with other calendar tools; the work plan
is read 30 days at a time, as Graph refuses more than 31 days in one request), and with `join_days = "week"` on to
the Sunday ending that week, Monday to Friday:

1. **A bank holiday or leave: no entry.** A bank holiday is one of your own entries whose subject matches
   `leave.bank_holiday_subjects` (by default starting "Bank holiday") or that is in a `leave.bank_holiday_categories`
   category (default "Bank holiday", calendar-bank-holidays' category). Leave is your own entries (no one else
   invited) whose subject matches `leave.subjects` (by default starting "Holiday", "Annual leave", "On leave" or
   "Summer holidays") or in a `leave.categories` category (default "Holiday"), covering at least `leave.min_hours`
   (default 6) of the day. A half day off still gets an entry. Your leave entry already says where you are.

2. **Elsewhere: "At {subject}".** An all-day event whose subject matches `elsewhere.subjects` (conference, summit,
   expo, exhibition, trade show, off-site), or else any event shown as *Working elsewhere* (`show_as_signals`). The
   title uses that event's subject, without a second "At" ("At XConf Europe, limited availability" becomes "At XConf
   Europe, limited availability", not "At At ...").
3. **Otherwise your work plan:** any office time that day gives the office entry, else remote time the remote one.
   Days with no work plan get nothing. Your work plan's "time off" stretches (out-of-office blocks such as travel) are
   ignored.

The leave and elsewhere rules are [background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)'s
`CalendarDays` (0.1.2 on), shared with [out-of-office](https://github.com/gareth-jones-zen/out-of-office), so the two
agree on what a day is.

### One entry for days alike: join_days

With **`join_days = "week"`** (the default), days in a row whose entries would be the same in everything written
(title, show as, categories) share **one all-day entry**, within a Monday-to-Sunday week: Monday to Wednesday at home
is one "Working from home" entry, then Thursday in the office another. A weekend, a bank holiday, leave, a day with no
work plan, a day already in by hand, or a different title ends the run, and a run never crosses into the next week.
The period runs on to the end of its last week (a Sunday), so the last week's entries are written whole. With
**`join_days = "off"`**, every working day has an entry of its own.

- **When a day changes, the entries are reshaped with the fewest writes.** Each entry wanted takes over one of its own
  that already holds some of its days (the same days first, then the same title, then any): days that join up update
  one entry and remove the others (*merged*), and a day that changes inside an entry shortens it and adds the rest
  (*split*). `plan` says which: `update (3 days, was Mon 04 Jan, merging 2 more)`, with a `remove ... (merged into Mon 04
  Jan – Wed 06 Jan)` line for each entry folded in; `update (2 days, was Mon 04 Jan – Fri 08 Jan, split)`.
- **Past days are never changed.** An entry that began before today keeps its start and its title. If today's entry
  would be the same, it runs on into it; otherwise it ends yesterday (or at the last day before the change) and the
  rest is written as new entries. Such an entry is never removed, even when every day ahead of it goes. Today counts as
  ahead, not past.
- **One-day entries already in the calendar** (written with `join_days = "off"`, or by a build that wrote one a day)
  are recognised and folded in: three days at home become one entry, updated, and two removed.

### [leave]

The `[leave]` keys are background-tools-lib's shared leave settings (`subjects`, `categories`, `min_hours`,
`half_day`, `bank_holiday_subjects`, `bank_holiday_categories`; 0.6.0 on): see its README, "`[leave]`: the shared leave
settings". With `base = "base-config.toml"`, a base file's `[leave]` can hold them once for every tool that reads
leave (this tool, calendar-out-of-office, meeting-preps), as long as this file has a `[leave]` section, even an empty
one. The only difference here: `categories` defaults to `["Holiday"]`. Settings from before 0.6.0 that list bank
holidays as leave (`"bank holiday"` in `subjects`, `"Bank holiday"` in `categories`) still give the same plan, and the
log suggests moving them.


**It only ever changes its own entries**, which carry hidden properties: the days they stand for (the first day,
`work-location.day`, and the first and last, `work-location.span`, as `2027-01-04/2027-01-06`) and a hash of what was
written. An entry with the day property alone stands for that one day. The calendar is the only record, so an entry
deleted by hand is written again, and one edited by hand is put back. An all-day entry of yours with the same title
(made by hand) is left alone, and none is added. Past days are never touched. Declined and cancelled events don't count.

**Safety:** if your work plan comes back empty for the whole period while entries would be removed, or a run would
remove more than `max_deletes` (default 10) entries, it changes nothing and says why. An entry merged into a longer one
isn't counted (each of its days keeps an entry, the longer one updated in the same run), so folding four weeks of
one-day entries into weekly ones (sixteen removals) runs with the default; a removal that leaves a day without an entry,
or a second entry for the same days, is counted. With `join_days = "week"`, a run updates and adds first and removes
last, so no day is without its entry part way through. A run that fails is logged, and
notified on the third failure in a row (a run on waking can find the network not up yet), or at once for a
sign-in or a safety stop; once only, until a run succeeds.

**Just after a wake or logon (0.10.0), a network or sign-in failure is tried again quietly** (background-tools-lib's
Settle), and so is Graph throttling (0.10.3: a 429, or a 503 with a Retry-After; every tool runs at once on a wake): after 15 seconds, then every 30, until it works or `settle_minutes` (default 5) have passed, and never later than three minutes into the run, so the last try and its notification finish inside the task's five-minute limit. Each held try is
one log line (`settle: held, not notified: ...`); only a failure still there after the window counts, and its log line
and notification add when it started ("also failing since 08:44, just after waking"). At any other time a failure
counts at once, as before. From 0.10.4 that throttling is mostly avoided: at most three Outlook requests are in
flight at once across all the tools (background-tools-lib's cap; Exchange allows about four per app per mailbox), so
the calendar reads and writes each wait for a slot, held for the call alone and before anything is sent; a wait over
5 seconds is logged, and after 2 minutes the call goes ahead anyway. The work plan (`workHoursAndLocations`) isn't
capped. **A run that sleeps partway through its retries isn't failed for it (0.10.5):** the three minutes are time
awake, as Task Scheduler's limit is (background-tools-lib's `SettleOptions.ForRun` and `AwakeClock`), and a failure
after a wake during the retries is settled from that wake (`settle: the machine slept during the retries and woke at
19:30:41; settling run again from then`); before, a run that slept 85 minutes in a 15-second wait was taken for one
about to be stopped, and a passing "no such host" on waking was notified. The state file is replaced with a retry if
another program has it open for a moment, and a
replace that still fails names the file.

**A 401 gets one fresh token and one more send (0.10.6, background-tools-lib's M365Graph; no change in this tool's
code).** On 5 Dec 2026 a run started, the laptop slept for 35 hours partway through it, and on waking the run failed:
`run failed: GraphRequestException: Graph 401 Unauthorized for GET .../workHoursAndLocations/occurrencesView... "Invalid
token lifetime."`. The token is checked and then used, and a process suspended between the two sends one that was good
when checked and is hours expired. Now the Graph client drops the held token, asks for a new one silently and sends the
same request once more, logged as `Graph 401 (InvalidAuthenticationToken: Invalid token lifetime.): token renewed,
sending again`, and the run finishes. Once per call, for any method (a 401 is a refusal before any service sees the
request); with no new token to be had (the sign-in really has expired), or a 401 again, the first 401 fails the run as
before. It never opens a browser, and **a write that got a 5xx or lost its answer is still never sent again.** The
client also refuses an address with a control character in it before anything is sent.

**A write that may have reached Microsoft is never resent.** Reads, updates and removals are retried on a 429, a 5xx
or a dropped connection (an update rewrites one of its own entries, which has no attendees, so a repeat tells nobody).
A new entry is sent once: only a 429 or a request that never connected is tried again. If adding one gets a 5xx, times
out or loses its connection, the run stops there and fails (logged as "couldn't confirm ... may have gone"), and the
next run reads the calendar back by the hidden property: an entry that landed is kept, one that didn't is added, and a
second entry for the same days is removed (as are the entries it would have merged, if the run stopped before them).

## Pause and the outbound guard

Every change to an entry goes through one write door
([background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib)'s WriteDoor): **the pause first, then,
for an entry added or updated, the outbound guard on its title and body.** Reading the work plan and the calendar, and
`plan`, carry on whatever the door says.

**Who's writing.** `run` is unattended, whether the task runs it or you do (it's the same rules, and it has no `--yes`).
`remove` is yours, by hand.

**The pause** (`right-hand pause`, which writes the file named by `pause_file`):

| Pause | `run` | `remove` (by hand) |
|---|---|---|
| None | Writes as usual | Writes as usual |
| Soft (the default), over all tools or `calendar-work-location` | **Held: nothing written** | Goes, with a line saying so (once) |
| Hard (`--hard`) | Held | **Refused: exit 2, nothing written** ("`right-hand resume` first") |
| The pause file is there but won't read | Held | Refused, exit 2 (fail closed) |

- **Nothing is replayed when the pause ends:** the next run works out each day as it is then and writes that, like any
  run. Past days are never touched, paused or not.
- A run's summary says what it held (`..., 3 held while paused`), and with `[review]` set the door raises one
  `pause/held` item ("calendar-work-location: 3 work-location entries held while paused"). **Each entry is counted once a
  pause**, not once a run: which were counted is kept in the state file (`paused_held`: the action, the days and the kind
  of day, never a title).
- `plan` says first when a run would be held.

**The outbound guard** (`outbound-guard-kit.toml`, any organisation's layer and your own `outbound-guard.toml`, beside
the settings file) checks each entry's title and body as seen by colleagues (`org_domains`; with none, as seen
outside) before it's added or updated: an "At {subject}" title quotes one of your events, so it can carry a
need-to-know term, a personnel phrase or a draft marker.

- **A finding holds that entry:** it isn't written, the run carries on with the others and says `1 held by the
  outbound guard`, the log names the finding by kind and alias (never the term), and with `[review]` set an
  `outbound/held` item is raised (the same entry held again is the same item). A removal after a held entry in the same
  run waits too, as its days may be meant for that entry. `run` is never by hand, so there's no override: rename the
  event, or let that day go without an entry.
- **It fails closed:** a tier that won't read, or no kit tier at all, stops a run that would add or update an entry
  before it writes anything (a safety stop: exit 1, notified at once). `calendar-work-location config` writes the kit's
  tier beside a settings file that has none; in a right-hand folder the kit keeps it.
- **No term in what it prints:** titles in `plan`, the log and the journal show each need-to-know term as `[alias]`.
- A removal sends no new text, so it meets the pause only; so does `remove`'s shortening of an entry that began before
  today.

`calendar-work-location capabilities` prints `pause` and `outbound-guard`, for `right-hand pause status`.

## The shared activity journal

With **`journal_file`** set (top level, or in the base file so every tool shares it: by convention
`journal_file = "%EA_LOCAL%/journal.jsonl"`), each entry it adds, updates or removes is also **one JSON line in a
journal shared by the tools**, written through background-tools-lib's
[ActivityJournal](https://github.com/gareth-jones-zen/background-tools-lib#activityjournal), for a "while you were
away" view. Without it, nothing is written (the default).

```json
{"id":"8a41c0e2d913","when":"2026-11-23T08:00:04.218+00:00","tool":"calendar-work-location","what":"add","by":"auto","subject":"Working from home, Mon 23 Nov 2026","rule":"remote","why":"work plan: remote","item":"AAMkAD...","sensitivity":"normal"}
```

| `what` | When | `undo` |
|---|---|---|
| `add`, `update`, `remove` | `run` (by the task, or by hand: the same rules), `by` `auto` | none: the next run would put it back as the rules say |
| `remove` | `remove`, `by` `hand`, `rule` `by hand` (an entry that began before today is an `update`: it ends yesterday) | `calendar-work-location run` (acts at once; `plan` shows what it would write) |

- **Only what was sent**: never `plan` or a `--dry-run`. A change whose answer was lost (it may or may not have
  landed) has `"outcome": "unconfirmed"`; the next run reads the calendar back as always.
- One line an entry. `subject` is the entry's title and its days (`Working from home, Mon 4 Jan – Wed 6 Jan 2027`);
  `rule` is the kind of day (`office`, `remote`, `elsewhere`, `leave`, `none`); `why` is the plan's reason (`work plan:
  remote`, `no work plan`, `a second entry for the day`, `merged into Mon 04 Jan – Wed 06 Jan`, `began before today: its
  past days kept`); `item` is the entry's event id.
- **Sensitivity**: `normal` for an office or remote day (what colleagues see anyway). An elsewhere or leave day's reason
  quotes another of your events (the conference, the leave entry), so that goes in the subject, the line is `private`
  (a screen shown to others hides the subject), and `why` says only `elsewhere`, `leave` or `bank holiday`.
- **Writing it never fails the run**: a problem is logged (`journal: couldn't write to ...`) and the run carries on.

## Commands

```
calendar-work-location plan               each day: where you are, why, and what a run would change
calendar-work-location run [--dry-run]    make the calendar match
calendar-work-location remove [--dry-run] take out its entries from today on
calendar-work-location autostart on       run every few minutes and at logon (off, restart, status)
calendar-work-location sign-in            sign in to Microsoft (once; opens a browser)
calendar-work-location config             create the settings file (if missing) and say where it is; and the guard's kit tier
calendar-work-location capabilities       what this version honours: pause, outbound-guard
```

`remove` takes out each of its entries from today on; one that began before today ends yesterday instead, so past days
keep theirs.

**Exit codes:** 0 done; 1 failed, or stopped for safety (the outbound guard's settings unreadable among them); 2
settings, arguments or sign-in, or `remove` held at the door (paused hard, or a pause file that won't read): nothing
written.

## Settings

`%APPDATA%\calendar-work-location\config.toml` by default (`--config` or `WORK_LOCATION_CONFIG` for another). Read strictly:
an unknown setting, or one of the wrong type, is an error that names it.

```toml
base = "base-config.toml"         # optional: settings shared with other tools (background-tools-lib's BaseSettings)
login_hint = "you@example.com"
tenant = "organizations"          # or your organisation's tenant id
msal_cache = "..."                # optional: another tool's token cache, to share its sign-in
time_zone = "GMT Standard Time"   # optional (a Windows name); default this PC's
log_file = "..."                  # optional; default %LOCALAPPDATA%\calendar-work-location\calendar-work-location.log
state_file = "..."                # optional: only whether runs are failing
journal_file = "..."              # optional: the shared activity journal (usually from the base file)
pause_file = "..."                # optional, usually from the base: right-hand pause's file; not set: never paused
org_domains = ["example.com"]     # optional, usually from the base: your organisation's email domains, for the outbound
                                  # guard (titles are checked as seen by them); not set: as seen outside
enabled = true                    # false: runs do nothing (`remove` takes its entries out)
weeks_ahead = 4                   # today and this many weeks on; wins over calendar_months_ahead
# calendar_months_ahead = 3       # if weeks_ahead isn't set: today to the same date this many calendar months on
                                  # (usually shared from a base file with other calendar tools)
notify = true                     # a notification when runs start failing
max_deletes = 10                  # removals a run may make (a merge into a longer entry isn't counted)
settle_minutes = 5                # optional (0.10.0; top level, usually from the base file): how long after a wake or logon a failure is retried quietly; 0 to 60, 0 off
join_days = "week"                # "week": days in a row alike within a Mon-Sun week share one entry; "off": one a day
body = "Written by calendar-work-location from your work plan and calendar. Changes made here are overwritten."

[office]
title = "Working from the office"
show_as = "free"                  # free (default), tentative, busy, oof or workingElsewhere
categories = []                   # Outlook categories, such as ["Office"]

[remote]
title = "Working from home"

[elsewhere]
title = "At {subject}"
subjects = '\b(conference|summit|expo|exhibition|trade show|off-?site)\b'   # "" for none
show_as_signals = ["workingElsewhere"]

[leave]                           # or in a base file: see [leave] below
subjects = '^\s*(holiday\b|annual leave|on leave|summer holidays?)'
categories = ["Holiday"]
min_hours = 6
bank_holiday_subjects = '^\s*bank holiday\b'
bank_holiday_categories = ["Bank holiday"]

[schedule]                        # when the task runs: see below
every_minutes = 15

[review]                          # optional (background-tools-lib's ReviewQueue): where held writes are raised
file = "%LOCALAPPDATA%/review/pending.json"
source = "calendar-work-location"
```

### [schedule]

When the task runs, in the keys every background-tools-lib tool shares (`every_minutes`, `daily_at`, `hours`, `days`,
`at_logon`, `after_unlock_minutes`, `end_date`): see background-tools-lib's README, "[schedule]: the shared scheduling
settings". This tool's defaults:

```toml
[schedule]
every_minutes = 15
at_logon = true
after_unlock_minutes = 0          # 0: no run after unlocking
```

`autostart on` registers the task from it and records it; `autostart status` says when the settings have changed since
(run `autostart on` again). A change Task Scheduler refuses, or another copy's task, is one line and exit 1 (0.10.2),
with "Run `autostart on` again in a minute." where trying again may help. A run outside `hours` or `days`, or after `end_date`, does nothing. Before 0.5.0,
`every_minutes` and `after_unlock_minutes` were top-level settings: they still work, logged as deprecated, but not
together with `[schedule]`.

**Why "free" by default:** an all-day entry shown as anything else can make you look unavailable all day to people
scheduling with you.

## Building

.NET 11 (see `global.json`), with the shared libraries from
[background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib) checked out beside this repo:

```
dotnet test -c Release
dotnet publish src/WorkLocation.Console -c Release -r win-x64 -o out    # Native AOT
```

A tag `vX.Y.Z` builds a release (`.github/workflows/release.yml`), against the library commit pinned there.
