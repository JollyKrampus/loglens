using System.Diagnostics;
using System.Text;
using LogLens.Core;
using LogLens.Models;
using LogLens.Services;
using LogLens.ViewModels;

namespace LogLens.Integration;

/// <summary>
/// A stand-in UI thread that queues posts until the scenario pumps them. Running
/// them inline would not do: tailers and timers post from threadpool threads, so
/// view-model code would run on several threads at once - something a real
/// dispatcher never allows. Same shape as the one in tests/RuleCheck.
/// </summary>
internal sealed class PumpedUi : IUiThread
{
    private readonly Queue<Action> _queue = new();

    public void Post(Action action)
    {
        lock (_queue) _queue.Enqueue(action);
    }

    public void Pump()
    {
        while (true)
        {
            Action next;
            lock (_queue)
            {
                if (_queue.Count == 0) return;
                next = _queue.Dequeue();
            }
            next();
        }
    }
}

/// <summary>One alert decision, as a shell would have acted on it.</summary>
internal sealed record AlertSeen(AlertOutcome Outcome, string View, string Tab, string? Title, string? Body);

/// <summary>
/// LogLens without a window. It wires a <see cref="MainVm"/> the way both real
/// shells do in their MainWindow constructors - workspace beside it, the issue
/// database beside the workspace, alerts decided by <see cref="AlertPolicy"/>,
/// auto-save on a tick - and nothing more, so a scenario exercises the app's own
/// logic and not a re-implementation of it. What a shell would show the user
/// (message boxes, status-bar hints, notifications) is collected in lists.
/// </summary>
internal sealed class Shell : IDisposable
{
    public string Dir { get; }
    public string WorkspacePath { get; }
    public string IssuesDbPath { get; }
    public PumpedUi Ui { get; } = new();
    public MainVm Vm { get; }
    public IssueRecorder Issues { get; }
    public AlertPolicy Policy { get; }

    /// <summary>What "is the app in front?" answers. A scenario flips it.</summary>
    public bool Foreground { get; set; }

    public List<AlertSeen> Alerts { get; } = [];
    public List<string> Messages { get; } = [];
    public List<string> Hints { get; } = [];

    public Shell(string dir, Action<Workspace>? firstRun = null)
    {
        Dir = dir;
        WorkspacePath = Path.Combine(dir, WorkspaceStore.FileName);
        bool fresh = !File.Exists(WorkspacePath);

        // Both shells: an unreadable workspace is reported, then replaced by a fresh one.
        Workspace ws;
        try { ws = WorkspaceStore.Load(WorkspacePath); }
        catch (Exception ex)
        {
            Messages.Add(ex.Message);
            ws = Workspace.CreateDefault();
        }
        if (fresh)
        {
            // The fastest the app allows, so a scenario waits milliseconds, not seconds.
            ws.Settings.PollIntervalMs = 50;
            ws.Settings.MergeWindowMs = 200;
            ws.Alerts.ThrottleSeconds = 0;
            firstRun?.Invoke(ws);
        }

        Vm = new MainVm(ws, WorkspacePath, Ui);
        Vm.UserMessage += Messages.Add;
        Vm.FormatHint += Hints.Add;

        IssuesDbPath = Path.Combine(dir, "loglens.issues.db");
        Issues = new IssueRecorder(new IssueStore(IssuesDbPath), Vm.Settings);
        Vm.LinesIngested += (view, tab, lines) => Issues.Observe(view.Name, tab.Header, lines);

        Policy = new AlertPolicy(Vm.Alerts);
        Vm.AlertsDetected += (view, tab, lines) =>
        {
            var outcome = Policy.Decide(Foreground, view.Name, view.Def.AlertsEnabled, lines,
                                        out var trigger, out int count);
            Alerts.Add(new AlertSeen(outcome, view.Name, tab.Header,
                trigger is null ? null : AlertPolicy.Title(view.Name, trigger, count),
                trigger is null ? null : AlertPolicy.Body(trigger)));
        };
    }

    public ViewVm View(string name) => Vm.Views.First(v => v.Name == name);

    /// <summary>The shells' "Add files…": add the source, then mark the workspace unsaved.</summary>
    public LogTab AddFile(ViewVm view, LogSource source)
    {
        var tab = view.AddSource(source);
        Vm.Dirty = true;
        return tab;
    }

    /// <summary>The shells' auto-save timer body.</summary>
    public void AutoSaveTick()
    {
        if (!Vm.Dirty || !Vm.Settings.AutoSaveWorkspace) return;
        Vm.Save();
    }

    /// <summary>Pumps the UI queue until <paramref name="done"/> or the timeout.</summary>
    public bool Wait(Func<bool> done, int timeoutMs = 8000)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Ui.Pump();
            if (done()) return true;
            if (clock.ElapsedMilliseconds > timeoutMs) return false;
            Thread.Sleep(10);
        }
    }

    /// <summary>Lets the app run for a while - for asserting that nothing happens.</summary>
    public void Settle(int ms = 400)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < ms) { Ui.Pump(); Thread.Sleep(10); }
        Ui.Pump();
    }

    public void Dispose()
    {
        Vm.Dispose();
        Issues.Dispose();
        Ui.Pump();
    }
}

/// <summary>A scratch folder that cleans up after itself.</summary>
internal sealed class TempDir : IDisposable
{
    public string Root { get; } =
        Path.Combine(Path.GetTempPath(), "loglens-it-" + Guid.NewGuid().ToString("N")[..10]);

    public TempDir() => Directory.CreateDirectory(Root);

    public string PathOf(string relative)
    {
        var full = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return full;
    }

    public void Dispose()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try { Directory.Delete(Root, true); return; }
            catch { Thread.Sleep(100); }
        }
    }
}

/// <summary>Writes logs the way a logging framework does: append, shared, flushed.</summary>
internal static class Log
{
    public static readonly DateTime T0 = new(2026, 8, 14, 9, 0, 0);

    /// <summary>NLog's default pipe layout: ${longdate}|${level:uppercase=true}|${logger}|${message}.</summary>
    public static string Line(DateTime at, string level, string logger, string message)
        => $"{at:yyyy-MM-dd HH:mm:ss.ffff}|{level}|{logger}|{message}";

    public static string At(int seconds, string level, string message, string logger = "Acme.Web")
        => Line(T0.AddSeconds(seconds), level, logger, message);

    public static void Append(string path, params string[] lines) => Append(path, (IEnumerable<string>)lines);

    public static void Append(string path, IEnumerable<string> lines, string newline = "\n")
    {
        var sb = new StringBuilder();
        foreach (var l in lines) sb.Append(l).Append(newline);
        var bytes = new UTF8Encoding(false).GetBytes(sb.ToString());

        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write,
                                      FileShare.ReadWrite | FileShare.Delete);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(true);
    }

    /// <summary>An ERROR event followed by a .NET exception and two frames.</summary>
    public static string[] ErrorWithTrace(int seconds, string message, string exception = "System.TimeoutException")
        =>
        [
            At(seconds, "ERROR", message, "Acme.Payments"),
            $"{exception}: The operation has timed out.",
            "   at Acme.Payments.Gateway.Charge(Order order) in C:\\src\\Gateway.cs:line 88",
            "   at Acme.Payments.Checkout.Run() in C:\\src\\Checkout.cs:line 41",
        ];
}
