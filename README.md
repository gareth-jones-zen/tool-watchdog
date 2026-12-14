# tool-watchdog

Are the tools that run by themselves still producing what they should?

A line in a log saying "alive" proves a watcher is running, not that anything comes out of it. tool-watchdog checks
the products themselves (the newest report filed, the latest prep written, the queue a triage run stamps), and how
fresh each should be; that each watcher has logged lately; and that each scheduled task is there, enabled, run lately
and not failing or overdue; that files meant to stay small (instruction files an AI agent loads, say) are within their
budgets; that markdown files' frontmatter reads; and that a git repository in OneDrive hasn't been rolled back by
it. On a schedule, it raises each new problem once, as a notification and an item in a review queue, so you hear
when something stops rather than whenever you next look.

```
tool-watchdog check --problems
STALE output Preps written: 3 working days old (expected within 2 working days)  [meeting-preps]
STALE log    mail-triage: last logged Wed 18 Nov 09:12
STALE task   team-leave sync: last run failed (0x1)
STALE task   report-queue run: running since 08:47, past its 30-minute limit
STALE stopped usage-report run: its run from Mon 07 Dec 21:07 was stopped before it finished (its 5-minute limit, or ended by hand)
STALE size   Instructions: 212 lines, 21,400 characters in 2 files (budget 200 lines, 20,000): over by 12 lines and 1,400 characters
STALE frontmatter Frontmatter: 1 file doesn't read: projects\x.md line 3 (': ' in an unquoted value). Fix: my-fixer --fix
STALE git    git rollback: this folder's git state looks rolled back by a sync client (OneDrive): refs/heads/main-LAPTOP01 is a conflict copy: nothing will commit until it's repaired (right-hand repair-git, a preview first; never git push --force)
```

Windows only (Task Scheduler, notifications). Built in .NET 11 with Native AOT: no runtime to install.

## Install

