using System.Diagnostics;
using LogLens.Models;
using LogLens.Services;
using LogLens.ViewModels;

namespace LogLens.Integration;

internal static partial class Program
{
    /// <summary>A day's archive in NLog's layout, with whatever the scenario plants in it.</summary>
    private static List<string> ArchiveDay(DateTime day, int lines, Dictionary<int, string[]>? planted = null)
    {
        var list = new List<string>(lines);
        while (list.Count < lines)
        {
            int number = list.Count + 1;                      // 1-based, like the search results
            if (planted is not null && planted.TryGetValue(number, out var block)) { list.AddRange(block); continue; }
            list.Add(Log.Line(day.AddSeconds(number), "INFO", "Acme.Web", $"request {number} served"));
        }
        return list;
    }

    private static ArchiveBrowserVm OpenBrowser(Shell shell, ViewVm view, LogTab tab, int expectFiles)
    {
        var browser = new ArchiveBrowserVm(view, tab, shell.Ui);
        browser.Refresh();
        shell.Wait(() => !browser.IsListing && browser.Files.Count == expectFiles);
        return browser;
    }

    private static bool RunSearch(Shell shell, ArchiveBrowserVm browser, string term, bool regex = false, bool matchCase = false,
                                  IReadOnlyList<ArchiveFile>? only = null, int timeoutMs = 60_000)
    {
        browser.Term = term;
        browser.IsRegex = regex;
        browser.MatchCase = matchCase;
        browser.Search(only);
        return shell.Wait(() => !browser.IsSearching, timeoutMs);
    }

    // =====================================================================================

