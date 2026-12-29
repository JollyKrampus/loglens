using System.Diagnostics;
using LogLens.Models;
using LogLens.Services;
using LogLens.ViewModels;

namespace LogLens.Integration;

/// <summary>
/// End-to-end scenarios: the app's own view-models, tailing real files that are
/// written while it watches, from a first run through to a saved workspace reopened.
///
/// tests/RuleCheck pins each piece on its own - one classifier, one tailer, one
/// store. This program asks the other question: do the pieces still add up to the
/// features in the README when they are wired together the way a shell wires them?
/// Same output convention as RuleCheck - PASS / FAIL lines, exit 1 if anything
/// failed - so a red run names the behaviour that broke.
/// </summary>
internal static partial class Program
{
    private static int _passed, _failed;

    private static int Main()
    {
        // The check names use dashes and ellipses; a Windows console defaults to a
        // code page that turns them into question marks in the CI log.
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var clock = Stopwatch.StartNew();

        Scenario("A first session: add a file, watch it grow", FirstSession);
        Scenario("Filtering, severity chips and find", FilteringAndFind);
        Scenario("Pause, clear, reload and the line cap", PauseClearReloadAndCap);
        Scenario("Missing files, truncation, rotation and rolling names", RotationAndMissingFiles);
        Scenario("Lines too long to keep whole", OversizedLines);
        Scenario("A big view, and files that have gone quiet", BigViewAndQuietFiles);
        Scenario("The merged timeline", MergedTimeline);
        Scenario("Highlight rules and presets", RulesAndPresets);
        Scenario("Alerts", Alerts);
        Scenario("The issue database and Jira tickets", IssuesAndJira);
        Scenario("Triage: the rules", TriageRules);
        Scenario("Triage: asking Copilot or Claude", TriageWithAnAssistant);
        Scenario("Triage: the MCP server", TriageOverMcp);
        Scenario("Workspaces: save, reopen, manage views", WorkspaceRoundTrip);
        Scenario("Archives: browse, search, open", Archives);
        Scenario("Archives stay out of everything live", ArchiveIsolation);
        Scenario("Volume: a busy log and a large archive", Volume);

        Console.WriteLine();
        Console.WriteLine(_failed == 0
            ? $"All scenarios passed ({_passed} checks, {clock.Elapsed.TotalSeconds:0.0} s)."
            : $"{_failed} FAILED, {_passed} passed ({clock.Elapsed.TotalSeconds:0.0} s).");
        return _failed == 0 ? 0 : 1;
    }

    private static void Scenario(string name, Action body)
    {
        Console.WriteLine();
        Console.WriteLine($"== {name} ==");
        try { body(); }
        catch (Exception ex)
        {
            // A scenario that throws has not finished proving anything.
            Check(false, "the scenario ran to completion", ex.ToString());
        }
    }

