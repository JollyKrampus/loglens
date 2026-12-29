# Changelog

What changed in each release, written for the people running it. The GitHub
release pages carry the auto-generated PR list; this file says what those PRs
meant. Versions follow the tags (`v1.5.3` → `1.5.3`).

## Unreleased

## 1.5.7 — 2026-12-29

### Fixed
- **A single line could take all the memory on the machine.** A file that never
  writes a line break (a binary file, a single-line JSON dump that keeps growing)
  was held in memory whole, for as long as it grew, waiting for its newline; and a
  line of many megabytes was kept and drawn whole. LogLens now keeps the first
  100,000 characters of any one line and ends it with a note saying how many more
  there were. Lines in archives are cut the same way, so a search term that only
  occurs past that point in a line is not found.
- **Switching the merged timeline on for a big view could take the machine down.**
  It gathered and copied every line of every file in the view before trimming to
  the line limit: twenty full tabs meant four million lines copied to keep
  200,000. It now takes only the newest lines it will keep.
- **Less work while nothing is happening.** A file with nothing new for ten seconds
  is checked at half the merge window (every 500 ms by default) instead of on every
  poll, and is back at full speed the moment it changes. A wildcard's folder is
  listed once a second instead of on every poll, so a roll to a new file can be
  noticed up to a second later. Files are no longer all opened on the same tick at
  startup, the read buffers are reused, and a very large read arrives in pieces of
  50,000 lines so a tab trims as it goes.

## 1.5.6 — 2026-12-24

### Added
- **Triage for every issue.** The Issues window shows a verdict on each row —
  Fix now, File an issue, Watch or Ignore — from fixed rules over severity, how
  often, how recently and which view, with the reasons listed. A ✨ button on each
  row asks **GitHub Copilot's CLI** or **Claude's CLI** instead (whichever is
  installed, or the one chosen in Settings), saves its answer with the issue, and
  one button then does what the verdict calls for: ignore it, copy a Jira ticket, or
  copy a fix prompt for a coding agent. Windows and macOS.
- **LogLens is an MCP server.** `LogLens.exe --mcp` lets Copilot, Claude or any other
  MCP client list the issues most serious first, read their stack traces, and record
  notes, ticket keys and ignores. **Copy MCP setup** in the Issues window gives you
  the configuration to paste.

### Changed
- **"No network calls" now has a footnote.** LogLens itself still makes none beyond
  the update check. Pressing ✨ Triage starts an assistant CLI that does, and sends
  it that one issue's sample line and stack trace. It never happens unprompted, and
  Settings ▸ Triage assistant ▸ None turns it off.

## 1.5.5 — 2026-12-24

### Added
- **Archives: browse and search a log's rolled-over files.** The new **Archives**
  button on every file tab (also Files ▸ Browse and search archives…,
  `Ctrl+Shift+F` on Windows) lists that log's archived files — numbered files beside
  it, and matching files up to two sub-folders down, such as `archive\app.2026-08-13.log`
  — and searches across all of them, plain text or regex. Double-click a file to open
  it as a read-only tab, or a search hit to open the archive at that line. Archive
  tabs get the usual chips, filters, find and highlight rules, but never raise
  alerts, count in the sidebar badge, feed the issue database or join the merged
  timeline, and are not saved in the workspace. Nothing is read until you ask and
  everything is streamed on a background thread, so tailing is unaffected and memory
  stays flat; an archive bigger than **Max lines per tab** opens as a window of
  lines, and says which. If your archives are named unusually or kept elsewhere, set
  an **Archive location** (folder or wildcard) per tab — it is saved in the
  workspace as a new optional field, which older versions ignore. Compressed
  archives (`.zip`, `.gz`) are counted but not read. Both Windows and macOS.