    private static void Archives()
    {
        using var tmp = new TempDir();

        // ./logs/app.log is live; ./logs/archive/ holds what NLog rolled away.
        var live = tmp.PathOf("logs/app.log");
        Log.Append(live, Enumerable.Range(0, 150).Select(i => Log.At(i, "INFO", $"live request {i}")));

        var d11 = new DateTime(2026, 8, 11, 8, 0, 0);
        var d12 = new DateTime(2026, 8, 12, 8, 0, 0);
        var d13 = new DateTime(2026, 8, 13, 8, 0, 0);

        var errorBlock = new[]
        {
            Log.Line(d12.AddSeconds(137), "ERROR", "Acme.Payments", "Charge failed OrderId=4242"),
            "System.TimeoutException: The operation has timed out.",
            "   at Acme.Payments.Gateway.Charge(Order order) in C:\\src\\Gateway.cs:line 88",
            "   at Acme.Payments.Checkout.Run() in C:\\src\\Checkout.cs:line 41",
        };
        var created = Log.Line(d11.AddSeconds(20), "INFO", "Acme.Web", "Basket created, OrderId=4242");

        void Archive(string relative, IEnumerable<string> lines, DateTime written, string newline = "\n")
        {
            var p = tmp.PathOf(relative);
            Log.Append(p, lines, newline);
            File.SetLastWriteTime(p, written);
        }

        var now = DateTime.Now;
        Archive("logs/archive/app.2026-08-11.log", ArchiveDay(d11, 300, new() { [20] = [created] }), now.AddDays(-3), "\r\n");
        Archive("logs/archive/app.2026-08-12.log", ArchiveDay(d12, 300, new() { [137] = errorBlock }), now.AddDays(-2));
        Archive("logs/archive/app.2026-08-13.log", ArchiveDay(d13, 300), now.AddDays(-1));
        Archive("logs/app.1.log", ArchiveDay(d13.AddHours(12), 60), now.AddHours(-1));

        // Things that must NOT be taken for this log's archives.
        Archive("logs/archive/app-errors.2026-08-13.log", ["2026-08-13 08:00:00.0000|ERROR|Other.App|someone else's OrderId=4242"], now.AddDays(-1));
        Archive("logs/archive/app.2026-08-10.log.gz", ["not really gzip"], now.AddDays(-4));
        Archive("logs/other.log", ["2026-08-13 08:00:00.0000|INFO|Other.App|OrderId=4242 in a different log"], now);

        using var shell = new Shell(tmp.Root, ws => ws.Views[2].Sources.Add(new LogSource { Path = live }));
        var view = shell.View("Prod");
        var tab = view.FileTabs.First();
        shell.Vm.SelectedView = view;
        Check(shell.Wait(() => tab.TotalLines == 150), "the live log is tailing");
        Check(tab.SupportsArchives && !tab.IsArchive, "a live file tab offers its archives");

        // ---- browse ------------------------------------------------------------------
        using var browser = OpenBrowser(shell, view, tab, 4);
        Eq(string.Join(",", browser.Files.Select(f => f.Name)),
            "app.1.log,app.2026-08-13.log,app.2026-08-12.log,app.2026-08-11.log",
            "archives beside the log and in ./archive are found, newest first");
        Check(browser.Files.All(f => !f.Name.Contains("app-errors") && f.Name != "other.log"),
            "another application's files are not mistaken for this log's archives");
        Check(browser.ListStatus.StartsWith("4 file(s)"), "the list says how many files and how big", browser.ListStatus);
        Check(browser.ListStatus.Contains("1 compressed file(s) not listed"), "compressed archives are counted and explained, not silently skipped", browser.ListStatus);
        Check(browser.Title.Contains("app.log"), "the window is titled with the log it belongs to", browser.Title);

        // ---- search ------------------------------------------------------------------
        Check(RunSearch(shell, browser, "orderid=4242"), "a search across every archive finishes");
        Eq(browser.Hits.Count, 2, "it finds the term in each archive that has it, ignoring case");
        if (browser.Hits.Count == 2)
        {
            Check(browser.Hits[0].FileName == "app.2026-08-12.log" && browser.Hits[0].LineNumber == 137 && browser.Hits[0].Text == errorBlock[0],
                "a hit carries its file, line number and text", $"{browser.Hits[0].FileName}:{browser.Hits[0].LineNumber}");
            Check(browser.Hits[1].FileName == "app.2026-08-11.log" && browser.Hits[1].LineNumber == 20 && browser.Hits[1].Text == created,
                "line numbers are right in a CRLF file too", $"{browser.Hits[1].FileName}:{browser.Hits[1].LineNumber}");
        }
        Check(browser.SearchStatus.StartsWith("2 hit(s) in 4 file(s)"), "the status sums up the search", browser.SearchStatus);

        RunSearch(shell, browser, "orderid=4242", matchCase: true);
        Check(browser.Hits.Count == 0 && browser.SearchStatus.StartsWith("No matches in 4 file(s)"), "match case is honoured", browser.SearchStatus);

        RunSearch(shell, browser, @"OrderId=\d{4}\b", regex: true);
        Eq(browser.Hits.Count, 2, "a regular expression searches");

        RunSearch(shell, browser, "([", regex: true);
        Check(browser.Hits.Count == 0 && !browser.IsSearching && browser.SearchStatus.Length > 0,
            "a broken regular expression is reported instead of searching", browser.SearchStatus);

        RunSearch(shell, browser, "OrderId=4242", only: [browser.Files[3]]);
        Check(browser.Hits.Count == 1 && browser.Hits[0].FileName == "app.2026-08-11.log", "a search can be limited to the selected files");

        RunSearch(shell, browser, "");
        Check(browser.Hits.Count == 0 && !browser.IsSearching, "an empty search does nothing", browser.SearchStatus);

        // ---- open a hit --------------------------------------------------------------
        RunSearch(shell, browser, "OrderId=4242");
        var hit = browser.Hits[0];
        browser.Open(hit);
        var opened = view.SelectedTab as ArchiveTab;
        Check(opened is not null, "opening a hit opens the archive as a tab and selects it");
        if (opened is null) return;

        int revealed = -1;
        opened.RevealIndexRequested = i => revealed = i;
        Check(shell.Wait(() => !opened.IsLoading && opened.TotalLines == 300 && revealed >= 0), "the archive loads", $"{opened.TotalLines} lines");
        Check(revealed >= 0 && opened.Display[revealed].Number == 137 && opened.Display[revealed].Text == hit.Text,
            "…and lands on the hit: same line number, same text");
        Check(!opened.FollowTail, "…staying there rather than jumping to the end");
        Eq(opened.Header, "app.2026-08-12.log (archive)", "an archive tab says it is one");
        Check(opened.IsArchive && !opened.SupportsArchives && opened.SupportsOpenInEditor, "an archive tab can be closed and opened in an editor, but has no archives of its own");
        Eq(opened.ResolvedFilePath, hit.File.Path, "…and knows its file, for the editor and Explorer");

        Check(opened.ErrorCount == 1 && opened.InfoCount == 296, "an archive is classified by the same rules", $"E{opened.ErrorCount} I{opened.InfoCount}");
        Eq(LineWith(opened, "Charge failed").Foreground, "#FF8A8A", "…and coloured the same way");
        Check(LineWith(opened, "Gateway.Charge").IsContinuation, "…stack traces included");

        opened.Filter.Include = "Charge";
        Eq(opened.ShownLines, 2, "an archive tab can be filtered");
        opened.ClearAllFilters();
        opened.ShowInfo = false;
        Eq(opened.ShownLines, 4, "…and its severity chips work");
        opened.ClearAllFilters();

        var finder = new LineFinder();
        finder.Search(opened.Display, "request 25", false, false);
        Eq(finder.Hits.Count, 11, "find works inside an archive tab");

        // ---- the same file twice, and a second file ----------------------------------
        browser.Open(browser.Hits[1]);
        var second = view.SelectedTab as ArchiveTab;
        Check(second is not null && !ReferenceEquals(second, opened), "a hit in another archive opens another tab");
        shell.Wait(() => second is { IsLoading: false });

        browser.Open(hit);
        Check(ReferenceEquals(view.SelectedTab, opened) && view.Tabs.OfType<ArchiveTab>().Count() == 2,
            "opening a file that is already open goes back to its tab");

        browser.Open(browser.Files[0]);
        var whole = view.SelectedTab as ArchiveTab;
        Check(whole is not null && shell.Wait(() => whole!.TotalLines == 60), "an archive can be opened from the list without searching");
        Check(whole is { FollowTail: true }, "…which shows its end, like any log");

        view.RemoveTab(whole!);
        view.RemoveTab(second!);
        Check(view.Tabs.OfType<ArchiveTab>().Count() == 1 && view.SelectedTab is not null, "archive tabs can be closed");

        // ---- an archive bigger than the line cap -------------------------------------
        shell.Vm.Settings.MaxLines = 1000;
        var d09 = new DateTime(2026, 8, 9, 8, 0, 0);
        var needle = Log.Line(d09.AddSeconds(2500), "WARN", "Acme.Web", "needle in the middle");
        Archive("logs/archive/app.2026-08-09.log", ArchiveDay(d09, 5000, new() { [2500] = [needle] }), now.AddDays(-5));
        browser.Refresh();
        Check(shell.Wait(() => !browser.IsListing && browser.Files.Count == 5), "Refresh picks up a new archive");

        var bigFile = browser.Files.First(f => f.Name == "app.2026-08-09.log");
        browser.Open(bigFile);
        var big = (ArchiveTab)view.SelectedTab!;
        Check(shell.Wait(() => !big.IsLoading && big.TotalLines > 0), "a large archive opens");
        Eq(big.TotalLines, 1000, "only Max lines of it are held in memory");
        Check(big.Buffer[0].Number == 4001 && big.Buffer[^1].Number == 5000, "…the last ones, with their real line numbers",
            $"{big.Buffer[0].Number}–{big.Buffer[^1].Number}");
        Check(big.CountsSummary.Contains($"lines {4001:N0}\u2013{5000:N0} of {5000:N0}"), "…and the status says which part is on screen", big.CountsSummary);

        RunSearch(shell, browser, "needle in the middle");
        Check(browser.Hits.Count == 1 && browser.Hits[0].LineNumber == 2500, "search reaches lines the tab did not load", $"{browser.Hits.Count} hit(s)");
        int bigRevealed = -1;
        big.RevealIndexRequested = i => bigRevealed = i;
        browser.Open(browser.Hits[0]);
        Check(shell.Wait(() => !big.IsLoading && bigRevealed >= 0), "opening that hit re-reads the tab around it");
        Check(bigRevealed >= 0 && big.Display[bigRevealed].Text == needle && big.TotalLines <= 1000,
            "…landing on the line, still within the cap", $"{big.TotalLines} lines");
        Check(big.Buffer[0].Number < 2500 && big.Buffer[^1].Number > 2500, "…with context on both sides",
            $"{big.Buffer[0].Number}–{big.Buffer[^1].Number}");
        shell.Vm.Settings.MaxLines = 200_000;

        // ---- an explicit archive location --------------------------------------------
        Archive("backup/2026/prod-web-july.txt", ["2026-07-30 10:00:00.0000|ERROR|Acme.Web|July OrderId=4242"], now.AddDays(-15));
        int sourceChanges = 0;
        browser.SourceChanged += () => sourceChanges++;

        browser.ArchivePath = Path.Combine(tmp.Root, "backup", "2026", "*.txt");
        Check(shell.Wait(() => !browser.IsListing && browser.Files.Count == 1 && browser.Files[0].Name == "prod-web-july.txt"),
            "an archive location lists files automatic discovery would never guess", browser.ListStatus);
        Check(tab.Source.ArchivePath.EndsWith("*.txt") && sourceChanges == 1, "…and is stored on the tab, so the workspace saves it");
        RunSearch(shell, browser, "OrderId=4242");
        Eq(browser.Hits.Count, 1, "…and those files are what gets searched");

        browser.ArchivePath = "archive";
        Check(shell.Wait(() => !browser.IsListing && browser.Files.Count >= 4 && browser.Files.Any(f => f.Name == "app.2026-08-12.log")),
            "a relative archive location is taken from the log's own folder", browser.ListStatus);

        browser.ArchivePath = "nothing-here-*.log";
        Check(shell.Wait(() => !browser.IsListing && browser.Files.Count == 0 && browser.ListStatus.StartsWith("Nothing matches")),
            "a location that matches nothing says so", browser.ListStatus);

        browser.ArchivePath = "";
        Check(shell.Wait(() => !browser.IsListing && browser.Files.Count == 5), "clearing the location goes back to automatic discovery");

        // ---- after a rotation, the rotated file is an archive -------------------------
        File.Move(live, tmp.PathOf("logs/app.2.log"));
        Log.Append(live, Log.At(500, "INFO", "first line after the roll"));
        Check(shell.Wait(() => tab.TotalLines == 1), "the live tab follows the roll");
        browser.Refresh();
        Check(shell.Wait(() => !browser.IsListing && browser.Files.Any(f => f.Name == "app.2.log")),
            "…and the file that was rolled away shows up in the archives");
        RunSearch(shell, browser, "live request 149");
        Check(browser.Hits.Count == 1 && browser.Hits[0].FileName == "app.2.log" && browser.Hits[0].LineNumber == 150,
            "…where yesterday's lines can still be found");

        // ---- a file that vanishes ----------------------------------------------------
        File.Delete(hit.File.Path);
        opened.ReloadFromDisk();
        Check(shell.Wait(() => !opened.IsLoading) && opened.HasError && opened.TotalLines == 0,
            "an archive deleted from under an open tab is reported on the tab", opened.Status ?? "(no status)");
        RunSearch(shell, browser, "request 7 served");
        Check(!browser.IsSearching && browser.Hits.Count > 0, "…and a search carries on past the missing file", browser.SearchStatus);
    }

