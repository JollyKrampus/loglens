# LogLens

A portable real-time log viewer for Windows 11. Built as a BareTail replacement:
same instant tail-and-highlight feel, plus the things BareTail never had — saved
views for log groups, live filtering, wildcard paths that follow rolling files,
and at-a-glance error counts per environment.

No installer, no service, no account, no telemetry, no licence.

![Three Prod log files merged into one timeline, coloured by severity, with error badges per view in the sidebar](docs/screenshots/merged-timeline.png)

---

## Quick start

1. **Get it.** Download `LogLens.exe` from the
   [releases page](https://github.com/JollyKrampus/loglens/releases) and run it, or
   `scoop install loglens/loglens` (see [Releases](#releases) for the bucket line).
   There is no installer, so there is nothing to uninstall either.
2. **Make a view.** The sidebar starts with Dev, Test and Prod; **View ▸ Add view…**
   makes another. A view is what everything else hangs off — the badge, the alerts,
   the issue list — so make one per environment or per group of services you watch
   together.
3. **Add files.** Drag logs onto the window, or use **Files ▸ Add log file(s)…** or
   **Add wildcard path…** (`app-*.log` follows the roll at midnight). Rename each
   source in **View ▸ Edit current view…**: `Orders API` reads better than
   `prod-app.log`, and that name is what the tabs, the merged timeline and the Issues
   window show.
4. **Merge them.** **Files ▸ Merged timeline for this view** adds a **Merged** tab
   that interleaves every file by timestamp, so a payments timeout and the order
   failure it caused sit on adjacent lines instead of in two windows.
5. **See what keeps breaking.** **Tools ▸ Issues…** (`Ctrl+I`) groups every
   fatal, error and warning into distinct problems — one bug logged ten thousand
   times is one row. The **Application** dropdown narrows it to one source and
   shows how many issues each holds, which answers "which service is noisiest in
   Prod?" in one click. Any row copies out as a Jira ticket.

   ![The Issues window for the Prod view, with the Application dropdown open showing per-application issue counts](docs/screenshots/issues-by-application.png)

6. **Look away.** With LogLens in the background, an ERROR or FATAL line raises a
   Windows notification; clicking it jumps to the view. It is throttled per view so a
   failing service can't bury you, and **Alerts ▸ Send a test alert** checks it
   reaches you before you rely on it.

   ![A LogLens notification for an ERROR line from Orders API in the Prod view](docs/screenshots/alert.png)

The rest of this page explains each of those in depth, and why it works the way it
does.

---

## Releases

Built binaries are on the [releases page](https://github.com/JollyKrampus/loglens/releases) —
download `LogLens.exe` and run it. Nothing to install. What changed in each version
is in [CHANGELOG.md](CHANGELOG.md).

Prefer a package manager? This repository is a [Scoop](https://scoop.sh) bucket:

```powershell
scoop bucket add loglens https://github.com/JollyKrampus/loglens
scoop install loglens/loglens
```

A Scoop install is not a portable one — Scoop gives each version its own folder — so
from 1.5.4 it keeps the workspace in `%APPDATA%\LogLens` and survives
`scoop update loglens`. Update through Scoop rather than **Check for updates**, so
Scoop knows which version you have.

LogLens is also submitted to winget:

```powershell
winget install JollyKrampus.LogLens
```

New packages wait for a volunteer moderator in
[microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs/pull/463042), so if
that says "no package found", the first version hasn't been approved yet; use the
releases page or Scoop meanwhile. Once it's in, each new release reaches
`winget upgrade` automatically. The manifests live in `packaging/winget/`.

### Updating

LogLens checks the releases page once, quietly, a few seconds after startup (turn
this off in Settings). If something newer exists the update dialog opens — nothing
downloads without you asking, and being offline stays silent. **Help ▸ Check for
updates…** opens the same dialog on demand:
one click downloads the new exe, verifies it against the release's published SHA-256
checksum, swaps it in place **right where the exe lives**, and restarts. Your
workspace and issue database are untouched.

The swap needs no installer and no admin rights: Windows allows renaming a running
executable, so the old exe becomes `LogLens.exe.old` (cleaned up on next start) and
the verified download takes its place. If the folder is read-only, the update tells
you instead of failing halfway.

### Workspace compatibility

The workspace format is a contract — teams share these files across versions. New
settings are always additive with sensible defaults, so **older workspaces load in
newer versions unchanged**, and unknown fields written by a newer version are ignored
rather than fatal, so downgrade also works. CI enforces this: a test loads a
workspace exactly as v1.1.0 wrote one and fails the build if anything is lost.

### Windows will warn you the first time

Windows tags anything downloaded from a browser with the *Mark of the Web*, and
SmartScreen warns about executables it has no reputation for. It is not claiming the
file is malicious — it is saying nobody has vouched for it. An unsigned, 64 MB,
self-extracting binary is a worst case for those heuristics.

Clear it in one line:

```bash
Unblock-File .\LogLens.exe
```

Or right-click the file → Properties → tick **Unblock**.

To confirm the download is exactly what CI built, compare it against `SHA256SUMS.txt`
on the same release:

```bash
Get-FileHash .\LogLens.exe -Algorithm SHA256
```

Silencing the warning properly needs Authenticode code signing. The only cheap route
is [Azure Artifact Signing](https://azure.microsoft.com/en-us/pricing/details/trusted-signing/)
(formerly Trusted Signing) at about $10/month, which has an official GitHub Action and
would slot into the release job. A traditional OV certificate runs $200–600/year and,
since June 2023, requires the key on FIPS 140-2 Level 2 hardware.

That was an easy no while this was a private repo with one user. The repo is public
now, so it is a live question rather than a settled one: anyone who finds a release
meets SmartScreen with nothing vouching for the file. Nothing has been decided either
way — until it is, the published checksum is the honest answer.

### Cutting a new one

```bash
git tag -a v1.2.0 -m "what changed" && git push origin v1.2.0
```

That's it. CI builds it, runs the checks, and publishes a release with the Windows exe,
both macOS tarballs and their checksums attached, plus generated notes.

Before tagging, bump `<Version>` to match in **all three** project files — `LogLens`,
`LogLens.Core` and `LogLens.Avalonia` are kept in lockstep. `LogLens.csproj` is the one
that matters most: the About box and the update check both read it from the assembly.

### What CI does, and why it's shaped that way

Every push to `main` and every pull request runs **build-windows** — the other two
jobs skip. It restores, builds the WPF app with warnings-as-errors, builds the Avalonia
app, then runs three suites: `tests/RuleCheck` (each piece on its own),
`tests/Integration` (the features end to end, against real files) and `tests/UiSmoke`
(the real `LogLens.exe`, clicked through with UI Automation). Nothing is published;
the only artifact is the smoke test's screenshots. A run is a few minutes.

**Tags and manual runs** do more. `build-windows` additionally publishes the portable
exe and its `SHA256SUMS.txt`; **build-macos** runs on a macOS runner and produces the
two `LogLens.app` tarballs and their checksums. Each uploads its output as an artifact
with 1-day retention. On a tag a third job, **release**, downloads both and creates the
GitHub release with all four files attached.

For a stable tag (no `-`), a fourth job, **packages**, points the package managers
at that release. It takes the exe's hash from the release's own `SHA256SUMS.txt`,
updates the Scoop manifest, writes and submits the winget manifest, and opens a PR
here with both. Without that job, every release would leave `scoop update` and
`winget upgrade` offering the old version until someone remembered. Doing it by hand
also invites the one mistake that matters, a hash that doesn't match the download.
The job needs a `WINGET_TOKEN` repository secret: a classic token with
`public_repo` scope, because opening a PR on `microsoft/winget-pkgs` needs
an account with access beyond this repo. Without the secret, the job only warns.

Artifacts are used only because they have to be. Every job starts on a clean machine,
and the release job needs the output of two *different* runners — one Windows, one
macOS — in the same place. That is the case artifacts exist for, and the 1-day
retention says what they are: a hand-off inside one run, not a deliverable. The
binaries themselves live as release assets.

What forces the shape:

- **Windows runners are unavoidable.** WPF will not build on Linux, and neither will
  `tests/RuleCheck` — it exercises the Windows-only sound library — or
  `tests/UiSmoke`, which needs the WPF app and a desktop to run it on.
  `tests/Integration` references only the cross-platform core and runs anywhere.
- **The Mac build needs a real macOS runner**, so executable bits and tar metadata
  come out right.

This repo is public, where GitHub Actions costs nothing, so the runner-minute
arithmetic that shaped earlier versions of this workflow no longer applies.

Need a one-off binary without tagging? Actions tab → **build** → *Run workflow*.

---

## macOS (early)

Since 1.5.0 each release also carries `LogLens-macos-osx-arm64.tar.gz` (Apple
Silicon) and `LogLens-macos-osx-x64.tar.gz` (Intel): a self-contained
**`LogLens.app`** — **nothing to install**, the .NET runtime and UI toolkit are
baked in, exactly like the Windows exe — over the same core: tailing, views,
merged timeline, severity chips, filters, highlight rules, the per-view issue
database and Jira tickets, find-in-tab (`Cmd+F`, `Cmd+G` / `Shift+Cmd+G`), opening a
log in your text editor or showing it in Finder, and alerts. The bundle carries the
same icon as the Windows app (both are rendered from one piece of artwork by
`tools\New-AppIcon.ps1` / `New-MacIcns.ps1`). (Releases before 1.5.3 shipped a bare
binary instead of a bundle; 1.5.2 named it `LogLens`, earlier ones `LogLens.Avalonia`.)

What differs from Windows, on purpose
([ADR 0002](docs/adr/0002-macos-parity-scope.md)):

| | Windows | macOS |
|---|---|---|
| Find in tab | `Ctrl+F` | `Cmd+F`; `Cmd+G` / `Shift+Cmd+G` (and `F3` / `Shift+F3`) step |
| Archives | `Ctrl+Shift+F`, Files menu, tab button | Files menu, tab button |
| Editor | default app for `.log` (Notepad fallback) | default **text** editor (`open -t`) — macOS hands `.log` to Console.app otherwise |
| Show the file | File Explorer, file selected | Finder, file selected |
| Alert notification | tray balloon; clicking it jumps to the view | Notification Center banner; clicking it opens Script Editor (an unsigned app can't own its notifications) |
| Alert sound | Windows sound library or your own `.wav` | one of the macOS system sounds — chosen separately, so a shared workspace keeps both |
| Taskbar flash | yes | — |
| Self-update | yes | no — download the new release; a quarantined, unsigned bundle can't be swapped in place |

To run it on a Mac — once, from the folder you extracted into:

```bash
xattr -cr LogLens.app
```

then double-click `LogLens.app` like any other app. The workspace is saved to
`~/.config/LogLens/` (a bundle isn't a portable install, so nothing is written
inside the .app).

The `xattr` line matters: the binaries are **not signed or notarised** (that needs
an Apple Developer account, $99/year), and Gatekeeper blocks unsigned downloads
outright rather than warning like SmartScreen. Clearing the quarantine attribute is
the standard workaround for tools you built or trust. The CI has a signing hook
ready to enable the day an Apple account exists.

## Getting it running

```powershell
.\build.ps1
```

That produces a single self-contained executable in `dist\SelfContained\LogLens.exe`
(~63 MB). Copy it anywhere — a USB stick, a jump box, a network share — and run it.
Nothing needs to be installed on the target machine.

If the machines you care about already have the **.NET 10 Desktop Runtime**, you can
build a ~3 MB executable instead:

```powershell
.\build.ps1 -Mode Framework
```

To try it without touching real logs, generate some fake traffic:

```powershell
.\tools\Write-TestLogs.ps1 -Seconds 120
```

That writes `dev-app.log`, `test-app.log` and `prod-app.log` into `.\testlogs\`
with a realistic mix of INFO/DEBUG/WARN/ERROR/FATAL and the odd stack trace.

---

## The idea: views

A **view** is a saved group of log files — `Dev`, `Test`, `Prod`, or
`Order Service`, `Payments`, `Nightly Batch`, however you think about it. Each
view has its own tabs, its own colour stripe in the sidebar, and its own optional
highlight rules.

The sidebar shows a red badge with the error count for each view, so a glance at
the left edge tells you which environment is unhappy without clicking into it.

Everything — views, files, rules, filters, fonts, window position — lives in a
single `loglens.workspace.json`. You can keep several: one per project, one per
incident, one you hand to a colleague. `File ▸ Save workspace as…`.

**Where it's stored:** next to the .exe if that folder is writable (so the whole
thing stays portable), otherwise `%APPDATA%\LogLens`. A file named
`loglens.not-portable` beside the exe forces the `%APPDATA%` location — package
managers create it, and you can too. The status bar always shows the path in use.

---

## Day-to-day

| | |
|---|---|
| **Follow** | Auto-scrolls as lines arrive. Scrolling up switches it off; scrolling back to the bottom switches it on again. |
| **Pause** | Holds incoming lines without dropping them. Unpause and they all appear. |
| **Clear** | Empties the on-screen buffer. Your log file is never written to. |
| **Show / Hide** | Live include/exclude filters. `.*` treats them as regex, `Aa` makes them case-sensitive. |
| **F / E / W / I / D chips** | Severity filter — any combination at once, so "errors, warnings and fatals only" is three clicks. Stack traces and other unclassified lines follow the line they belong to, so filtering to errors keeps each error's trace attached. All chips on = show everything. |
| **Editor** | Opens the tab's log file in your default editor (Notepad if nothing is associated with `.log`; on macOS, your default text editor). Also on the right-click menu, along with "Show in File Explorer" (Finder on macOS). A wildcard tab opens whichever file it is tailing right now. **In the merged view** these act on the *selected line's* source file — every merged line knows where it came from — and "Go to this line's file tab" jumps to that file's tab with the line selected. |
| **Find** | `Ctrl+F` (`Cmd+F` on macOS). Enter for next, Shift+Enter for previous, with a match count. |
| **Archives** | `Ctrl+Shift+F`, or the button on any file tab. Lists that log's rolled-over files, opens one as a read-only tab, and searches them all — see [Archives](#archives). |
| **Opening logs… n/m** | Status-bar progress while the initial tail reads run — with dozens of large files that phase is what makes startup feel slow. If it drags, lower **Load at most N KB when opening** in Settings: 40 files × 2 MB initial window is 80 MB of reads. |

Drag log files onto the window to add them to the current view.

### Keyboard

```
Ctrl+F         Find in the current tab
Ctrl+Shift+F   Browse and search the current log's archives
Ctrl+S         Save the workspace
Ctrl+O         Open a workspace
Ctrl+C         Copy the selected lines
Ctrl+A         Select all
```

---

## Merged timeline

`Files ▸ Merged timeline for this view` adds a **Merged** tab that interleaves every
file in the view into one time-ordered stream, with a colour-coded column showing
which file each line came from.

Timestamps are detected automatically — ISO 8601, NLog's `${longdate}`, log4net's
comma milliseconds, JSON `time`/`@t` fields, syslog, and Serilog's time-only console
format. You are never asked to describe your layout.

**Lines with no timestamp of their own inherit the one above them.** That is what
keeps a stack trace sitting underneath the error that threw it instead of scattering
across the timeline.

### How live merging stays correct

Files are polled independently, so file B's 12:00:01 line can easily arrive before
file A's 12:00:00 line. Re-sorting the whole buffer on every batch would be
O(n log n) several times a second, which is not viable at 200k lines.

Instead LogLens uses a **watermark**, the trick stream processors use: incoming lines
sit in a holding buffer and are only released once they are older than the merge
window (1 s by default). Every file is polled well inside that window, so by release
time nothing earlier can still be coming, and the flush is a plain sorted append.

If a file stalls for longer than the window it breaks that assumption — so that case
is detected and repaired with a full re-sort, and the merged tab's status bar tells
you it happened. If you see that often, raise **Merged timeline delay** in Settings.

---

## Alerts

`Alerts` menu, or `Alerts ▸ Alert settings…`.

Tells you something broke while you were looking elsewhere: a notification, a sound,
and a taskbar flash. Clicking the notification jumps to the view that raised it.

| Setting | Why it's there |
|---|---|
| **Alert at this level or above** | Error by default; drop to Warn if you want more. |
| **Also alert on this pattern** | Regex that fires at *any* level — a specific error code, a customer id. |
| **At most one alert every N seconds, per view** | A service failing hard emits thousands of errors a second. This is what stops that becoming thousands of notifications. |
| **Only when LogLens is not the active window** | No point shouting about a line you're already reading. |
| **Alerts for this view** | Mute dev and test, stay alert to prod. |
| **Sound** | Pick from the Windows sound library — grouped into System, Recommended and everything else — or Browse for your own `.wav`. Selecting one plays it, and the ▶ button replays it. |
| **Use a different sound for FATAL** | On by default, so a fatal is audibly distinct from a routine error without having to look. |

Sounds default to *Windows Notify* for errors and *Windows Critical Stop* for
fatals. A missing or unreadable file degrades to a plain beep rather than
throwing — an alert is the worst possible moment to raise a second error.

`Alerts ▸ Send a test alert` fires a sample so you can confirm it actually reaches
you before you rely on it.

Notifications use a tray-icon balloon rather than a WinRT toast on purpose: WinRT
toasts need a registered AppUserModelID and a packaged identity, which a portable
single .exe copied onto a jump box does not have.

**On macOS** the same settings decide when to alert — the decision is shared code —
but delivery is a Notification Center banner and one of the macOS system sounds
(*Glass* for errors, *Basso* for fatals by default). The Mac sound choice is stored
separately from the Windows one, so teammates on both platforms can share a
workspace without overwriting each other's pick. There is no taskbar flash, and
clicking a banner opens Script Editor rather than jumping to the view — the price of
posting notifications without a signed app. If banners don't appear, allow
notifications for **Script Editor** in System Settings ▸ Notifications.

---

## Issues, and Jira tickets

`Tools ▸ Issues…`

Every fatal, error and warning line is accumulated into a **local SQLite database**,
grouped into *distinct problems*. One bug logged ten thousand times is one row with
a count of ten thousand — not ten thousand rows.

The window is organised by **Fatal / Error / Warn**, each filter showing how many
distinct issues it holds, sorted by severity then by how often each one fires.

The **Application** dropdown narrows the list to one log file — named as its tab is,
so rename a source in the view editor (`Orders API` rather than `app-2026.log`) and
that's what you'll see here. Each entry shows how many distinct issues that
application holds in the selected view, busiest first, so "which service is
noisiest in Prod?" is one click. Click any column header — **Application** included —
to sort by it; the sort survives refreshes. A fault seen in two applications is still
one issue and counts once for each.

### How grouping works, without AI

Occurrences are matched on a normalised signature. Everything that varies per
occurrence is masked — timestamps, GUIDs, IP addresses, file paths, URLs, emails,
hex ids long and short, quoted strings, all numbers, and the digits in lowercase
names like `node7` or `web03` — leaving a skeleton that is identical for every
instance of the same fault. Capitalised names keep their digits (`Int32`, `HTTP2`):
those are things, not ids:

```
2026-08-14 12:52:40.0472|ERROR|Acme.Payments|Timeout calling payments after 864ms for order 5512
2026-08-15 03:11:09.9911|ERROR|Acme.Payments|Timeout calling payments after 12ms for order 99013
   -> both become:  Acme.Payments | Timeout calling payments after <n> for order <n>
```

For .NET logs it does better than that. A stack trace is highly structured, so the
**exception type** and the **method that actually threw** are pulled out and become
part of both the identity and the title:

```
HttpRequestException in PaymentClient.ChargeAsync — Timeout calling payments
```

The same exception reached by a different call path is correctly a different issue.

This is all deterministic regex — no model, no network, no per-line cost, and the
same input always produces the same grouping. That matters more than cleverness
here: a grouping that drifts is worse than one that is merely good.

### The Jira part

LogLens does not talk to Jira. It writes the ticket for you and you paste it in.

- **Copy Jira ticket** puts a full summary and description on the clipboard in Jira
  wiki markup — severity, occurrence count, first and last seen, duration, affected
  environments and log files, the exception and faulting method, a real sample with
  its stack trace, the grouping signature, and a short "still to establish" checklist.
- **Copy as plain text** for anything that doesn't speak Jira markup.
- **Create in Jira…** opens Jira's new-issue form with the summary pre-filled and the
  description already on your clipboard. Needs a Jira URL in Settings.
- **Jira key** — record the key once you've raised it, and **Hide filed** drops it out
  of the list so what's left is what nobody has ticketed yet.
- **Ignore** parks a known-noisy issue without deleting its history.
- **Export visible as CSV** for a spreadsheet.

### Issues are kept per view

The same signature in Dev and in Prod is **two separate issues**, with independent
counts, Jira keys and ignore flags — deliberately. A bug already fixed in dev can
still be live in prod, and dev noise from mid-development must never pollute the
prod list. The Issues window has a view dropdown to focus on one environment;
filing or ignoring an issue in one view leaves the same fault open in the others.

Databases written by 1.3 and earlier (which merged views) migrate automatically on
first open: every row keeps its count, Jira key, notes and ignore flag. A row that
had genuinely mixed views keeps its combined label (e.g. `Prod,Test`) as a legacy
entry, and everything recorded from then on is scoped properly.

### Triage: what to do about each one

Every row in the Issues window carries a verdict — **Fix now**, **File an issue**,
**Watch** or **Ignore** — and a ✨ button.

The verdict in the grid is LogLens's own, from fixed rules over what the database
already holds: impact (severity, and whether the view's name says production) times
urgency (is it still happening, and how fast). A fatal in the last day is *fix now*;
an error that repeats is a ticket; a single error with no stack trace is watched; a
lone error nobody has seen for a month is ignored. The reasons are listed beside the
verdict, so you can disagree with it.

The **✨ Triage** button asks an AI assistant instead — **GitHub Copilot's CLI** or
**Claude's CLI**, whichever is installed (Copilot first), or whichever you choose in
`Tools ▸ Settings ▸ Triage assistant`. Its verdict and reasons replace the rules' in
the panel, are saved with the issue as a note, and if it disagrees with the rules
you are told both. Then one button does what the verdict calls for: **Ignore it**,
**Copy Jira ticket**, or **Copy fix prompt** — a prompt carrying the stack trace,
ready to paste to a coding agent in the repository that writes the log.

What that does and does not mean:

- LogLens itself still makes no network call and stores no token. It starts the
  assistant's own command-line tool, which has its own sign-in.
- Nothing is sent until you press the button, and only that one issue goes: its
  counts, dates and one sample with its stack trace. That sample is a real log line —
  if your logs must not leave the machine, set the assistant to **None**.
- The sample goes on standard input, never on the command line, and the assistant is
  started with no tools. Log text is whatever an application chose to write; it
  should not be able to run anything by being read.
- No assistant installed, not signed in, no answer in two minutes, or an answer with
  no verdict in it: you get LogLens's own verdict and a line saying why.

### Letting Copilot work through the list (MCP)

The same executable is a [Model Context Protocol](https://modelcontextprotocol.io)
server: `LogLens.exe --mcp`. Point GitHub Copilot (VS Code or the CLI), Claude or any
other MCP client at it and the assistant can list the issues most serious first,
read each one's sample and stack trace, and record what it decided.

**Copy MCP setup** in the Issues window puts the configuration on the clipboard with
the right path filled in:

```json
{
  "mcpServers": {
    "loglens": { "type": "stdio", "command": "C:\\Tools\\LogLens.exe", "args": ["--mcp"] }
  }
}
```

Paste it into the client's MCP configuration (`~/.copilot/mcp-config.json` for the
Copilot CLI; in VS Code's `mcp.json` the outer key is `servers`). Then ask, for
example, *"use loglens to triage the most serious issues in Prod"*.

| Tool | Does |
|---|---|
| `list_issues` | Issues, most serious first, with LogLens's verdict. Filter by view or severity. |
| `get_issue` | One issue in full: counts, dates, sample, stack trace, reasons, notes. |
| `add_note` | Records the assistant's conclusion; it shows in the Issues window. |
| `set_ticket` | Records a ticket key, so the issue stops looking new. |
| `set_ignored` | Hides noise (or brings it back). History is kept. |

It is a process the client starts and talks to over a pipe — nothing is hosted and no
port is opened. It reads the database beside your workspace (`--db <path>` for
another), works while LogLens is open or closed, and has no delete: the worst an
assistant can do is hide an issue, which **Show ignored** undoes.

### Where it lives

`loglens.issues.db` sits beside your workspace, so a portable install carries its
history on the same stick. Turn the whole thing off with **Track issues** in Settings
and nothing is written.

Writes are queued and flushed on a background timer — log ingestion never waits on a
disk write, and the queue is capped so a runaway log cannot eat memory.

---

## Log formats

`Tools ▸ Highlight rules ▸ Load preset…` ships four rule sets:

| Preset | For |
|---|---|
| **Severity keywords (generic)** | Anything. Honours a pipe-delimited level field when one exists, falls back to matching `FATAL`/`ERROR`/`WARN`/`INFO`/`DEBUG` anywhere on the line. This is also the default rule set. |
| **NLog / log4net (pipe-delimited)** | `${longdate}\|${level:uppercase=true}\|${logger}\|${message}` — NLog's stock file layout. |
| **NLog JsonLayout** | NLog's `JsonLayout`, one JSON object per line. |
| **Serilog / short levels** | Three-letter levels: `VRB DBG INF WRN ERR FTL`. |

### The level field always outranks the message

Keyword matching alone would mis-colour this real line as an error:

```
2026-08-14 12:52:40.0835|INFO|Acme.Jobs.NightlyBatch|Recovered from a transient error after 3 attempts
```

— it's an INFO line, but the word "error" is in the message. So the default rules
come in two tiers. The first tier only matches a level that is **its own
pipe-delimited field**:

```
(^|\|)\s*(ERROR)\s*\|
```

so a `|Error|` line whose message screams "Fatal error received" still counts as
an error, and the message text can say whatever it likes. The keyword tier below
it catches formats with no pipe fields. That shape also means it doesn't care
whether the level is the second column or the fifth — with one caveat: the level
must not be the *last* column, because a trailing `|Error` can't be told apart
from a message that happens to end in that word. Those layouts fall back to
keyword matching.

Multi-line events get the same protection from the other direction: in a file
whose lines carry timestamps, a line *without* one (a stack frame, captured
STDOUT, any spill-over) is a **continuation** of the event above it, and loose
severity keywords inside it don't count — `STDOUT: ****Fatal error received…`
under an `|ERROR|` entry is detail of that error, not a fresh fatal. Anchored
level-field rules and pure-highlight rules (stack frames) still apply to
continuations, and files with no detectable timestamps keep full keyword
matching everywhere.

Workspaces that still carry untouched defaults from an older release are
upgraded automatically on load; a rule list you've edited in any way is left
exactly as it is (load the preset yourself if you want the new behaviour). The
dedicated NLog preset is still the tightest choice for pipe layouts — it skips
the keyword fallback entirely and adds exception-continuation colouring.

### Multi-line exceptions

`${exception:format=tostring}` spills across several lines that carry no level
field:

```
2026-08-14 12:52:44.1692|ERROR|Acme.Orders.OrderService|Timeout calling payments
System.Net.Http.HttpRequestException: The operation timed out.
 ---> System.TimeoutException: A task was canceled.
   at Acme.Payments.PaymentClient.ChargeAsync(ChargeRequest r)
   --- End of inner exception stack trace ---
```

The NLog preset colours all of it so an exception reads as one block, but those
continuation lines are set to **count as None** — otherwise a single exception
would register as six errors and the sidebar badge would lie to you.

### Checking the presets

```bash
dotnet run --project tests\RuleCheck
```

That classifies known-tricky lines against every preset and prints PASS/FAIL —
including the "INFO whose message says error" case above. Add a case there if you
hit a line that colours wrong.

Two more suites sit beside it, with the same PASS/FAIL output:

```bash
dotnet run --project tests\Integration
```

runs the features end to end with no window — files are written while the app's
own logic tails them: filters, chips, find, rotation, the merged timeline, rules,
alerts, the issue database, triage (with a stand-in for the Copilot and Claude
CLIs) and the MCP server, saving and reopening a workspace, archives. It needs
only the .NET SDK and runs on Windows, macOS and Linux.

```bash
dotnet build LogLens -c Release
dotnet run --project tests\UiSmoke -c Release
```

starts the built `LogLens.exe` and clicks through it (Windows only, and it moves the
mouse while it runs).

To generate NLog-shaped traffic to try it against:

```powershell
.\tools\Write-NLogTestLogs.ps1 -Seconds 60
```

---

## Highlighting

`Tools ▸ Highlight rules`. Rules are checked **top to bottom and the first match
wins**, exactly like BareTail — so keep `FATAL` above `ERROR`, or every fatal line
will be claimed by the error rule.

Each rule has a pattern (plain substring or regex), text and background colours,
a bold flag, and a **Counts as** severity. That severity is what drives the
per-tab counters and the sidebar error badges, so a custom rule like
`OrderRejected` set to *Error* will show up in the badge too.

The panel at the bottom of the dialog lets you paste a real log line and see
which rule claims it, before you commit.

View-specific rules are checked before global ones, so a single view can override
a global rule without affecting the others.

---

## Rolling files

A path may contain `*` or `?`:

```
C:\logs\app-*.log
\\prod-app01\logs\service-????-??-??.log
```

LogLens tails whichever match was written most recently, and when tomorrow's file
appears it follows the roll on its own — no re-pointing the tab at midnight.

It also handles the other rotation styles: if the file is truncated in place or
replaced, the tab resets and picks up the new content instead of going silent or
showing garbage.

---

## Archives

A live tab shows the end of today's file. Yesterday's is one click away: the
**Archives** button on a file tab (or **Files ▸ Browse and search archives…**,
`Ctrl+Shift+F`) lists that log's archived files and searches across all of them.

```
logs\
  app.log                      <- the tab tails this
  app.1.log                    <- found: numbered, beside the log
  archive\
    app.2026-08-13.log         <- found: sub-folder, same base name
    app.2026-08-12.log
    2026-07\app.log            <- found: two levels down
    app-errors.2026-08-12.log  <- not listed: a different log's archive
    app.2026-08-10.zip         <- not listed, but counted: compressed
```

**Finding them.** LogLens never reads your `NLog.config`; it works from the one thing
every archive layout shares — the archive keeps the live file's base name. It looks
beside the log for that name plus a number (`app.1.log`, `app_2026-08-14.log`,
`app.log.3`), and up to two sub-folders down for that name with or without one. For
a wildcard tab, every other match of the wildcard is an archive too: yesterday's
`app-20260813.log` belongs to today's. The match is deliberately strict — after the
base name, only digits and punctuation — so `app-errors.log` is never mistaken for
an archive of `app.log`.

If yours are named some other way (`app.Monday.log`) or live somewhere else, type the
**Archive location** at the top of the window: a folder, or a path with `*`/`?`
such as `archive\app.*.log`. Relative paths start at the log's own folder. It is
saved per tab, in the workspace, so teammates get it too.

**Opening one.** Double-click a file and it opens as a tab named
`app.2026-08-13.log (archive)`, with the same chips, filters, find, copy and Editor
button as any tab, classified by the same highlight rules. It is a snapshot, not a
tail: no Pause, and Reload re-reads it. Close it with **Close archive** or
Files ▸ Close current tab.

**Searching them.** Type in the search box and press Enter. Every listed archive is
read, newest first — or only the selected ones if you select two or more — plain
text or regex, with hits arriving as each file finishes. Double-click a hit and the
archive opens *at that line*. The search stops at 5,000 hits and says so; narrow the
term rather than scroll that list.

### What it costs

Nothing, until you ask. Archives are not opened, listed or watched at startup or
while tailing — the folder is listed when the Archives window opens, and files are
read when you open or search one. Both happen on a background thread, so the live
tabs keep scrolling while a search runs.

Files are streamed, never loaded whole and never indexed, so memory stays flat
however large the archive is: a search holds only its hits, a tab holds at most
**Max lines per tab** (200k by default). An archive larger than that opens as a
window — its last lines, or the lines around the hit you followed — and the status
bar says which lines you are looking at. On a local SSD a search reads very roughly
0.5–1 GB of log per second; over a network share, the share is the limit.

### What archive tabs are not

They are history, so they stay out of everything that is about *now*: no alerts, no
sidebar error badge, nothing recorded in the issue database, not part of the merged
timeline, and not saved in the workspace — they are gone when you close LogLens.

Compressed archives (`.zip`, `.gz`, …) are not read. The window counts the ones it
skipped so an apparently empty list explains itself; if you need them, turn off
`enableArchiveFileCompression` or extract them first.

---

## Settings worth knowing

`Tools ▸ Settings`:

- **Check for new lines every** — 250 ms by default. Raise it for logs on a slow
  network share; lower it if you want it even snappier locally.
- **Load at most N KB when opening** — 2 MB by default, so opening a 4 GB log is
  instant. Set to 0 to load the whole file.
- **Keep at most N lines per tab** — 200,000 by default. Oldest lines drop off the
  top, which is what keeps memory flat on a log that runs for days. That is per
  file, and every view keeps tailing while you look at another, so many busy files
  add up — lower it if LogLens is using more memory than you like. Separately, no
  single line is kept past 100,000 characters: the rest is dropped and the line
  ends with a note saying how much, so a file with no line breaks, or a
  multi-megabyte line, cannot grow without limit.
- **Triage assistant** — who the ✨ button in the Issues window asks: Automatic
  (Copilot CLI if installed, else Claude CLI), one of the two, or None for LogLens's
  own rules only. **Assistant path** is for a CLI that is not on `PATH`.

---

## How it works

Notes for whoever maintains this next.

**Reading.** `Services\LogTailer.cs` opens each file with
`FileShare.ReadWrite | Delete`. The `Delete` share is the important one: without
it, a logger that rotates by renaming its own file fails while LogLens has it
open. It polls on a timer rather than using `FileSystemWatcher`, because watcher
events are unreliable on SMB shares and on buffered writes — precisely where
production logs live. A stateful `Decoder` is kept across reads so a multi-byte
character split across a chunk boundary doesn't turn into garbage, and a trailing
partial line is held back until its newline arrives so you never see a half-written
line flicker and change.

With many files open, most of them are quiet most of the time, so the tailer backs
off: a file with nothing new for ten seconds is checked at half the merge window
(every 500 ms by default) and returns to the normal rate as soon as it changes; a
wildcard's folder is listed once a second, not on every poll. If LogLens still
weighs on a slow share, raise **Poll interval** in Settings.

**Rendering.** `Controls\LogPane.xaml` uses a virtualizing `ListBox` in pixel
scroll mode with container recycling, so only the visible rows exist as visuals.
Per-line colour lives on the `LogLine` and is applied through the item container,
which is why 200k lines scroll smoothly.

One subtlety worth preserving: scrolling to the tail uses `ScrollIntoView` on the
last item *and then* `ScrollToEnd`. `ScrollToEnd` alone undershoots, because with
virtualization the scroll extent is an estimate derived from realised containers
and "the end" moves as rows materialise.

**Threading.** Tailers run on threadpool timers and marshal batches to the UI
thread. Appends are batched, and scroll-to-tail requests are coalesced to one per
frame so a firehose log doesn't starve the dispatcher.

### Two traps, documented so they aren't reintroduced

- **Do not set `InvariantGlobalization`.** WPF's `XmlLanguage.GetSpecificCulture()`
  needs real ICU culture data. Without it, every data binding throws during layout.
- **Do not enable `PublishTrimmed`.** WPF is not trim-safe; trimming breaks XAML
  reflection at runtime rather than at build time.

WinForms is referenced solely for the standard colour and font pickers. Its
implicit usings collide with WPF's (`Brush`, `FontFamily`, `Timer`, `UserControl`),
so they're removed in the .csproj and those two types are referenced by full name.

---

## What it doesn't do

Being straight about the gaps:

- **It does not fix anything, and it does not triage on its own.** The ✨ button asks
  when you press it; "Fix now" gives you a prompt to hand to a coding agent, because
  LogLens does not know where the code is. Nothing runs in the background.
- **Alerts are local only.** It notifies *you*, on *this* machine, while it's
  running. It will not email, page, or post to Slack — if you need that, you need a
  server-side tool, not a desktop one.
- **Not a big-file search engine.** A live tab tails the last 2 MB and caps at 200k
  lines by design. [Archives](#archives) can be searched, but by reading them start
  to finish each time — there is no index — and an archive tab shows one window of a
  file, not all of it. That is fine for "when did this start happening last week";
  if you routinely grep 10 GB archives, use [klogg](https://github.com/variar/klogg)
  — it indexes multi-gigabyte files with SIMD and will beat this comfortably.
- **No compressed archives.** `.zip` and `.gz` archives are counted but not read.
- **No column parsing.** LogExpert's columnizers split a line into sortable fields;
  LogLens treats a line as text plus a timestamp.
- **No Windows EventLog.** [SnakeTail](https://github.com/snakefoot/snaketail-net)
  does that.
- **No structured/JSON log parsing.** Lines are treated as text. The JsonLayout
  preset colours by level, but there's no field extraction, no querying by
  property, and no collapsing of a JSON line into columns. If you want that,
  ship NLog to Seq instead — see below.
- **A final line with no trailing newline is held back** until the newline arrives.
  This is deliberate — it prevents half-written lines flickering — but if you have
  a writer that never terminates its last line, you won't see it until it does.

### Honest positioning

Merged timelines are not novel. [lnav](https://lnav.org/features) has done it for
years with 70+ auto-detected formats and SQL over your logs, and Microsoft's CMTrace
has a "Merge selected files" option. What is genuinely missing from the portable
Windows GUI tools is **saved, named views with per-environment error badges** — the
glance-at-the-sidebar-and-see-prod-is-angry workflow. That's what this is for.

---

## When to outgrow this

LogLens is a live-tail tool. It is the right thing for "what is happening right
now on that box" and the wrong thing for "how often did this fail last quarter".

For a .NET/NLog shop that can't get budget or platform-ops help, the highest-value
next step is **[Seq](https://datalust.co/pricing)**: a structured-log server you
run yourself as a Windows service or container. NLog has a first-party target
([`NLog.Targets.Seq`](https://github.com/datalust/nlog-targets-seq)), so it's a
config change rather than a code change, and it's free for single-user use.
It gives you search across all history, querying by structured property, and
dashboards — the things a tail viewer fundamentally can't.

The two tools coexist well: Seq for history and search, LogLens for watching a
file live while you reproduce something.

---

## Regenerating the icon and splash

```powershell
.\tools\New-AppIcon.ps1
.\tools\New-SplashImage.ps1
```

The splash (`LogLens\Assets\splash.png`) shows almost immediately on launch and fades
when the main window paints — it covers the single-file extraction and JIT pause that
otherwise looks like the app ignoring the double-click.

Redraws `LogLens\app.ico` at 16/20/24/32/48/64/128/256 px and writes a preview
sheet to `docs\app-icon-preview.png` that includes 6x nearest-neighbour blow-ups
of the small sizes — the only honest way to tell whether 16 px still reads.

Sizes at and below 32 px use deliberately chunkier geometry: strokes scaled down
from the 256 px artwork land under a pixel and dissolve into grey mush.