1. Download `tool-watchdog-<version>-win-x64.zip` from [Releases](https://github.com/gareth-jones-zen/tool-watchdog/releases).
2. Unzip it to a folder that will stay put, such as `%LOCALAPPDATA%\Programs\tool-watchdog`.
3. Run `tool-watchdog config`, write your checks into the file it names, and try `tool-watchdog check`.
4. `tool-watchdog autostart on` runs it by itself (registering the task needs you at the console).

It holds two programs: `tool-watchdog.exe`, for a console, and `tool-watchdog-background.exe`, the same program with
no window, which the scheduled task runs.

## Commands

```
tool-watchdog check              every check, fresh or not (exit 1 if anything is stale)
    --problems                   only what's wrong
    --json                       as JSON
    --brief                      a line for a session briefing: all fine, or the problems (one per line)
tool-watchdog run                the scheduled pass (below)
    --now TIME                   check and run: as though it were TIME (yyyy-mm-ddThh:mm)
tool-watchdog autostart on       run every few minutes, at logon and after unlocking: off, restart, status
tool-watchdog config             create the settings file (if missing) and say where it is
```

**Exit codes:** 0 done (for `check`, nothing stale); 1 something stale, or `run` failed; 2 settings or arguments.
An `autostart` change Task Scheduler refuses (or a task that's another copy's) is one line, with "Run `autostart on`
again in a minute." where retrying may help, and exit 1.

## The scheduled pass: `run`

- **Only inside the watched hours** (`[schedule]`, Monday to Friday 08:00-19:00 by default). Outside them it checks
  nothing and exits at once, so the task can run every 15 minutes, all the time, at almost no cost, and you change
  the hours in the settings rather than re-registering the task.
- **A problem is raised only once it's been seen on `confirm_runs` passes in a row** (default 2; 0.3.0). On waking,
  every tool starts at once and the watchdog can look before the others have caught up, so one stale pass is a blip:
  if it clears on the next pass, it was never raised. A real problem reaches you one pass later.
- **A new problem is raised once:** one notification (several at once share it), and, with `[review]`, an item in a
  review queue (type `stale`, or `stopped` for a job stopped before it finished (0.9.0), with the check's name, kind,
  tool and when it was first seen). While it lasts it isn't
  raised again. **When it clears, its item gets a `cleared` time**, so whoever reads the queue can say it recovered.
- **What it has raised is kept in `state_file`**, and each pass logs one line to `log_file`.
- **A pass that fails** (it can't write its state, say) notifies once, until a pass succeeds again. **Just after a wake
  or logon** (within `settle_minutes`, default 5; 0.8.0), a failure that passes by itself (a file held open, the
  network not back) is logged as "settle: held, not notified" and left to the next pass, a few minutes later, rather
  than notified (background-tools-lib's `Settle.Hold`). It isn't retried within the pass, as a pass that failed
  part-way could add its review items twice. The "run failed" line names the method an access denied came from when
  .NET's message names no file, and the state file's replace is retried for about 5.5 seconds, then names the file.
- **Why a scheduled job rather than a watcher:** a watcher that stops or hangs goes quiet, and noticing that is this
  tool's job. A job starts afresh every time, Task Scheduler records each run, and the unlock trigger catches up after
  sleep (waking always ends in an unlock, and a repetition trigger may skip runs missed while asleep).
  `after_unlock_minutes = 0` registers no unlock trigger (0.6.0): the next repetition then catches up instead.

`check` runs every check whatever the time; only logs are judged by the watched hours (a log quiet overnight isn't a
problem).

## Settings

`%APPDATA%\tool-watchdog\config.toml` by default (`--config` or `TOOL_WATCHDOG_CONFIG` for another). Paths are relative
to the settings file, with `~` and `%VARIABLES%`.

```toml
base = "base-config.toml"         # optional: settings shared with other tools (see below)
root = ".."                       # files under it are shown relative to it (default: this folder)
notify = true                     # run: a notification for each new problem
state_file = "..."                # default %LOCALAPPDATA%\tool-watchdog\state.json
log_file = "..."                  # default %LOCALAPPDATA%\tool-watchdog\tool-watchdog.log
settle_minutes = 5                # optional (0.8.0; usually in the base): a failed pass this soon after a wake is held; 0: off
pause_file = "%EA_LOCAL%/pause.json"   # optional (0.10.0; usually in the base): right-hand's pause, below

[[output]]                        # a product a tool should keep producing
name = "Preps written"
tool = "meeting-preps"            # who produces it, so a stale line says where to look
files = ["../meetings/preps/20*.md"]   # one pattern or a list (* and ? within a folder; not recursive)
date = "name"                     # name: the newest YYYY-MM-DD (or YYYY-MM) in a file name
                                  # modified: the newest file's time; json:<field>: an ISO time in a JSON file
working_days = 2                  # or days, or hours (default: 7 days); working days are Monday to Friday
from = "2026-11-23"               # optional: only check from this date (a known start), or until one
until = "2027-01-01"
writes = true                     # optional (0.10.0): the product is a write the tool makes; "paused" while it's paused

[[log]]                           # a watcher's log, with a timestamped line ("2026-11-18 09:00:00 ...")
name = "mail-triage"
file = "%LOCALAPPDATA%/my-tools/mail-triage.log"
hours = 2                         # how long it may be quiet within the watched hours (default 2)

[[size]]                          # files that must stay within a budget (0.4.0; see below)
name = "Instructions"
files = ["CLAUDE.md", "rules/**/*.md"] # one pattern or a list, relative to this file; ** is any depth of folders
total_lines = 200                 # all the matched files together; each budget is optional, but give one
total_chars = 20000
each_chars = 15000                # any one file
required = false                  # true: no file matching is a problem (default false)

[[frontmatter]]                   # markdown files whose headers must read (0.8.0; see below)
name = "Frontmatter"
files = "../**/*.md"              # one pattern or a list, relative to this file; ** is any depth of folders
exclude = ["../archive/**"]       # optional: patterns left out (a folder alone leaves out everything in it)
fix = "my-fixer --fix"            # optional: said in the problem line

[[git]]                           # a git repository a sync client could roll back (0.12.0; see below)
name = "git rollback"             # optional (default "git rollback")
repo = ".."                       # the repository's top, relative to this file
confirm_runs = 1                  # optional (default 1): its own, as none of its signals is a blip

confirm_runs = 2                  # raise a problem once it's seen on this many passes in a row (1: at once)

[tasks]                           # scheduled tasks: there, enabled, run within `days`, last run not failed, not overdue
names = ["mail-triage watch", "team-leave sync"]   # bare names: looked for in the user's task folder, then the root
days = 14
register_hint = "register-tasks.ps1"   # optional: said after "not registered" and "half moved"
overdue_grace_minutes = 10        # optional (0.8.0): how long past its time limit a running task may go

[tasks.settings]                  # optional (0.7.0): each task's tool settings file, to compare with its [schedule]
"team-leave sync" = "team-leave.toml"                                  # a job
"mail-triage watch" = { file = "mail-triage.toml", kind = "watcher" }  # a watcher

[schedule]                        # background-tools-lib's shared [schedule] keys
days = "Mon-Fri"                  # or "Mon,Wed,Fri", a list, or "every day"
hours = "08:00-19:00"
every_minutes = 15                # autostart: how often run runs
at_logon = true
after_unlock_minutes = 1          # and this long after each unlock; 0: no unlock trigger

[review]                          # optional: where run puts its items (background-tools-lib's ReviewQueue)
file = "%LOCALAPPDATA%/my-tools/review.json"
source = "watchdog"
```

The file is read strictly: an unknown setting, or one of the wrong type, is an error that names it.

### Tasks: results, overdue, and where they're found

**A last result that isn't a failure:**

| Result | Means |
|---|---|
| 0 | Succeeded |
| 0x41301 | Running |
| 0x41303 | Not yet run |
| 0x41306 | Terminated (Task Scheduler ended the run before it finished): a watcher ended by a restart or logoff is fine; a job is checked as stopped (0.9.0, below) |
| 0x41325 | Queued (0.8.0) |
| 0x800710E0 | A trigger refused because an instance was already running (0.8.0): a task registered to ignore a new instance records this when its schedule fires during a long run |
| 0x8004131F | Already running (0.8.0) |

Anything else is "last run failed (0x...)".

**Overdue** (0.8.0): a task that has been Running longer than its execution time limit plus `overdue_grace_minutes`
(default 10) is a problem, "running since 08:47, past its 30-minute limit": a hung job, which a "running" result used to
hide until Task Scheduler stopped it. A task with no limit (a watcher, registered with none) is never overdue; "not
run since" still catches one that has stopped. One that's Queued when its last run started more than 30 minutes ago is
a problem too (Task Scheduler doesn't record when it was queued, so the last run's start is the measure). The limit is
read from the task's definition, so nothing needs setting here.

**Stopped** (0.9.0): a job (a task with a time limit) that isn't Running or Queued and whose last result is 0x41306
was ended before it finished: Task Scheduler stopped it at its limit, or someone ended it by hand (the result can't
say which; only event 329 against 330 in Task Scheduler's own history can, and that log is circular and can be
switched off, so it isn't used). Overdue can't see this, as Task Scheduler stops the run at the limit. It's its own
check, kind `stopped`, after the task lines, so it's raised and cleared on its own, not hidden behind another problem
on the same task; the task's own line stays ok.

```
ok    task   usage-report run: ready, last run Mon 07 Dec 21:07
STALE stopped usage-report run: its run from Mon 07 Dec 21:07 was stopped before it finished (its 5-minute limit, or ended by hand)
```

- **The sleep guard.** A computer that sleeps mid-run can freeze a job while Task Scheduler's clock runs on, so the
  job is stopped at its limit through no fault of its own. If the System log has a Kernel-Power 506 (entering Modern
  Standby) or 42 (entering sleep) from **a minute before the run started to its start plus its limit**, the stop is a
  note on the task line, not a problem: `ok task x run: ready, last run Fri 04 Dec 14:16 (stopped while the laptop
  slept)`. A Kernel-General 12 (the system starting) in the same window gives "(stopped by a restart)". The guard leans
  towards raising: a sleep it misses gives a problem that clears itself at the job's next good run.
- **The System log is read only when a stopped job is found,** once, in the same PowerShell call that reads the tasks,
  from a minute before the earliest stopped run's start; a normal pass doesn't touch it. **If it can't be read**, the
  stop is raised anyway, with "(the System log couldn't be read, so a sleep isn't ruled out)".
- **A watcher** (no limit) ended by a restart or logoff gets the same 0x41306, and is fine, as before.
- **Raised like any other problem:** once seen on `confirm_runs` passes, one notification and one review item, of type
  **`stopped`** (the item's title is the check's name and words), so its guide can say what to do; when the job next
  runs cleanly (its result goes back to 0), the item gets its `cleared` time. A stopped run of a job that runs every
  few minutes is usually replaced by its next run before it's confirmed; one that runs hourly or daily is raised at
  the next pass inside the watched hours, if it hasn't run cleanly since.
- **A guide line for the review queue's `[guide]`**, if you use one (right-hand's `config/review-queue.toml`):

```toml
"watchdog/stopped" = "A scheduled job Task Scheduler stopped before it finished (its time limit, or ended by hand), outside a sleep. If it has a 'cleared' time, its next run worked: a line to the owner, then done. If not, read the tool's log at that time (what it was waiting on) and look for event 329; a stop in a wake or logon rush is a one-off, done. A second within a week means the job needs a faster run or a longer limit, which is in the tool's code (a release): add an inbox item for it, then done."
```

**Where each task is looked for** (0.8.0): the names in `[tasks]` stay bare, and each is looked for first in the
user's own task folder, `\right-hand\<username>\` (or the folder in `RIGHT_HAND_TASK_FOLDER`, for a test or a second
install), then in Task Scheduler's root, where tasks were registered before. So the watchdog keeps working before,
during and after tools move their tasks into the folder.

| Found | Means |
|---|---|
| In the folder | Checked as above |
| Only in the root | Checked as above, with the note "in the root, the old place": not a problem |
| In both | A problem: "registered twice, in \right-hand\<username>\ and the root" |
| Disabled in the folder, with one still in the root | A problem: "half moved: ... register it again" (with `register_hint`): a move into the folder that didn't finish |
| In neither | "not registered", as before |

The folder is worked out by background-tools-lib's `TaskFolder` (the same code each tool registers its task with), so
the watchdog always looks where the tools put them. A folder that doesn't exist yet simply has no tasks. The watchdog's own scheduled run doesn't inherit a test
environment, so it always reads the user's real folder.

**`[schedule]`** (0.7.0) is background-tools-lib's shared scheduling table (WinBackground's `ScheduleSettings`), read
by its parser: `every_minutes`, `daily_at`, `at_logon` and `after_unlock_minutes` set the watchdog's own task;
`days`, `hours` (and `end_date`) are the hours it checks within. A change takes effect at `autostart on`, and
`autostart status` says when the settings no longer match the registered task. `confirm_runs` is the watchdog's own,
so it's a top-level setting; in `[schedule]` (0.6 and earlier) it's still read, but not together with the top-level one.

**Schedule drift, `[tasks.settings]`** (0.7.0): name a task's tool settings file and the watchdog reads that file's
`[schedule]`, works out its fingerprint (a job's every_minutes, daily_at, at_logon and after_unlock_minutes; a watcher
just starts at logon) and compares it with the one the task recorded when it was registered. **Settings changed since
then is a problem**, "settings changed since registration: run `<tool> autostart on`", raised like any other. A task
registered before schedules were recorded, or a settings file with no `[schedule]`, gets a note in the line, not a
problem. **Spell the tool's `[schedule]` out in full**: a key left to the tool's own default is read here as the
library's default (`at_logon` true, `after_unlock_minutes` 0, no `every_minutes`), so a tool whose own default differs
would look changed. Paths are relative to the watchdog's settings file; a string is a job, `{ file, kind = "watcher" }`
a watcher.

**`base`:** several tools built on the shared library can keep their common settings in one file. Its `[paths]` are
variables for this file's paths (`%EA_LOCAL%`), and a table such as `[review]` applies only if this file has that
section too, its own keys winning. The loader is background-tools-lib's `PyCompat.BaseSettings`.

### An output nothing has produced yet: "not started" (0.11.0)

A new entry, or one for a tool that hasn't run yet, used to be stale at once ("nothing found"), so entries were held
back, commented out or given a `from` date until the first product arrived. Now the watchdog remembers when it first
checked each `[[output]]`, and whether a file has ever been found for it:

| Files found now | Ever found before | Since the first check | Result |
|---|---|---|---|
| Yes | either | any | As always: the newest file's age against the limit; remembered as started |
| No | Yes | any | **Stale: "nothing found"**: it existed, and now it's gone |
| No | No | within the entry's own limit | **Not started:** `-     output Sam's digest: not started yet (first checked Mon 14 Dec; a problem after 3 days)`. Not a problem, and never raised |
| No | No | past the limit | **Stale:** `nothing found since first checked Mon 14 Dec (expected within 3 days)` |

- **The time to start is the entry's own `days`, `working_days` or `hours`**, counted the same way (working days skip
  the weekend; hours from the first check's time): how long you already said a product may take. There's no new
  setting.
- **`from` still works** for a start date that's known (a job's first due date): outside `from`/`until` the output
  isn't checked at all, so its first check, and its time to start, begins on the `from` day.
- **Remembered beside the state file**, in `<state_file name>-outputs.json` (`{ "Sam's digest": { "first_checked":
  "2026-12-14T10:00:00", "started": false } }`). Both `check` and `run` read and write it, so a session briefing and the
  scheduled pass agree; `run` writes it only inside the watched hours. Entries no longer in the settings are dropped,
  so **renaming an entry starts its time again**, and a new machine or a wiped state folder is a new start too. A file
  that won't read is taken as empty. **If it can't be written**, an output that would read "not started" is stale, as
  before 0.11.0, and says why: `nothing found (the record of when outputs were first checked couldn't be saved, so it
  isn't given time to start)`.
- **In `--json`** a not-started output has `"skipped": true` and `"started": false` (and `"started": false` stays once
  it's stale for never starting); `--brief` and `check --problems` leave it out, like an output outside its dates.
- **A paused tool's write** (`writes = true`, below) with nothing found reads "paused", as before, and a first check
  made while it's paused isn't recorded: its time to start begins when it's checked unpaused.

### Right-hand's pause: `writes` and the pause file (0.10.0)

`right-hand pause` stops tools writing or sending in the owner's name (background-tools-lib's `Pause`), but their tasks
keep running, reading and logging. So the watchdog keeps watching logs and tasks as ever (a stopped task is still a
fault), and excuses only the products that are writes:

- **`pause_file`** (top level, usually from the base config beside `journal_file`) names the pause file. Given, two
  things happen; not given, neither.
- **The pause file is checked** (kind `pause`, name "Pause file", tool `right-hand`), first in the list. A file that's
  there but won't read holds every tool's writes, by hand too, so it's a problem, raised like any other: "can't read
  ...: every tool's writes are held until it reads; `right-hand resume` rewrites it". A file that reads says what's
  paused (`ok    pause  Pause file: reads; paused (all) since Wed 18 Nov 17:00, until resumed: leave`), or "reads;
  nothing paused" (no file yet is the same). A pause in force isn't raised: the session briefing counts its days.
- **An `[[output]]` with `writes = true`** (it needs `tool`, the tool whose pause it follows) reads **paused**, never
  stale, while a pause is in force over that tool (`all`, or the tool's own), soft or hard, or the file won't read:
  `paused output Rooms booked: paused (all) since Wed 18 Nov 17:00, until resumed: leave; 3 working days old (expected
  within 2 working days)`. It isn't raised, and a problem already raised for it clears. In `--json` it has
  `"paused": true`; `--brief` adds "; 1 output paused with its tool".
- **After the pause, its age counts from when the pause ended** (the latest window over the tool that ended after the
  product was written: from the file's 90-day history, or a pause whose `until` has passed), since the tool writes
  again only at its next run: "1 working day since the pause ended Thu 19 Nov 09:00 (expected within 2 working days)".
  `newest` and `file` are still the product's own.
- Outputs without `writes`, logs, sizes, ages, frontmatter and tasks don't look at the pause.

### Size budgets: `[[size]]`

Some files only work while they stay small: the instructions an AI agent loads at the start of every session, for
example, where each line costs attention and context. A `[[size]]` gives a set of files a budget, and a crossed budget
is a problem like any other: `check` shows it, and `run` raises it once (after `confirm_runs` passes), with a review
item that's marked cleared when the files are back within it.

```
ok    size   Always loaded: 182 lines, 19,400 characters in 2 files (budget 200 lines, 20,000)
STALE size   Rules: 41 lines, 31,200 characters in 3 files (budget 15,000 characters each): over 15,000 each: rules\api.md (16,100)
```

- **`total_lines` and `total_chars`** are for all the matched files together; **`each_chars`** is for any one of
  them, and a crossed one names the files over it. Give any of the three, but at least one.
- **`files`** are patterns relative to the settings file. **`**` matches any depth of folders** (including none),
  skipping hidden folders below it; it doesn't follow junctions or links. A file
  matched by two patterns counts once.
- **Counting:** a line ending (CRLF, LF or CR) is one character, so a checkout's line endings don't change the count,
  and a byte-order mark isn't counted. A last line without a newline still counts as a line.
- **No file matching is fine** unless `required = true`: a budget can be set for files that don't exist yet.
- `--json` adds `lines`, `chars` and `files` (as shown, relative to `root`) to a size check.

### Working files' ages: `[[age]]` (0.5.0)

Tools that download or save things to work on (receipts, emails handed to a handler, screenshots) should tidy them away
themselves once they're done with them, since only the tool knows when that is. An `[[age]]` is the safety net: it
**warns** when anything there is older than it should be, and **never deletes**.

```toml
[[age]]
name = "Claim documents"
tool = "people-first-approvals"          # optional: named in the warning
files = "%LOCALAPPDATA%/my-tools/documents/*"   # one pattern or a list; ** is any depth of folders
days = 30
```

```
ok    age    Claim documents: 2 there, the oldest 3d (limit 30 days)
STALE age    Claim documents: 1 of 3 older than 30 days: documents\abc (41d): is people-first-approvals tidying up?
```

- **A match may be a file or a folder; a folder is as old as the newest file in it** (its own time if empty), so a
  folder still being worked in isn't old.
- **Nothing there is fine.** A crossed limit is a problem like any other: `check` shows it, and `run` raises it once.

### Frontmatter that reads: `[[frontmatter]]` (0.8.0)

A markdown file's frontmatter (the `---` header) is read by more than one program: an editor's preview, pandoc,
GitHub, and tools that read it line by line. A value with `: ` inside, or one starting with a quote and carrying on
after it, breaks the strict readers (pandoc refuses the whole file), and a value folded onto a second line is misread
by the line readers. A `[[frontmatter]]` is the backstop for whatever writes such a header: it checks every matched
file with background-tools-lib's `Frontmatter.Check`, which holds a header to the flat subset of YAML every reader
agrees on (`key: value`, `key: [a, b]`, `key:` with `- item` lines; values plain, single- or double-quoted, on one line).

```
ok    frontmatter Frontmatter: 1,306 files, 342 with a header, all read
STALE frontmatter Frontmatter: 2 files don't read: projects\x.md line 3 (': ' in an unquoted value); notes\y.md line 2 (an unquoted value can't start with '['). Fix: my-fixer --fix
```

- **`files`** and **`exclude`** are patterns relative to the settings file, `**` any depth of folders (hidden folders,
  such as `.git`, are never searched). An exclude that names a folder leaves out everything in it.
- **The line names at most five files**, each with its first problem's line and what's wrong, then "and N more";
  `fix`, if given, is said at the end. `--json` adds `files`, `headers` and `broken` (each problem's file, line, what's
  wrong and, when there's an obvious one, the line as it should be).
- **Only changed files are read again.** `run` keeps each file's size, time and result beside the state file
  (`<state file's name>-frontmatter.json`); `check` uses it but never writes it. A cache that can't be read is
  ignored, so the pass reads every file instead.
- **A file that's only online is skipped** (a cloud file whose content isn't on disk, such as OneDrive's
  online-only files), so a pass never starts a download; so is one in use at that moment. The line counts them.
- **A file without a header is fine.** A problem is raised like any other, once, after `confirm_runs` passes (so a file
  caught mid-write isn't), and its review item is marked cleared when the files read again. It never blocks anything.

### A repository a sync client rolled back: `[[git]]` (0.12.0)

**A `.git` folder in OneDrive (or another sync client) can be rolled back**: after a restart the client may put back its
older copy of the index, the reflog or a branch ref, leaving the newer one as a conflict copy (`main-LAPTOP01`), and a
plain `git commit` then commits the stale index, undoing recent work. The right-hand kit's rollback guard refuses such a
commit (a `pre-commit` hook, and background-tools-lib's `Committer`); **`[[git]]` notices it between commits**, every
pass, so a rollback mid-session is raised before anyone tries to commit.

- **The check is background-tools-lib's `SyncRollback`**, strong signals only: a conflict copy in `.git`, a break in
  the reflog at its tip, a stale index (staged changes the working files don't have, 3 or more), files put back to an
  older committed version (3 or more). Any of them is a problem: "this folder's git state looks rolled back by a sync
  client (OneDrive): ...: nothing will commit until it's repaired (right-hand repair-git, a preview first; never git
  push --force)". The weak signals (files back from history, working-tree conflict copies) aren't checked here:
  `right-hand git-check` lists them.
- **Read-only**: one `git rev-parse`, one `git status` (without git's optional index lock), and a hash and a short log
  only when files are changed. A folder that isn't a repository, or git missing, is skipped with why.
- **`confirm_runs` is the check's own, 1 by default**: none of the signals is a blip on waking, and the point is to
  say it before the next commit. The settings' `confirm_runs` still applies to every other check.
- Raised once, as any problem is: a notification and, with `[review]`, a `stale` item; cleared when the repair is done.

## Building

You need the .NET 11 SDK (`global.json` pins the feature band). Native AOT publishing also needs the Visual Studio C++
build tools. The shared libraries are a sibling checkout of
[background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib):

```
dotnet test -c Release
dotnet publish src/ToolWatchdog.Console -c Release -r win-x64 -o publish
dotnet publish src/ToolWatchdog.Background -c Release -r win-x64 -o publish
```

A tag `v*` builds, tests and publishes a release on GitHub Actions, with SHA-256 checksums and a provenance
attestation.