    // =====================================================================================

    private static void ArchiveIsolation()
    {
        using var tmp = new TempDir();
        var live = tmp.PathOf("logs/app.log");
        var other = tmp.PathOf("logs/jobs.log");
        Log.Append(live, Enumerable.Range(0, 130).Select(i => Log.At(i, "INFO", $"live request {i}")));
        Log.Append(other, Enumerable.Range(0, 5).Select(i => Log.At(i, "INFO", $"job {i}")));

        var old = new DateTime(2026, 7, 1, 8, 0, 0);
        var archivePath = tmp.PathOf("logs/archive/app.2026-07-01.log");
        var lastMonth = ArchiveDay(old, 200, new()
        {
            [50] = Log.ErrorWithTrace(0, "Charge failed for order 1 last month"),
            [90] = [Log.Line(old.AddSeconds(90), "FATAL", "Acme.Web", "Out of memory last month")],
            [120] = Log.ErrorWithTrace(0, "Charge failed for order 2 last month"),
        });
        Log.Append(archivePath, lastMonth);

        using (var shell = new Shell(tmp.Root, ws =>
        {
            ws.Views[2].Sources.Add(new LogSource { Path = live });
            ws.Views[2].Sources.Add(new LogSource { Path = other });
            ws.Views[2].ShowMergedTimeline = true;
        }))
        {
            var prod = shell.View("Prod");
            var tab = prod.FileTabs.First();
            var merged = prod.Merged!;
            shell.Foreground = false;                 // every alert would be delivered
            shell.Vm.SelectedView = shell.View("Dev"); // …and Prod is not on screen

            Check(shell.Wait(() => tab.TotalLines == 130 && merged.TotalLines == 135), "the live view is tailing and merged");
            shell.Issues.Flush();
            int issuesBefore = shell.Issues.Store.Query(includeIgnored: true).Count;

            var archive = prod.OpenArchive(archivePath);
            Check(shell.Wait(() => !archive.IsLoading && archive.TotalLines == lastMonth.Count), "last month's archive opens");
            Check(archive.ErrorCount == 2 && archive.FatalCount == 1, "its errors are visible in its own tab", $"E{archive.ErrorCount} F{archive.FatalCount}");

            shell.Settle(700);   // longer than the merge window and a few polls
            shell.Issues.Flush();

            Eq(prod.ErrorTotal, 0, "old errors do not light the view's badge");
            Check(prod.AlertTotal == 0 && !prod.HasAlert && archive.AlertCount == 0, "…or count as unread");
            Check(shell.Alerts.All(x => x.Outcome != AlertOutcome.Alerted), "…or raise an alert");
            Eq(shell.Issues.Store.Query(includeIgnored: true).Count, issuesBefore, "…or get recorded as new issue occurrences");
            Eq(merged.TotalLines, 135, "an archive is not merged into the live timeline");
            Check(prod.FileTabs.Count() == 2 && prod.Def.Sources.Count == 2, "an archive is not one of the view's sources");
            Check(merged.PathSpec == "app.log  +  jobs.log", "…and is not listed among the merged files", merged.PathSpec);

            archive.Paused = true;
            Check(!archive.Paused, "an archive has nothing to pause");

            // The live side carries on regardless.
            Log.Append(live, Log.At(200, "ERROR", "a real, current error"));
            Check(shell.Wait(() => tab.TotalLines == 131 && merged.TotalLines == 136), "the live tab keeps tailing while an archive is open");
        Check(prod.ErrorTotal == 1 && shell.Alerts.Count(x => x.Outcome == AlertOutcome.Alerted) == 1,
                "…and a current error still alerts", $"ErrorTotal {prod.ErrorTotal}, alerts {shell.Alerts.Count}");

            // Rule edits reach archive tabs too.
            shell.Vm.GlobalRules.Insert(0, new HighlightRule { Name = "Last month", Pattern = "last month", IsRegex = false, Foreground = "#00FFFF" });
            shell.Vm.ReapplyRulesEverywhere();
            Eq(LineWith(archive, "Out of memory").Rule?.Name, "Last month", "a rule edit recolours an open archive tab");
            Eq(prod.ErrorTotal, 1, "…still without touching the badge");

            shell.Vm.Save();
            Check(!File.ReadAllText(shell.WorkspacePath).Contains("2026-07-01"), "an open archive tab is not written into the workspace");
        }

        using var again = new Shell(tmp.Root);
        var restored = again.View("Prod");
        Check(restored.Tabs.Count == 3 && !restored.Tabs.OfType<ArchiveTab>().Any(), "after a restart the view has its live tabs and no archive tab",
            string.Join(",", restored.Tabs.Select(t => t.Header)));
    }