    private static void Check(bool ok, string what, string detail = "")
    {
        if (ok) _passed++; else _failed++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}" + (ok || detail.Length == 0 ? "" : $"\n        {detail}"));
    }

    private static void Eq<T>(T actual, T expected, string what)
        => Check(EqualityComparer<T>.Default.Equals(actual, expected), what, $"expected <{expected}>, got <{actual}>");

    private static LogLine LineWith(LogPaneVm pane, string fragment)
        => pane.Buffer.First(l => l.Text.Contains(fragment, StringComparison.Ordinal));

    // =====================================================================================

    private static void FirstSession()
    {
        using var tmp = new TempDir();
        var app = tmp.PathOf("logs/app.log");

        var seed = new List<string>();
        for (int i = 0; i < 200; i++) seed.Add(Log.At(i, "INFO", $"Handled request {i}"));
        seed.Add(Log.At(200, "DEBUG", "cache warm"));
        seed.Add(Log.At(201, "WARN", "Slow response 2100 ms"));
        seed.Add(Log.At(202, "INFO", "Recovered from a transient error in the pool"));
        seed.AddRange(Log.ErrorWithTrace(203, "Charge failed for order 4242"));
        seed.Add(Log.At(204, "FATAL", "Out of memory, shutting down"));
        Log.Append(app, seed);

        using var shell = new Shell(tmp.Root);

        Eq(string.Join(",", shell.Vm.Views.Select(v => v.Name)), "Dev,Test,Prod",
            "a first run starts with the Dev, Test and Prod views");
        Eq(shell.Vm.SelectedView?.Name, "Dev", "the first view is selected");

        var dev = shell.View("Dev");
        var tab = shell.AddFile(dev, new LogSource { Path = app });
        int scrolls = 0;
        tab.RequestScrollToEnd = () => scrolls++;

        Check(shell.Wait(() => tab.IsPrimed && tab.TotalLines == seed.Count),
            "adding a file loads what it already holds", $"{tab.TotalLines} of {seed.Count} lines");
        Eq(tab.Header, "app.log", "the tab is named after the file");
        Eq(dev.SelectedTab, (LogPaneVm)tab, "the new tab is selected");
        Check(!tab.HasError, "a readable file reports no problem", tab.Status ?? "");

        Eq(tab.InfoCount, 201, "INFO lines are counted");
        Eq(tab.DebugCount, 1, "DEBUG lines are counted");
        Eq(tab.WarnCount, 1, "WARN lines are counted");
        Eq(tab.ErrorCount, 1, "ERROR lines are counted");
        Eq(tab.FatalCount, 1, "FATAL lines are counted");

        var error = LineWith(tab, "Charge failed");
        Eq(error.Rule?.Name, "Error (level field)", "the level field classifies an ERROR line");
        Eq(error.Foreground, "#FF8A8A", "an ERROR line gets the error colour");
        Eq(error.Timestamp, Log.T0.AddSeconds(203), "the line's timestamp is parsed");

        var transient = LineWith(tab, "transient error");
        Eq(transient.Severity, Severity.Info, "an INFO line whose message says 'error' stays INFO");

        var frame = LineWith(tab, "Gateway.Charge");
        Eq(frame.Severity, Severity.None, "a stack frame carries no severity of its own");
        Eq(frame.Rule?.Name, "Stack frame", "a stack frame is highlighted as one");
        Check(frame.IsContinuation, "a stack frame is a continuation of the event above it");
        Eq(frame.Timestamp, error.Timestamp, "a continuation inherits its event's timestamp");
        Eq(LineWith(tab, "TimeoutException").Rule?.Name, "Exception type", "an exception header is highlighted as one");

        Eq(LineWith(tab, "Out of memory").Severity, Severity.Fatal, "FATAL outranks the rules below it");
        Check(LineWith(tab, "Out of memory").Bold, "a FATAL line is bold");

        // ---- the file grows while we watch -------------------------------------------
        scrolls = 0;
        var clock = Stopwatch.StartNew();
        Log.Append(app,
            Log.At(300, "INFO", "live one"),
            Log.At(301, "ERROR", "live failure"),
            Log.At(302, "INFO", "h\u00e9llo \u2713 \u65e5\u672c"));
        bool arrived = shell.Wait(() => tab.TotalLines == seed.Count + 3);
        long latency = clock.ElapsedMilliseconds;
        Check(arrived, "lines written while tailing appear", $"{tab.TotalLines} lines after {latency} ms");
        Check(latency < 2000, "…within two seconds of being written", $"{latency} ms");
        Eq(tab.Buffer[^1].Text, Log.At(302, "INFO", "h\u00e9llo \u2713 \u65e5\u672c"), "UTF-8 text survives intact");
        Eq(tab.Buffer[^1].Number, (long)seed.Count + 3, "line numbers carry on from the last line");
        Check(scrolls > 0, "following the tail asks the pane to scroll to the end");

        Log.Append(app, [Log.At(303, "INFO", "from a windows writer")], "\r\n");
        Check(shell.Wait(() => tab.TotalLines == seed.Count + 4), "a CRLF-terminated line arrives");
        Eq(tab.Buffer[^1].Text, Log.At(303, "INFO", "from a windows writer"), "…without its carriage return");

        // ---- sidebar badges ----------------------------------------------------------
        Eq(dev.ErrorTotal, 3, "the view's badge counts errors and fatals");
        Eq(dev.WarnTotal, 1, "the view's badge counts warnings");
        Eq(dev.AlertTotal, 0, "errors in the tab you are looking at are not 'unread'");

        var prodLog = tmp.PathOf("logs/orders.log");
        Log.Append(prodLog, Enumerable.Range(0, 10).Select(i => Log.At(i, "INFO", $"order {i} placed")));
        var prod = shell.View("Prod");
        var orders = prod.AddSource(new LogSource { Path = prodLog, Name = "orders" });
        Check(shell.Wait(() => orders.TotalLines == 10), "a second view tails its own file");
        Eq(orders.Header, "orders", "a tab can be given its own name");

        Log.Append(prodLog, Log.At(20, "ERROR", "order 11 rejected"));
        Check(shell.Wait(() => prod.AlertTotal == 1), "an error in a view you are not looking at is flagged unread",
            $"AlertTotal {prod.AlertTotal}");
        Check(prod.HasAlert && prod.HasProblemOrErrors, "…and lights the view's badge");
        Eq(dev.ErrorTotal, 3, "one view's errors do not leak into another's badge");

        shell.Vm.SelectedView = prod;
        Eq(prod.AlertTotal, 0, "looking at the view clears its unread count");
        Eq(prod.ErrorTotal, 1, "…but not its error total");

        Check(shell.Hints.Any(h => h.Contains("pipe-delimited")),
            "a pipe-delimited file under keyword rules prompts the NLog preset hint",
            string.Join(" | ", shell.Hints));

        // ---- saving ------------------------------------------------------------------
        Check(shell.Vm.Dirty && shell.Vm.Title.EndsWith(" *"), "adding files marks the workspace unsaved", shell.Vm.Title);
        shell.Vm.Save();
        Check(File.Exists(shell.WorkspacePath), "saving writes loglens.workspace.json beside the app");
        Check(!shell.Vm.Dirty && !shell.Vm.Title.EndsWith('*'), "…and clears the unsaved mark", shell.Vm.Title);
        Check(Directory.GetFiles(tmp.Root, "*.tmp").Length == 0, "…leaving no temporary file behind");
    }

    // =====================================================================================

    private static void FilteringAndFind()
    {
        using var tmp = new TempDir();
        var path = tmp.PathOf("logs/shop.log");

        var seed = new List<string>();
        for (int i = 0; i < 130; i++) seed.Add(Log.At(i, "INFO", $"GET /orders/{1000 + i} 200"));
        seed.Add(Log.At(130, "INFO", "payment accepted order 2001"));
        seed.Add(Log.At(131, "INFO", "Payment accepted order 2002"));
        seed.Add(Log.At(132, "WARN", "payment slow order 2003"));
        seed.AddRange(Log.ErrorWithTrace(133, "payment declined order 2004"));
        seed.Add(Log.At(134, "DEBUG", "cache miss for basket 77"));
        seed.Add(Log.At(135, "INFO", "timeout talking to inventory"));
        seed.Add(Log.At(136, "WARN", "timeout talking to the bank"));
        seed.Add(Log.At(137, "INFO", "retry after timeout succeeded"));
        Log.Append(path, seed);

        using var shell = new Shell(tmp.Root);
        var tab = shell.View("Dev").AddSource(new LogSource { Path = path });
        Check(shell.Wait(() => tab.TotalLines == seed.Count), "the file is loaded", $"{tab.TotalLines}");

        int Has(string s, StringComparison c = StringComparison.OrdinalIgnoreCase) => seed.Count(l => l.Contains(s, c));

        // ---- Show / Hide text filters ------------------------------------------------
        tab.Filter.Include = "payment";
        Eq(tab.ShownLines, Has("payment"), "Show keeps only matching lines, ignoring case");
        Eq(tab.TotalLines, seed.Count, "…without dropping anything from the buffer");
        Check(tab.CountsSummary.Contains("shown"), "…and the status says how many are shown", tab.CountsSummary);

        tab.Filter.CaseSensitive = true;
        Eq(tab.ShownLines, Has("payment", StringComparison.Ordinal), "match case narrows the filter");
        tab.Filter.CaseSensitive = false;

        tab.Filter.Exclude = "declined";
        Eq(tab.ShownLines, Has("payment") - 1, "Hide removes lines from what Show kept");

        tab.Filter.Include = "";
        tab.Filter.Exclude = "GET /orders";
        Eq(tab.ShownLines, seed.Count - 130, "Hide works on its own");

        tab.Filter.Exclude = "";
        tab.Filter.IsRegex = true;
        tab.Filter.Include = @"order 200[13]$";
        Eq(tab.ShownLines, 2, "a regular expression filters");

        tab.Filter.Include = "([";
        Check(tab.FilterError is { Length: > 0 }, "a broken regular expression is reported", tab.FilterError ?? "(null)");
        Eq(tab.ShownLines, seed.Count, "…and filters nothing rather than hiding everything");

        tab.Filter.IsRegex = false;
        tab.Filter.Include = "payment";
        Log.Append(path, Log.At(140, "INFO", "payment refunded order 2001"), Log.At(141, "INFO", "unrelated"));
        Check(shell.Wait(() => tab.TotalLines == seed.Count + 2), "new lines arrive while a filter is on");
        Eq(tab.ShownLines, Has("payment") + 1, "…and only the matching one is shown");
        seed.Add(Log.At(140, "INFO", "payment refunded order 2001"));
        seed.Add(Log.At(141, "INFO", "unrelated"));

        tab.ClearAllFilters();
        Eq(tab.ShownLines, seed.Count, "clearing the filters shows everything again");

        // ---- severity chips ----------------------------------------------------------
        tab.ShowInfo = tab.ShowWarn = tab.ShowDebug = tab.ShowFatal = false;
        Eq(string.Join("\n", tab.Display.Select(l => l.Text)),
            string.Join("\n", Log.ErrorWithTrace(133, "payment declined order 2004")),
            "the Error chip alone shows the error and the stack trace under it");

        tab.ShowInfo = tab.ShowWarn = tab.ShowDebug = tab.ShowFatal = true;
        tab.ShowError = false;
        Eq(tab.ShownLines, seed.Count - 4, "switching Error off hides the error and its stack trace together");
        Check(!tab.Display.Any(l => l.Text.Contains("Gateway.Charge")), "…no orphaned stack frames are left behind");

        tab.ShowError = true;
        tab.ShowInfo = false;
        Eq(tab.ShownLines, tab.Buffer.Count - tab.InfoCount, "switching Info off hides exactly the INFO lines");

        tab.ShowWarn = false;
        tab.Filter.Include = "talking to";
        Eq(tab.ShownLines, 0, "chips and the text filter combine");
        tab.ClearAllFilters();
        Check(tab.ShowInfo && tab.ShowWarn && tab.ShownLines == seed.Count, "one reset restores chips and text filters");

        // ---- find in tab -------------------------------------------------------------
        var finder = new LineFinder();
        finder.Search(tab.Display, "timeout", false, false);
        Eq(finder.Hits.Count, Has("timeout"), "find counts every match");

        int first = finder.Step(tab.Display, "timeout", false, false, -1, +1);
        Check(first >= 0 && tab.Display[first].Text.Contains("timeout", StringComparison.OrdinalIgnoreCase), "find next lands on a match");
        Eq(finder.Status, $"1 of {Has("timeout")}", "find says which match you are on");

        int last = finder.Step(tab.Display, "timeout", false, false, first, -1);
        Eq(last, finder.Hits[^1], "find previous from the first match wraps to the last");
        Eq(finder.Step(tab.Display, "timeout", false, false, last, +1), first, "find next from the last match wraps to the first");

        finder.Search(tab.Display, @"order \d{4}$", true, false);
        Eq(finder.Hits.Count, 5, "find accepts a regular expression");
        finder.Search(tab.Display, "Payment", false, true);
        Eq(finder.Hits.Count, Has("Payment", StringComparison.Ordinal), "find can match case");
        Check(finder.Hits.Count < Has("payment"), "…which finds fewer than ignoring it");
        Eq(finder.Step(tab.Display, "no such text", false, false, -1, +1), -1, "find reports no match");

        // ---- go to a line ------------------------------------------------------------
        var target = LineWith(tab, "payment declined");
        int revealed = -1;
        tab.RevealIndexRequested = i => revealed = i;
        Eq(tab.RevealLineByNumber(target.Number), LogPaneVm.RevealOutcome.Revealed, "a line can be revealed by number");
        Check(revealed >= 0 && ReferenceEquals(tab.Display[revealed], target), "…and the pane is sent to that exact row");
        Check(!tab.FollowTail, "…which stops following the tail so it stays put");

        tab.Filter.Include = "GET";
        Eq(tab.RevealLineByNumber(target.Number), LogPaneVm.RevealOutcome.HiddenByFilters,
            "a line hidden by the filters is reported as hidden, not lost");
        Eq(tab.RevealLineByNumber(999_999), LogPaneVm.RevealOutcome.NotInBuffer, "a line that is not loaded is reported as such");
    }

    // =====================================================================================

    private static void PauseClearReloadAndCap()
    {
        using var tmp = new TempDir();
        var path = tmp.PathOf("logs/busy.log");
        Log.Append(path, Enumerable.Range(0, 50).Select(i => Log.At(i, "INFO", $"tick {i}")));

        using var shell = new Shell(tmp.Root);
        var tab = shell.View("Dev").AddSource(new LogSource { Path = path });
        Check(shell.Wait(() => tab.TotalLines == 50), "the file is loaded");

        // ---- pause -------------------------------------------------------------------
        tab.Paused = true;
        Log.Append(path, Enumerable.Range(50, 10).Select(i => Log.At(i, i == 55 ? "ERROR" : "INFO", $"tick {i}")));
        shell.Settle(500);
        Eq(tab.TotalLines, 50, "a paused tab holds new lines back");
        tab.Paused = false;
        Eq(tab.TotalLines, 60, "resuming delivers everything that was held");
        Eq(tab.ErrorCount, 1, "…classified as usual");

        // ---- clear -------------------------------------------------------------------
        long sizeBefore = new FileInfo(path).Length;
        tab.ClearBuffer();
        Eq(tab.TotalLines, 0, "clearing empties the pane");
        Eq(tab.ErrorCount, 0, "…and its counters");
        Eq(new FileInfo(path).Length, sizeBefore, "…and never touches the file");

        Log.Append(path, Log.At(60, "INFO", "after the clear"));
        Check(shell.Wait(() => tab.TotalLines == 1), "tailing carries on after a clear");
        Eq(tab.Buffer[0].Number, 61L, "…with the file's real line number");

        // ---- reload ------------------------------------------------------------------
        tab.ReloadFromDisk();
        Check(shell.Wait(() => tab.TotalLines == 61 && tab.Buffer[0].Number == 1),
            "reload reads the file again from the top", $"{tab.TotalLines} lines");

        // ---- the line cap ------------------------------------------------------------
        shell.Vm.Settings.MaxLines = 1000;
        var burst = Enumerable.Range(0, 3000)
            .Select(i => Log.At(100 + i, i % 100 == 0 ? "ERROR" : "INFO", $"burst {i}")).ToList();
        Log.Append(path, burst);
        Check(shell.Wait(() => tab.TotalLines > 0 && tab.Buffer[^1].Text == burst[^1]), "a burst larger than the cap is ingested");
        Check(tab.TotalLines <= 1000, "the buffer never exceeds Max lines", $"{tab.TotalLines}");
        Eq(tab.ErrorCount, tab.Buffer.Count(l => l.Severity == Severity.Error), "counters match what is still in the buffer");
        Eq(tab.ShownLines, tab.TotalLines, "the display matches the trimmed buffer");
        Eq(tab.Buffer[^1].Number, 61L + 3000, "trimmed lines keep their real line numbers");

        // ---- only the tail of a big file is read at start ----------------------------
        var big = tmp.PathOf("logs/big.log");
        var bigLines = Enumerable.Range(0, 40_000).Select(i => Log.At(i, "INFO", $"historic entry {i} " + new string('x', 40))).ToList();
        Log.Append(big, bigLines);
        shell.Vm.Settings.MaxLines = 200_000;
        shell.Vm.Settings.InitialTailKb = 64;

        var bigTab = shell.View("Dev").AddSource(new LogSource { Path = big });
        Check(shell.Wait(() => bigTab.IsPrimed && bigTab.TotalLines > 0), "a large file opens");
        Check(bigTab.TotalLines < bigLines.Count, "only the tail of a large file is read at start",
            $"{bigTab.TotalLines:N0} of {bigLines.Count:N0} lines");
        Eq(bigTab.Buffer[^1].Text, bigLines[^1], "…ending at the file's last line");
        Check(bigTab.Buffer[0].Text.StartsWith("2026-08-14"), "…and starting on a whole line, not a fragment", bigTab.Buffer[0].Text);
    }

    // =====================================================================================

    /// <summary>
    /// What took a work PC down: a file with no line breaks, and lines of megabytes.
    /// A tab must keep a bounded piece of each and carry on tailing.
    /// </summary>
    private static void OversizedLines()
    {
        using var tmp = new TempDir();
        using var shell = new Shell(tmp.Root);
        var dev = shell.View("Dev");
        int cap = LogTailer.MaxLineChars;

        var path = tmp.PathOf("logs/dump.log");
        // Opened first, then written to: a tab opens at the file's last two megabytes,
        // which would land inside the long line and drop it as a fragment.
        Log.Append(path, Log.At(0, "INFO", "before"));
        var tab = dev.AddSource(new LogSource { Path = path });
        Check(shell.Wait(() => tab.TotalLines == 1), "the log opens");
        Log.Append(path, Log.At(1, "ERROR", "payload " + new string('j', 3_000_000)), Log.At(2, "WARN", "after"));

        Check(shell.Wait(() => tab.TotalLines == 3), "a three-megabyte line does not stop the lines around it", $"{tab.TotalLines}");
        var big = tab.TotalLines == 3 ? tab.Buffer[1].Text : "";
        Check(big.Length > cap && big.Length < cap + 200, "the tab keeps no more of it than the cap", $"{big.Length:N0} characters");
        Check(big.Contains("LogLens cut this line"), "…and the line says it was cut", big.Length > 80 ? big[^80..] : big);
        Eq(tab.ErrorCount, 1, "it is still classified from its start");
        Eq(tab.WarnCount, 1, "…and so is the line after it");

        // A file that never writes a newline, growing while it is tailed.
        var endless = tmp.PathOf("logs/endless.bin");
        File.WriteAllText(endless, new string('x', 500_000));
        var raw = dev.AddSource(new LogSource { Path = endless });
        Check(shell.Wait(() => raw.IsPrimed), "a file with no line breaks opens");
        for (int i = 0; i < 4; i++) { File.AppendAllText(endless, new string('y', 500_000)); Thread.Sleep(120); }
        Eq(raw.TotalLines, 0, "nothing is shown while its one line has no end");
        File.AppendAllText(endless, "\n" + Log.At(5, "INFO", "a real line") + "\n");
        Check(shell.Wait(() => raw.TotalLines == 2), "when the newline comes, tailing carries on", $"{raw.TotalLines}");
        Check(raw.TotalLines == 2 && raw.Buffer[0].Text.Length < cap + 200 && raw.Buffer[1].Text.EndsWith("a real line"),
            "the 2.5 million characters before it were kept as one capped line",
            raw.TotalLines > 0 ? $"{raw.Buffer[0].Text.Length:N0} characters" : "");
    }

    /// <summary>
    /// Switching the merged timeline on for a view whose tabs are full used to copy
    /// every line of every file before trimming. It must take only what it keeps.
    /// And a file nobody is writing to is looked at less often, but still wakes up.
    /// </summary>
    private static void BigViewAndQuietFiles()
    {
        using var tmp = new TempDir();
        using var shell = new Shell(tmp.Root);
        var dev = shell.View("Dev");
        dev.Def.ShowMergedTimeline = false;
        shell.Vm.Settings.MaxLines = 1000;

        const int perFile = 2500;
        var tabs = new List<LogTab>();
        for (int f = 0; f < 3; f++)
        {
            var path = tmp.PathOf($"logs/svc{f}.log");
            Log.Append(path, Enumerable.Range(0, perFile).Select(i => Log.At(i, "INFO", $"svc{f} line {i}")));
            tabs.Add(dev.AddSource(new LogSource { Path = path }));
        }
        Check(shell.Wait(() => tabs.All(t => t.IsPrimed && t.TotalLines > 0 && t.Buffer[^1].Text.EndsWith($"line {perFile - 1}"))),
            "three full tabs", string.Join(",", tabs.Select(t => t.TotalLines)));
        int held = tabs.Sum(t => t.TotalLines);

        dev.Def.ShowMergedTimeline = true;
        var merged = dev.Merged!;
        shell.Ui.Pump();
        Eq(merged.TotalLines, 1000, $"the merged timeline takes its cap, not all {held} lines the tabs hold");
        Check(tabs.All(t => merged.Buffer.Any(l => l.Text == t.Buffer[^1].Text)), "…with the newest line of every file in it");
        Check(merged.Buffer[0].Timestamp >= Log.T0.AddSeconds(perFile - 340),
            "…and nothing older than the newest thousand", $"{merged.Buffer[0].Timestamp:HH:mm:ss}");
        Check(merged.Buffer.Zip(merged.Buffer.Skip(1)).All(p => p.First.Timestamp <= p.Second.Timestamp), "…in time order");
        Check(merged.Buffer.Select(l => l.Number).SequenceEqual(Enumerable.Range(1, 1000).Select(n => (long)n)), "…numbered from one");

        // ---- a quiet file --------------------------------------------------------------
        var quiet = tmp.PathOf("logs/quiet.log");
        Log.Append(quiet, "one");
        var got = new List<string>();
        using var tailer = new LogTailer(quiet, 0) { QuietAfterMs = 300, QuietIntervalMs = 500 };
        tailer.Batch += b => { lock (got) got.AddRange(b.Lines); };
        tailer.Start(40);
        Check(shell.Wait(() => { lock (got) return got.Count == 1; }), "a file is read when it is opened");
        Thread.Sleep(900);   // long enough to count as quiet
        Log.Append(quiet, "two");
        var sw = Stopwatch.StartNew();
        Check(shell.Wait(() => { lock (got) return got.Count == 2; }, 3000), "a file that had gone quiet is still picked up when it speaks", $"{sw.ElapsedMilliseconds} ms");
        Log.Append(quiet, "three");
        sw.Restart();
        Check(shell.Wait(() => { lock (got) return got.Count == 3; }, 3000) && sw.ElapsedMilliseconds < 400,
            "…and is back at the normal rate straight away", $"{sw.ElapsedMilliseconds} ms");

        // ---- more than one batch's worth ---------------------------------------------
        var bulk = tmp.PathOf("logs/bulk.log");
        int many = LogTailer.MaxBatchLines * 2 + 500;
        Log.Append(bulk, Enumerable.Range(0, many).Select(i => $"row {i}"));
        int count = 0, biggest = 0; string? lastRow = null;
        using var big = new LogTailer(bulk, 0);
        big.Batch += b => { lock (got) { count += b.Lines.Count; biggest = Math.Max(biggest, b.Lines.Count); if (b.Lines.Count > 0) lastRow = b.Lines[^1]; } };
        big.Start(40);
        Check(shell.Wait(() => { lock (got) return count == many; }), "a file bigger than one batch arrives complete", $"{count} of {many}");
        Check(biggest < many && lastRow == $"row {many - 1}", "…in more than one piece, in order", $"largest batch {biggest}");
    }

    private static void RotationAndMissingFiles()
    {
        using var tmp = new TempDir();
        using var shell = new Shell(tmp.Root);
        var dev = shell.View("Dev");

        // ---- a file that does not exist yet ------------------------------------------
        var later = tmp.PathOf("logs/later.log");
        var tab = dev.AddSource(new LogSource { Path = later });
        Check(shell.Wait(() => tab.IsPrimed && tab.HasError), "a missing file is reported on its tab", tab.Status ?? "(no status)");
        Check(dev.HasProblem, "…and on its view");

        Log.Append(later, Log.At(0, "INFO", "first"), Log.At(1, "INFO", "second"), Log.At(2, "WARN", "third"));
        Check(shell.Wait(() => tab.TotalLines == 3), "the file is picked up when it appears", $"{tab.TotalLines}");
        Check(shell.Wait(() => !tab.HasError), "…and the problem clears", tab.Status ?? "");

        // ---- truncate and rewrite ----------------------------------------------------
        using (var fs = new FileStream(later, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(Log.At(10, "INFO", "fresh start") + "\n");
            fs.Write(bytes, 0, bytes.Length);
        }
        Check(shell.Wait(() => tab.TotalLines == 1 && tab.Buffer[0].Text.EndsWith("fresh start")),
            "a truncated and rewritten file is shown from its new start",
            $"{tab.TotalLines} line(s), last: {(tab.TotalLines > 0 ? tab.Buffer[^1].Text : "")}");
        Eq(tab.TotalLines > 0 ? tab.Buffer[0].Number : -1, 1L, "…numbered from one again");
        Eq(tab.WarnCount, 0, "…with the old content's counters gone");

        // ---- rename-rotation (what NLog and log4net archiving do) ---------------------
        // A log that has been running a while, as one being rotated has. (The tailer
        // tells a new file from the old one by its being shorter than what was already
        // read; tests/RuleCheck records the limit of that.)
        Log.Append(later, Enumerable.Range(0, 60).Select(i => Log.At(11 + i, "INFO", $"before rotation {i}")));
        Check(shell.Wait(() => tab.TotalLines == 61), "the log grows before it is rotated");

        var rotated = tmp.PathOf("logs/later.1.log");
        File.Move(later, rotated);
        Log.Append(later, Log.At(120, "INFO", "after rotation"), Log.At(121, "ERROR", "new file error"));
        Check(shell.Wait(() => tab.TotalLines == 2 && tab.Buffer[^1].Text.EndsWith("new file error")),
            "after the logger renames the file away, the new file at the same path is tailed",
            $"{tab.TotalLines} line(s)");
        Check(File.ReadAllText(rotated).Contains("fresh start"), "…and the renamed file is left alone");

        Log.Append(later, Log.At(122, "INFO", "still tailing"));
        Check(shell.Wait(() => tab.TotalLines == 3), "…and keeps being tailed");

        // ---- a wildcard follows the newest file ---------------------------------------
        var day1 = tmp.PathOf("roll/svc-20260813.log");
        Log.Append(day1, Enumerable.Range(0, 5).Select(i => Log.At(i, "INFO", $"day one {i}")));
        File.SetLastWriteTimeUtc(day1, DateTime.UtcNow.AddHours(-2));

        var roll = dev.AddSource(new LogSource { Path = Path.Combine(tmp.Root, "roll", "svc-*.log") });
        Check(shell.Wait(() => roll.TotalLines == 5), "a wildcard opens the newest matching file");
        Eq(Path.GetFileName(roll.ResolvedFilePath), "svc-20260813.log", "…and says which file that is");

        var day2 = tmp.PathOf("roll/svc-20260814.log");
        Log.Append(day2, Log.At(100, "INFO", "day two 0"), Log.At(101, "WARN", "day two 1"));
        Check(shell.Wait(() => roll.TotalLines > 0 && roll.Buffer[^1].Text.EndsWith("day two 1")),
            "when the log rolls to a new name the tab follows it");
        Eq(Path.GetFileName(roll.ResolvedFilePath), "svc-20260814.log", "…and resolves to the new file");

        Log.Append(day2, Log.At(102, "INFO", "day two 2"));
        Check(shell.Wait(() => roll.Buffer[^1].Text.EndsWith("day two 2")), "…and keeps tailing it");

        // ---- pointing a tab somewhere else -------------------------------------------
        roll.Source.Path = later;
        Check(shell.Wait(() => roll.TotalLines == 3 && roll.Buffer[0].Text.EndsWith("after rotation")),
            "changing a tab's path restarts it on the new file", $"{roll.TotalLines}");
        Eq(roll.Header, "later.log", "…and renames the tab");
    }

    // =====================================================================================

    private static void MergedTimeline()
    {
        using var tmp = new TempDir();
        var a = tmp.PathOf("logs/web.log");
        var b = tmp.PathOf("logs/worker.log");

        // Interleaved: web on even seconds, worker on odd.
        Log.Append(a, Enumerable.Range(0, 10).Select(i => Log.At(i * 2, "INFO", $"alpha-{i}", "Acme.Web")));
        Log.Append(b, Enumerable.Range(0, 10).Select(i => Log.At(i * 2 + 1, "INFO", $"beta-{i}", "Acme.Worker")));

        using var shell = new Shell(tmp.Root, ws =>
        {
            var dev = ws.Views[0];
            dev.Sources.Add(new LogSource { Path = a });
            dev.Sources.Add(new LogSource { Path = b });
            dev.ShowMergedTimeline = true;
        });

        var view = shell.View("Dev");
        var merged = view.Merged;
        Check(merged is not null && ReferenceEquals(view.Tabs[0], merged), "a view with the merged timeline on shows it as the first tab");
        if (merged is null) return;

        var web = view.FileTabs.First(t => t.Header == "web.log");
        var worker = view.FileTabs.First(t => t.Header == "worker.log");

        static bool Sorted(LogPaneVm p)
        {
            for (int i = 1; i < p.Buffer.Count; i++)
                if (p.Buffer[i].Timestamp < p.Buffer[i - 1].Timestamp) return false;
            return true;
        }
        static string Tags(LogPaneVm p) => string.Join(" ", p.Buffer.Select(l => l.Text[(l.Text.LastIndexOf('|') + 1)..]));

        Check(shell.Wait(() => merged.TotalLines == 20), "the merged timeline holds every file's lines", $"{merged.TotalLines}");
        Eq(Tags(merged), string.Join(" ", Enumerable.Range(0, 10).Select(i => $"alpha-{i} beta-{i}")),
            "two files' lines are interleaved in time order");
        Check(merged.ShowsSourceColumn, "the merged timeline shows which file each line came from");
        Check(merged.Buffer.All(l => l.SourceName == (l.Text.Contains("alpha") ? "web.log" : "worker.log")),
            "every merged line names its own file");
        Check(web.SourceColor != worker.SourceColor, "each file gets its own colour in the merged view");
        Check(merged.PathSpec.Contains("web.log") && merged.PathSpec.Contains("worker.log"), "the status bar lists the merged files", merged.PathSpec);

        // ---- live, arriving out of order ---------------------------------------------
        Log.Append(b, Log.At(101, "INFO", "beta-late"));
        Log.Append(a, Log.At(100, "ERROR", "alpha-late"));
        Check(shell.Wait(() => merged.TotalLines == 22), "live lines reach the merged timeline");
        Check(Tags(merged).EndsWith("alpha-late beta-late"), "lines that arrive out of order are released in time order", Tags(merged));

        Eq(view.ErrorTotal, 1, "the sidebar badge counts an error once, not once per pane");
        Eq(merged.ErrorCount, 1, "the merged pane counts it too");

        // A line older than what has already been released: a file that stalled.
        shell.Settle(600);
        Log.Append(a, Log.At(50, "WARN", "alpha-stalled"));
        Check(shell.Wait(() => merged.TotalLines == 23 && Sorted(merged)),
            "a line that turns up late is sorted into place", Tags(merged));
        Check(merged.MergeInfo.Contains("late"), "…and the status bar says a late batch was re-sorted", merged.MergeInfo);

        // ---- filtering the merged pane -----------------------------------------------
        merged.Filter.Include = "beta";
        Eq(merged.ShownLines, 11, "the merged pane has its own filter");
        Eq(worker.ShownLines, worker.TotalLines, "…which does not filter the file tabs");
        merged.ClearAllFilters();

        // ---- go to the line in its own tab -------------------------------------------
        var pick = merged.Buffer.First(l => l.Text.EndsWith("beta-3"));
        Eq(merged.SourceTabFor(pick), worker, "a merged line knows its file tab");
        int revealed = -1;
        worker.RevealIndexRequested = i => revealed = i;
        merged.NavigateToSourceRequested?.Invoke(worker, pick);
        shell.Ui.Pump();
        Eq(view.SelectedTab, (LogPaneVm)worker, "'go to file tab' switches to the line's own tab");
        Check(revealed >= 0 && worker.Display[revealed].Text == pick.Text, "…and lands on the same line");

        worker.Filter.Include = "no such thing";
        merged.NavigateToSourceRequested?.Invoke(worker, pick);
        shell.Ui.Pump();
        Check(shell.Messages.Any(m => m.Contains("hidden by its filters")),
            "…and says so when that tab's filters hide the line", string.Join(" | ", shell.Messages));
        worker.ClearAllFilters();

        // ---- pause -------------------------------------------------------------------
        merged.Paused = true;
        Log.Append(b, Log.At(200, "INFO", "beta-held"));
        Check(shell.Wait(() => worker.TotalLines == 12), "pausing the merged pane does not pause the file tabs");
        shell.Settle(500);
        Eq(merged.TotalLines, 23, "the paused merged pane holds the line back");
        merged.Paused = false;
        Check(shell.Wait(() => merged.TotalLines == 24), "…and releases it on resume");

        // ---- sources come and go -----------------------------------------------------
        view.RemoveTab(web);
        Check(shell.Wait(() => merged.TotalLines == worker.TotalLines && merged.Buffer.All(l => l.SourceName == "worker.log")),
            "removing a file removes its lines from the merged timeline", $"{merged.TotalLines}");
        Eq(view.Def.Sources.Count, 1, "…and from the view's saved sources");
        Eq(view.ErrorTotal, 0, "…and from the badge");

        view.Def.ShowMergedTimeline = false;
        Check(view.Merged is null && !view.Tabs.OfType<MergedTab>().Any(), "switching the merged timeline off removes its tab");

        int before = worker.TotalLines;
        view.Def.ShowMergedTimeline = true;
        var again = view.Merged;
        Check(again is not null && shell.Wait(() => again!.TotalLines == before),
            "switching it back on fills it from what the tabs already hold");
        Eq(worker.TotalLines, before, "…without making the file tabs re-read anything");
    }
}
