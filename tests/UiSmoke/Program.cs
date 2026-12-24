using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using LogLens.Models;
using LogLens.Services;

namespace LogLens.UiSmoke;

/// <summary>
/// Starts the real LogLens.exe and uses it the way a person would, through Windows
/// UI Automation: watch a log grow, open the Archives window, search, open a hit,
/// close the app.
///
/// tests/Integration proves the logic both shells share. This proves the part it
/// cannot reach: that the WPF window is actually wired to that logic - the button
/// opens the window, the grid shows the files, a double-click lands on the line.
/// It needs a desktop session, so it runs in CI on the Windows runner and nowhere
/// else. Same PASS / FAIL convention as the other two suites; screenshots of each
/// stage are written beside the results so a red run can be looked at.
/// </summary>
internal static class Program
{
    private static int _passed, _failed;
    private static string _shots = "";

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var exe = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine("LogLens", "bin", "Release", "net10.0-windows", "LogLens.exe"));
        _shots = Path.GetFullPath(args.Length > 1 ? args[1] : "ui-smoke-shots");
        Directory.CreateDirectory(_shots);

        if (!File.Exists(exe))
        {
            Console.WriteLine($"FAIL  LogLens.exe not found at {exe} - build LogLens first");
            return 1;
        }

        Console.WriteLine($"== UI smoke test of {exe} ==");

        try { Run(exe); }
        catch (Exception ex)
        {
            Check(false, "the smoke test ran to completion", ex.ToString());
            Shot("exception");
        }

        Console.WriteLine();
        Console.WriteLine(_failed == 0 ? $"UI smoke test passed ({_passed} checks)." : $"{_failed} FAILED, {_passed} passed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string exe)
    {
        var appDir = Path.GetDirectoryName(exe)!;
        var data = Path.Combine(Path.GetTempPath(), "loglens-ui-" + Guid.NewGuid().ToString("N")[..8]);
        var logs = Path.Combine(data, "logs");
        var archiveDir = Path.Combine(logs, "archive");
        Directory.CreateDirectory(archiveDir);

        // ./logs/app.log live, ./logs/archive/app.<date>.log rolled away: NLog's shape.
        var live = Path.Combine(logs, "app.log");
        var t0 = new DateTime(2026, 8, 14, 9, 0, 0);
        static string L(DateTime at, string level, string msg) => $"{at:yyyy-MM-dd HH:mm:ss.ffff}|{level}|Acme.Web|{msg}";

        Append(live, Enumerable.Range(0, 150).Select(i => L(t0.AddSeconds(i), "INFO", $"live request {i}")));

        var day = new DateTime(2026, 8, 12, 8, 0, 0);
        var hitLine = L(day.AddSeconds(137), "ERROR", "Charge failed OrderId=4242");
        var archived = Enumerable.Range(1, 300)
            .Select(n => n == 137 ? hitLine : L(day.AddSeconds(n), "INFO", $"archived request {n}")).ToList();
        var archive12 = Path.Combine(archiveDir, "app.2026-08-12.log");
        Append(archive12, archived);
        Append(Path.Combine(archiveDir, "app.2026-08-11.log"),
            Enumerable.Range(1, 100).Select(n => L(day.AddDays(-1).AddSeconds(n), "INFO", $"older request {n}")));
        File.SetLastWriteTime(archive12, DateTime.Now.AddDays(-2));
        File.SetLastWriteTime(Path.Combine(archiveDir, "app.2026-08-11.log"), DateTime.Now.AddDays(-3));

        // The app is portable: it reads the workspace beside its exe. Put ours there
        // and put back whatever was there before.
        var wsPath = Path.Combine(appDir, WorkspaceStore.FileName);
        var backup = File.Exists(wsPath) ? File.ReadAllBytes(wsPath) : null;

        var ws = Workspace.CreateDefault();
        ws.Settings.PollIntervalMs = 100;
        ws.Settings.CheckForUpdates = false;     // no network from a test
        ws.Alerts.Enabled = false;               // no tray balloon over the screenshots
        ws.Settings.TriageAssistant = "off";     // the runner may or may not have a CLI; the rules always answer
        var prod = ws.Views.First(v => v.Name == "Prod");
        prod.Sources.Add(new LogSource { Path = live });
        ws.ActiveViewId = prod.Id;
        ws.WindowWidth = 1400; ws.WindowHeight = 800; ws.WindowLeft = 40; ws.WindowTop = 40;
        WorkspaceStore.Save(ws, wsPath);

        var errorLog = Path.Combine(Path.GetTempPath(), "loglens-errors.log");
        long errorsBefore = File.Exists(errorLog) ? new FileInfo(errorLog).Length : 0;

        using var app = Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = appDir, UseShellExecute = false })!;
        try
        {
            Drive(app, live, hitLine, t0);

            // ---- close it the way a user does ----------------------------------------
            var main = MainWindowOf(app);
            if (main is not null && main.TryGetCurrentPattern(WindowPattern.Pattern, out var wp)) ((WindowPattern)wp).Close();
            Check(app.WaitForExit(20_000), "closing the main window ends the process");
            if (app.HasExited) Eq(app.ExitCode, 0, "…with a clean exit code");

            var saved = File.Exists(wsPath) ? File.ReadAllText(wsPath) : "";
            Check(saved.Contains("app.log"), "the workspace is saved on close");
            Check(!saved.Contains("2026-08-12"), "…without the archive tab that was open");

            long errorsAfter = File.Exists(errorLog) ? new FileInfo(errorLog).Length : 0;
            string newErrors = "";
            if (errorsAfter > errorsBefore)
            {
                using var fs = new FileStream(errorLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.Seek(errorsBefore, SeekOrigin.Begin);
                newErrors = new StreamReader(fs).ReadToEnd();
            }
            Check(newErrors.Length == 0, "the session logged no handled or unhandled errors", newErrors);

            McpOverStdio(exe, Path.Combine(appDir, "loglens.issues.db"));
        }
        finally
        {
            if (!app.HasExited) { try { app.Kill(true); app.WaitForExit(5000); } catch { } }

            if (backup is not null) File.WriteAllBytes(wsPath, backup); else TryDelete(wsPath);
            foreach (var f in Directory.GetFiles(appDir, "loglens.issues.db*")) TryDelete(f);
            try { Directory.Delete(data, true); } catch { }
        }
    }

    private static void Drive(Process app, string live, string hitLine, DateTime t0)
    {
        // ---- the main window ---------------------------------------------------------
        var main = WaitFor(() => MainWindowOf(app), 60_000);
        Check(main is not null, "LogLens starts and shows its main window");
        if (main is null) return;
        Check(main.Current.Name.StartsWith("LogLens"), "the window is titled LogLens", main.Current.Name);

        var lines = WaitFor(() => ById(main, "Lines"), 20_000);
        Check(lines is not null, "the log pane is on screen");
        if (lines is null) { Shot("no-pane"); return; }

        Check(WaitFor(() => Named(lines, "live request 149"), 20_000) is not null,
            "the saved view's log is tailed and its last line is visible");
        Check(Named(main, "app.log", exact: true) is not null, "the file has a tab");

        Append(live, [$"{t0.AddSeconds(500):yyyy-MM-dd HH:mm:ss.ffff}|ERROR|Acme.Web|written while the window is open"]);
        Check(WaitFor(() => Named(lines, "written while the window is open"), 10_000) is not null,
            "a line written while the window is open appears in it");
        Shot("1-main-window");

        // ---- the Archives window -----------------------------------------------------
        var open = ById(main, "OpenArchives");
        Check(open is not null, "a live tab offers an Archives button");
        if (open is null) return;
        Invoke(open);

        var archives = WaitFor(() => ArchivesWindowOf(app), 15_000);
        Check(archives is not null, "the Archives button opens the Archives window");
        if (archives is null) { Shot("no-archives-window"); return; }
        Check(archives.Current.Name.Contains("app.log") && ById(archives, "TermBox") is not null,
            "…titled with the log it belongs to", archives.Current.Name);

        var fileGrid = ById(archives, "FileGrid")!;
        Check(WaitFor(() => Named(fileGrid, "app.2026-08-12.log", exact: true), 15_000) is not null
              && Named(fileGrid, "app.2026-08-11.log", exact: true) is not null,
            "the archives in ./archive are listed");
        Check(Named(archives, "2 file(s)") is not null, "…with a summary under the list");

        // ---- search ------------------------------------------------------------------
        var term = ById(archives, "TermBox")!;
        ((ValuePattern)term.GetCurrentPattern(ValuePattern.Pattern)).SetValue("OrderId=4242");
        Invoke(ById(archives, "SearchButton")!);

        var hitGrid = ById(archives, "HitGrid")!;
        var hitCell = WaitFor(() => Named(hitGrid, "OrderId=4242"), 20_000);
        Check(hitCell is not null, "searching the archives finds the line");
        Check(Named(hitGrid, "137", exact: true) is not null, "…with its line number");
        Check(Named(archives, "1 hit(s) in 2 file(s)") is not null, "…and a summary of the search");
        Shot("2-archives-search");
        if (hitCell is null) return;

        // ---- open the hit ------------------------------------------------------------
        try { archives.SetFocus(); } catch { }
        DoubleClick(hitCell);

        var archiveTab = WaitFor(() => Named(main, "app.2026-08-12.log (archive)", exact: true), 15_000);
        Check(archiveTab is not null, "double-clicking a hit opens the archive as a tab in the main window");
        if (archiveTab is null) { Shot("no-archive-tab"); return; }

        // The tab's pane replaced the live one; find it again.
        var archiveLines = WaitFor(() =>
        {
            var pane = ById(main, "Lines");
            return pane is not null && Named(pane, "OrderId=4242") is not null ? pane : null;
        }, 15_000);
        Check(archiveLines is not null, "…scrolled to the hit, which is on screen");

        if (archiveLines is not null)
        {
            var selected = archiveLines.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
                .Cast<AutomationElement>()
                .Where(IsSelected).ToList();
            Check(selected.Count == 1 && (selected[0].Current.Name.Contains("OrderId=4242") || Named(selected[0], "OrderId=4242") is not null),
                "…and selected", $"{selected.Count} selected row(s)");
        }

        Check(ById(main, "CloseArchive") is not null, "an archive tab offers Close archive");
        Check(ById(main, "OpenArchives") is null, "…and no Archives button of its own");
        Shot("3-archive-tab");

        // ---- close the archive tab, back to the live log -----------------------------
        var close = ById(main, "CloseArchive");
        if (close is not null) Invoke(close);
        Check(WaitFor(() => Named(main, "app.2026-08-12.log (archive)", exact: true) is null ? main : null, 10_000) is not null,
            "Close archive removes the tab");

        Append(live, [$"{t0.AddSeconds(501):yyyy-MM-dd HH:mm:ss.ffff}|INFO|Acme.Web|still tailing after the archive"]);
        Check(WaitFor(() => ById(main, "Lines") is { } p ? Named(p, "still tailing after the archive") : null, 10_000) is not null,
            "the live log is still being tailed afterwards");

        // ---- the Archives window closes with its own close button --------------------
        if (archives.TryGetCurrentPattern(WindowPattern.Pattern, out var awp)) ((WindowPattern)awp).Close();
        Check(WaitFor(() => ArchivesWindowOf(app) is null ? main : null, 10_000) is not null, "the Archives window closes");
        Check(!app.HasExited && MainWindowOf(app) is not null, "…leaving the main window open");

        Triage(app, main, live);
    }

    /// <summary>
    /// The triage button, in the real Issues window. The assistant is switched off in
    /// this workspace, so the answer is LogLens's own and the same on every run.
    /// </summary>
    private static void Triage(Process app, AutomationElement main, string live)
    {
        // Three errors stamped now: new, repeating, and in the Prod view.
        var now = DateTime.Now;
        Append(live, Enumerable.Range(0, 3).Select(i =>
            $"{now.AddSeconds(i - 5):yyyy-MM-dd HH:mm:ss.ffff}|ERROR|Acme.Web|Checkout failed for order {9000 + i}"));
        Check(WaitFor(() => ById(main, "Lines") is { } p ? Named(p, "Checkout failed for order 9002") : null, 10_000) is not null,
            "three fresh errors arrive in the live log");

        var tools = Named(main, "Tools", exact: true);
        Check(tools is not null, "the Tools menu is there");
        if (tools is null) return;
        ((ExpandCollapsePattern)tools.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();

        var item = WaitFor(() => ById(main, "IssuesMenu"), 10_000);
        Check(item is not null, "…and offers Issues");
        if (item is null) return;

        // The Issues window is modal, so the click that opens it does not return
        // until it closes: make it from another thread and get on with the test.
        _ = Task.Run(() => { try { Invoke(item); } catch { /* the window closing ends the call */ } });

        var issues = WaitFor(() => WindowsOf(app).FirstOrDefault(w => Safe(() => w.Current.Name == "Issues")), 15_000);
        Check(issues is not null, "Tools ▸ Issues opens the Issues window");
        if (issues is null) return;

        Check(WaitFor(() => Named(issues, "Checkout failed for order"), 10_000) is not null, "the three errors are listed as one issue");
        Check(Named(issues, "Fix now", exact: true) is not null, "its row already shows LogLens's verdict: Fix now");

        var rowButton = ById(issues, "TriageRow");
        Check(rowButton is not null, "every row has a triage button");
        if (rowButton is not null)
        {
            Invoke(rowButton);

            string Text() => ById(issues, "TriageText") is { } t && t.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)
                ? ((ValuePattern)vp).Current.Value : "";
            Check(WaitFor(() => Text().Contains("Fix now") ? issues : null, 15_000) is not null,
                "pressing it selects the issue and shows the verdict with its reasons", Text());
            Check(Text().Contains("LogLens rules") && Text().Contains("production view"),
                "…saying who decided and why", Text());

            var apply = ById(issues, "ApplyTriageButton");
            Check(apply is not null && apply.Current.Name == "Copy fix prompt" && apply.Current.IsEnabled,
                "the action button offers what the verdict calls for", apply?.Current.Name ?? "(missing)");
        }

        Shot("4-issues-triage");

        if (issues.TryGetCurrentPattern(WindowPattern.Pattern, out var iwp)) ((WindowPattern)iwp).Close();
        Check(WaitFor(() => WindowsOf(app).All(w => Safe(() => w.Current.Name != "Issues")) ? main : null, 10_000) is not null,
            "the Issues window closes");
    }

    /// <summary>
    /// "LogLens.exe --mcp": the same exe as a Model Context Protocol server, driven
    /// the way Copilot or Claude drives it - redirected pipes, one JSON message per
    /// line. Worth checking against the real exe because it is a GUI-subsystem
    /// program: nothing but running it shows that it answers on standard output,
    /// opens no window, and exits when the client hangs up.
    /// </summary>
    private static void McpOverStdio(string exe, string db)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--mcp");
        psi.ArgumentList.Add("--db");
        psi.ArgumentList.Add(db);

        using var server = Process.Start(psi)!;
        try
        {
            var reading = server.StandardOutput.ReadToEndAsync();
            server.StandardInput.Write(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}\n" +
                "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"list_issues\",\"arguments\":{}}}\n");
            server.StandardInput.Close();

            Check(server.WaitForExit(30_000), "LogLens.exe --mcp exits when its client closes the pipe");
            if (!server.HasExited) return;
            Eq(server.ExitCode, 0, "…with a clean exit code");

            var replies = reading.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Eq(replies.Length, 2, "it answers two requests with two lines on standard output");
            if (replies.Length < 2) return;
            Check(replies[0].Contains("\"name\":\"loglens\"") && replies[0].Contains("\"protocolVersion\":\"2025-06-18\""),
                "the first is the MCP handshake", replies[0]);
            Check(replies[1].Contains("Checkout failed for order") && replies[1].Contains("fix-now"),
                "the second lists the issue the window just showed, with its verdict", replies[1]);
        }
        finally
        {
            if (!server.HasExited) { try { server.Kill(true); } catch { } }
        }
    }

    // ---- UI Automation helpers ---------------------------------------------------------

    private static List<AutomationElement> WindowsOf(Process app)
    {
        var list = new List<AutomationElement>();
        try
        {
            foreach (AutomationElement w in AutomationElement.RootElement.FindAll(TreeScope.Children,
                         new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id)))
            {
                list.Add(w);
                // An owned window can be reported under its owner rather than the desktop.
                foreach (AutomationElement child in w.FindAll(TreeScope.Children,
                             new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window)))
                    list.Add(child);
            }
        }
        catch (ElementNotAvailableException) { }
        return list;
    }

    private static AutomationElement? MainWindowOf(Process app)
        => WindowsOf(app).FirstOrDefault(w => Safe(() => w.Current.Name.StartsWith("LogLens")));

    /// <summary>
    /// By title, not by content: UI Automation reports an owned window underneath
    /// its owner, so the main window "contains" everything the Archives window does.
    /// </summary>
    private static AutomationElement? ArchivesWindowOf(Process app)
        => WindowsOf(app).FirstOrDefault(w => Safe(() => w.Current.Name.StartsWith("Archives")));

    private static AutomationElement? ById(AutomationElement root, string id)
        => Safe(() => root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)));

    /// <summary>Any element under <paramref name="root"/> whose name is, or contains, the text.</summary>
    private static AutomationElement? Named(AutomationElement root, string text, bool exact = false)
        => Safe(() =>
        {
            if (exact) return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, text));
            foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                if (e.Current.Name.Contains(text, StringComparison.Ordinal)) return e;
            return null;
        });

    private static bool IsSelected(AutomationElement e)
        => Safe(() => e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p) && ((SelectionItemPattern)p).Current.IsSelected);

    private static void Invoke(AutomationElement e)
        => ((InvokePattern)e.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    private static T? Safe<T>(Func<T?> f)
    {
        try { return f(); }
        catch (ElementNotAvailableException) { return default; }
        catch (COMException) { return default; }
        catch (InvalidOperationException) { return default; }
    }

    private static T? WaitFor<T>(Func<T?> find, int timeoutMs) where T : class
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var found = find();
            if (found is not null) return found;
            if (clock.ElapsedMilliseconds > timeoutMs) return null;
            Thread.Sleep(200);
        }
    }

    // ---- real input, for the one gesture with no automation pattern ---------------------

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    private static void DoubleClick(AutomationElement e)
    {
        var r = e.Current.BoundingRectangle;
        int x = (int)(r.Left + Math.Min(r.Width / 2, 60)), y = (int)(r.Top + r.Height / 2);
        SetCursorPos(x, y);
        Thread.Sleep(150);
        for (int i = 0; i < 2; i++)
        {
            mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);   // left down
            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);   // left up
            Thread.Sleep(60);
        }
    }

    private static void Shot(string name)
    {
        try
        {
            int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
            if (w <= 0 || h <= 0) return;
            using var bmp = new System.Drawing.Bitmap(w, h);
            using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(0, 0, 0, 0, bmp.Size);
            bmp.Save(Path.Combine(_shots, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        }
        catch (Exception ex) { Console.WriteLine($"        (no screenshot '{name}': {ex.Message})"); }
    }

    // ---- small things ------------------------------------------------------------------

    private static void Append(string path, IEnumerable<string> lines)
    {
        var bytes = new UTF8Encoding(false).GetBytes(string.Join("\n", lines) + "\n");
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(true);
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch { } }

    private static void Check(bool ok, string what, string detail = "")
    {
        if (ok) _passed++; else _failed++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}" + (ok || detail.Length == 0 ? "" : $"\n        {detail}"));
    }

    private static void Eq<T>(T actual, T expected, string what)
        => Check(EqualityComparer<T>.Default.Equals(actual, expected), what, $"expected <{expected}>, got <{actual}>");
}