    // =====================================================================================

    private static void Volume()
    {
        using var tmp = new TempDir();
        var live = tmp.PathOf("logs/app.log");
        Log.Append(live, Log.At(0, "INFO", "start"));

        using var shell = new Shell(tmp.Root, ws => ws.Views[0].Sources.Add(new LogSource { Path = live }));
        var view = shell.View("Dev");
        var tab = view.FileTabs.First();
        Check(shell.Wait(() => tab.TotalLines == 1), "the live log is tailing");

        // ---- a burst on the live log -------------------------------------------------
        const int Burst = 150_000;
        var lines = new List<string>(Burst);
        for (int i = 0; i < Burst; i++)
            lines.Add(Log.At(1 + i / 1000, i % 500 == 0 ? "ERROR" : "INFO", $"burst line {i} for customer {i % 977} done"));

        var clock = Stopwatch.StartNew();
        Log.Append(live, lines);
        bool all = shell.Wait(() => tab.TotalLines == Burst + 1, 60_000);
        double seconds = clock.Elapsed.TotalSeconds;
        Check(all, $"{Burst:N0} lines written at once are all ingested", $"{tab.TotalLines:N0} after {seconds:0.0} s");
        Check(seconds < 30, "…quickly", $"{seconds:0.0} s");
        Console.WriteLine($"        ({Burst / Math.Max(seconds, 0.001):N0} lines/s including the write)");
        Eq(tab.ErrorCount, Burst / 500, "…and every one is classified");

        clock.Restart();
        tab.Filter.Include = "customer 42 done";
        double filterMs = clock.Elapsed.TotalMilliseconds;
        Eq(tab.ShownLines, lines.Count(l => l.Contains("customer 42 done")), "a filter over the full buffer shows exactly the matching lines");
        Check(filterMs < 5000, "…in interactive time", $"{filterMs:0} ms");
        tab.ClearAllFilters();

        // ---- a large archive, searched while the log is live -------------------------
        var archive = tmp.PathOf("logs/archive/app.2026-08-01.log");
        var day = new DateTime(2026, 8, 1);
        const int ArchiveLines = 600_000;
        const int Needles = 25;
        using (var w = new StreamWriter(archive, false, new System.Text.UTF8Encoding(false), 1 << 16))
        {
            for (int i = 1; i <= ArchiveLines; i++)
            {
                w.Write(i % (ArchiveLines / Needles) == 0
                    ? Log.Line(day.AddSeconds(i / 10), "ERROR", "Acme.Payments", $"needle-7731 at {i}")
                    : Log.Line(day.AddSeconds(i / 10), "INFO", "Acme.Web", $"archived request {i} " + "padding to make the line a realistic length"));
                w.Write('\n');
            }
        }
        long size = new FileInfo(archive).Length;

        using var browser = OpenBrowser(shell, view, tab, 1);
        Check(browser.Files.Count == 1, "the large archive is listed", browser.ListStatus);

        int before = tab.TotalLines;
        browser.Term = "needle-7731";
        clock.Restart();
        browser.Search();
        bool searchingWhenWritten = browser.IsSearching;
        Log.Append(live, Log.At(999, "INFO", "written while the archive search runs"));
        bool arrived = shell.Wait(() => tab.TotalLines == before + 1, 10_000);
        long liveLatency = clock.ElapsedMilliseconds;
        bool finished = shell.Wait(() => !browser.IsSearching, 120_000);
        double searchSeconds = clock.Elapsed.TotalSeconds;

        Check(searchingWhenWritten && arrived && liveLatency < 2000,
            "a line written during an archive search still arrives promptly: the tail is not slowed", $"{liveLatency} ms");
        Check(finished, "the search over a large archive finishes", browser.SearchStatus);
        Eq(browser.Hits.Count, Needles, "…with every match found");
        Check(browser.Hits.Count > 0 && browser.Hits[0].LineNumber == ArchiveLines / Needles, "…at the right line number");
        Console.WriteLine($"        ({ArchiveLocator.FormatSize(size)}, {ArchiveLines:N0} lines searched in {searchSeconds:0.00} s)");
        Check(searchSeconds < 30, "…in seconds, not minutes", $"{searchSeconds:0.0} s");

        // ---- a search that matches almost everything ---------------------------------
        Check(RunSearch(shell, browser, "archived request"), "a search matching most lines finishes");
        Eq(browser.Hits.Count, ArchiveBrowserVm.MaxHits, "hits are capped so a broad search cannot fill memory");
        Check(browser.SearchStatus.Contains("stopped at the first"), "…and the status says the search was cut short", browser.SearchStatus);

        // ---- cancel ------------------------------------------------------------------
        browser.Term = "needle-7731";
        browser.Search();
        browser.CancelSearch();
        Check(!browser.IsSearching && browser.SearchStatus.StartsWith("Cancelled"), "a running search can be cancelled", browser.SearchStatus);
        shell.Settle(300);
        Check(!browser.IsSearching && browser.SearchStatus.StartsWith("Cancelled"), "…and stays cancelled");

        // ---- opening the large archive stays within the cap --------------------------
        browser.Open(browser.Files[0]);
        var opened = (ArchiveTab)view.SelectedTab!;
        clock.Restart();
        Check(shell.Wait(() => !opened.IsLoading && opened.TotalLines > 0, 60_000), "the large archive opens as a tab");
        Check(opened.TotalLines == shell.Vm.Settings.MaxLines && opened.Buffer[^1].Number == ArchiveLines,
            "…holding only Max lines of it", $"{opened.TotalLines:N0} lines in {clock.Elapsed.TotalSeconds:0.0} s");
    }
}