- **Find, editor/Finder and alerts on macOS.** The Mac app gains find-in-tab
  (`Cmd+F`; `Cmd+G` / `Shift+Cmd+G` or Enter / Shift+Enter to step), **Editor** and
  **Show in Finder** on the Files menu, the pane toolbar and the log's right-click
  menu (on the merged view they act on the selected line's file), and alerts: the
  same thresholds, per-view mute, focus check, custom pattern and throttling as
  Windows, delivered as a Notification Center banner and a macOS system sound
  (*Glass* / *Basso* by default), with an **Alerts** menu and settings dialog. The
  Mac sound choice is stored separately, so a workspace shared with Windows
  teammates keeps theirs. Self-update stays Windows-only — see
  `docs/adr/0002-macos-parity-scope.md`. ([#11](https://github.com/JollyKrampus/loglens/issues/11))

### Fixed
- **A minimum alert severity of Warn, and "Also alert on this pattern", now work on
  their own.** Both were only consulted for a batch of lines that also contained an
  error or fatal, so a warning — or a pattern match on an INFO line — alerted only
  when an error happened to arrive in the same poll. Every batch now goes to the
  alert policy. The unread dot on tabs and views is unchanged: errors and fatals
  only. A pattern match on a line no rule classifies is titled "matched your
  pattern" rather than "none".
- **"Send a test alert" is titled "Test — error"**, not "Test — none", and plays the
  error sound.
- **Opening a workspace no longer marks it unsaved.** Restoring a tab's saved filter
  or chips put a star in the title bar at startup and caused one pointless rewrite
  of the workspace file.

### Changed
- **Issue grouping masks short ids and numbered names.** Short hex ids
  (`correlationId=5747bc31`) and digits inside lowercase names (`node7`,
  `web03`, `worker_12`) no longer split one fault into an issue per host or
  request. Issues already stored for messages containing such tokens stop
  growing; new sightings start a fresh, correctly grouped issue beside them —
  their history, counts and Jira keys are kept, not merged.

## 1.5.4 — 2026-10-08

### Added
- **Issues by application.** The Issues window has an **Application** dropdown —
  every log file in the selected view, by its tab name, with how many distinct
  issues it holds, busiest first — and a sortable Application column. Picking one
  scopes the list and the Fatal / Error / Warn counts. Column sorts now survive a
  refresh. Both the Windows and macOS apps. ([#16](https://github.com/JollyKrampus/loglens/issues/16))
- **Scoop and winget manifests.** `bucket/loglens.json` makes this repository a
  Scoop bucket; `packaging/winget/` holds manifests ready to submit to
  `microsoft/winget-pkgs`.

### Changed
- A `loglens.not-portable` file beside the exe sends the workspace and issue
  database to the per-user folder instead of beside the exe. The Scoop manifest
  creates it, because Scoop installs each version into a new folder and a
  workspace kept beside the old exe was lost on every `scoop update`.

### Fixed
- **Self-update refuses a download it cannot verify.** A release without a
  `SHA256SUMS.txt`, a sums file with no `LogLens.exe` line, or a proxy answering
  the sums URL with an HTML page all used to skip verification silently and
  install the download anyway. Each is now refused with a readable message.

## 1.5.3 — 2026-08-18

### Fixed
- **Multi-line events no longer mint false Fatals.** In a file whose lines carry
  timestamps, a line without one is a continuation of the event above it, and loose
  severity keywords inside it no longer count — so captured
  `STDOUT: ****Fatal error received…` spill under an `|ERROR|` event stays part of
  that error.
- Timestamp detection uses a settled verdict, never a provisional guess. One
  warm-up line that merely mentioned a date could otherwise strip every colour,
  chip, alert and issue from a keyword-only file.
- Stack frames after free-form spill lines stay attached to their issue.
- A slow startup update check can no longer stack a second update dialog over a
  manual one.

### Changed
- Update-check results are impossible to miss: "you're on the latest version" and
  a failed manual check are message boxes, and an update found at startup opens
  the update dialog directly. Startup check failures stay quiet.
- **macOS ships `LogLens.app`** with its own icon, Dock identity and double-click
  launch. A bundle is not a portable install, so on macOS the workspace lives in
  `~/.config/LogLens/`.

## 1.5.2 — 2026-08-18

### Fixed
- Stored issues follow re-classification: a signature the old rules called Fatal
  no longer stays Fatal in the Issues window after the rules are fixed.
- Exception headers, stack frames and inner-exception markers sit above the keyword
  tier, so a stack line saying "fatal" reads as detail of its parent event.
- The inner-exception rule is anchored to the start of the line; a bare `--->`
  match had dropped real `ERROR … ---> IOException` event lines to no severity.
- The 1.5.1 rule fix now reaches workspaces saved by 1.5.1 (workspace version 3).

### Changed
- When a tab is clearly pipe-delimited but the rules still use loose keywords, the
  status bar suggests the anchored NLog preset once.
- The macOS build is one self-contained `LogLens` binary — native libraries
  embedded, not shipped beside it — with Gatekeeper steps in a bundled README.

## 1.5.1 — 2026-08-18

### Fixed
- **The level field outranks message keywords.** Default rules are two tiers: an
  anchored `|LEVEL|` field tier first, keyword matching as the fallback. An
  `|Error|` line whose message says "Fatal error received" is an Error. Untouched
  old default rule lists upgrade on load once; edited lists are never touched.
- The self-update saves the workspace and closes the issue database *before*
  starting the new version, so the outgoing instance no longer dies mid-save.
- A failed swap restores auto-save and issue recording instead of silently
  dropping every later change; a locked `.old` file no longer fails the update.
- The released exe reported 1.5.0 and offered itself as an update forever.

## 1.5.0 — 2026-08-18

### Added
- **macOS app** (Avalonia) over the same core as the Windows app: views, tabs,
  highlight colours, severity chips and filters, the merged timeline, rule
  editing, and the per-view Issues window with Jira copy. Self-contained
  `osx-arm64` and `osx-x64` downloads on each release, with checksums.
- **Pane state persists**: severity chips, Show/Hide filters and follow, per file
  tab and per merged view.
- **Auto-save**, on by default: a few seconds after anything changes, the
  workspace is on disk. Turn it off in Settings.

### Fixed
- The new version waits for the old one to exit before touching the workspace or
  issue database; a briefly locked database is retried instead of crashing.

## 1.4.0 — 2026-08-18

### Added
- **Issues are kept per view.** The same fault in Dev and Prod is two issues with
  independent counts, Jira keys and ignore flags. Databases from 1.3 migrate
  automatically, keeping every count, key, note and ignore flag.
- The merged view's context menu works: open the selected line's file in an
  editor or Explorer, or **go to this line's file tab** with the exact line
  selected.

### Changed
- Everything that doesn't touch WPF moved into a cross-platform core library — the
  groundwork for the macOS app.

### Fixed
- The 1.3 → 1.4 database migration no longer loses the count index.
- Go-to-source lands on the right occurrence of a repeated line, and says so when
  filters or trimming hide the target.

## 1.3.0 — 2026-08-18

### Added
- **Self-update**: a quiet startup check (off switch in Settings) and **Help ▸
  Check for updates**, which downloads, verifies against the release's SHA-256
  checksum, swaps the exe in place and restarts — no installer, no admin rights.
- Startup progress ("Opening logs… n/m") while the initial reads run.
- The workspace format is a tested contract: CI fails if a v1.1.0 workspace stops
  loading losslessly, and unknown fields from newer versions are ignored.

## 1.2.0 — 2026-08-18

### Added
- **Severity chips** — F / E / W / I / D toggles that filter by any combination at
  once, with stack traces staying attached to the line they belong to.
- **Open in editor** and **Show in File Explorer** from the toolbar, right-click
  and the Files menu; a wildcard tab opens the file it's tailing right now.
- A splash screen covering the single-file startup pause.

### Fixed
- `build.ps1 -Mode Framework` always failed (NETSDK1176).
- Chip colours, toolbar clipping, "Clear filters" leaving chips on, and a blank
  Notepad opening for a file deleted mid-click.

## 1.1.0 — 2026-08-16

The first tagged release.

- Real-time tailing with highlight rules, saved views and per-view error badges.
- **Merged timeline** across every file in a view.
- **Alerts** with a sound picker and a distinct sound for FATAL.
- **Issue database**: repeated faults grouped into distinct problems by a
  deterministic signature, with ready-to-paste Jira tickets.
- A SHA-256 checksum published with each release.
