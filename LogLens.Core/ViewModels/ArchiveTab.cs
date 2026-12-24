using LogLens.Core;
using LogLens.Models;
using LogLens.Services;

namespace LogLens.ViewModels;

/// <summary>
/// One archived file, opened to read. Not tailed.
///
/// It is a pane like any other — chips, Show/Hide, find, copy, editor all work —
/// but deliberately NOT a <see cref="LogTab"/>, because everything that hangs off a
/// LogTab is about a log that is happening now: the sidebar badge, alerts, the
/// issue database, the merged timeline, the saved source list. Last month's errors
/// must not ring the bell, recount as new occurrences of an issue, or be written
/// into the workspace your teammates open. So an archive tab lives in the view's
/// tab strip and nowhere else, and is gone when the app closes.
///
/// It shows one window of the file, at most <see cref="AppSettings.MaxLines"/>
/// lines: the end by default, or the lines around a search hit. The file is read
/// once, on a background thread, each time the window moves; the rest of a large
/// archive is reached by searching it, not by loading it.
/// </summary>
public sealed class ArchiveTab : LogPaneVm
{
    private readonly string _path;
    private CancellationTokenSource? _load;
    private long? _around;
    private long _firstNumber = 1;
    private long? _totalLines;
    private bool _isLoading;

    public ArchiveTab(string path, AppSettings settings, IUiThread ui) : base(settings, ui)
    {
        _path = path;
    }

    /// <summary>The archive's full path — what identifies this tab within a view.</summary>
    public string FilePath => _path;

    public override string Header => System.IO.Path.GetFileName(_path) + " (archive)";
    public override string PathSpec => _path;
    public override string? ResolvedFilePath => _path;
    public override bool SupportsOpenInEditor => true;
    public override bool IsArchive => true;

    /// <summary>Set by the view; the shell shows it however it likes.</summary>
    public Action<string>? NotifyUser;

    public bool IsLoading { get => _isLoading; private set => Set(ref _isLoading, value); }

    /// <summary>
    /// Says which part of the file is on screen whenever it is not all of it — a
    /// capped view that looked complete would send people hunting for lines that
    /// were never loaded.
    /// </summary>
    public override string CountsSummary
    {
        get
        {
            if (IsLoading) return "Reading archive…";
            var s = base.CountsSummary;
            if (TotalLines == 0) return s;

            long last = _firstNumber + TotalLines - 1;
            if (_totalLines is { } total)
                return total > TotalLines
                    ? $"{s} · lines {_firstNumber:N0}–{last:N0} of {total:N0} — search the archives to reach the rest"
                    : s;

            return $"{s} · lines {_firstNumber:N0}–{last:N0} — search the archives to reach the rest";
        }
    }

    public void Start(RuleSet rules, long? aroundLine = null)
    {
        Rules = rules;
        Load(aroundLine);
    }

    /// <summary>
    /// Brings <paramref name="lineNumber"/> on screen: a scroll when the window
    /// already holds it, a re-read around it when it does not.
    /// </summary>
    public void ShowLine(long lineNumber)
    {
        if (!IsLoading && lineNumber >= _firstNumber && lineNumber < _firstNumber + TotalLines)
        {
            Reveal(lineNumber);
            return;
        }
        Load(lineNumber);
    }

    public override void ReloadFromDisk() => Load(_around);

    /// <summary>Nothing arrives while paused, because nothing arrives at all.</summary>
    public override bool Paused { get => false; set { } }

    private void Load(long? aroundLine)
    {
        _load?.Cancel();
        var cts = _load = new CancellationTokenSource();
        var ct = cts.Token;

        _around = aroundLine;
        ResetBuffer();
        _firstNumber = 1;
        _totalLines = null;
        Status = null;
        Raise(nameof(HasError));
        IsLoading = true;
        RaiseStats();

        int capacity = Settings.MaxLines;

        _ = Task.Run(() =>
        {
            ArchiveWindow? window = null;
            string? error = null;
            DateTime? written = null;

            try
            {
                // Date-less layouts need a base date; the archive's own write date
                // is the day it was rolled, which beats today by weeks.
                try { written = System.IO.File.GetLastWriteTime(_path); } catch { }
                window = ArchiveReader.ReadWindow(_path, aroundLine, capacity, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (System.IO.FileNotFoundException) { error = "File not found"; }
            catch (System.IO.DirectoryNotFoundException) { error = "Folder not found"; }
            catch (UnauthorizedAccessException) { error = "Access denied"; }
            catch (Exception ex) { error = ex.Message; }

            Ui.Post(() =>
            {
                // A newer load (or Dispose) superseded this one while it read.
                if (ct.IsCancellationRequested || !ReferenceEquals(_load, cts)) return;

                IsLoading = false;
                if (window is null)
                {
                    Status = error;
                    Raise(nameof(HasError));
                    RaiseStats();
                    return;
                }

                Ingest(window, written);
                if (aroundLine is { } target) Reveal(target);
            });
        });
    }

    /// <summary>
    /// Classifies on the UI thread, like every other pane: a rule whose regex fails
    /// to compile raises a change notification the rules dialog is bound to.
    /// Reading the file is the slow part, and that already happened off-thread.
    /// </summary>
    private void Ingest(ArchiveWindow window, DateTime? written)
    {
        _firstNumber = window.FirstNumber;
        _totalLines = window.TotalLines;

        var clock = new TimestampExtractor();
        if (written is { } w) clock.SetBaseDate(w);

        // Same order as LogTab.Ingest, for the same reason: detection sees the whole
        // batch before any of it is classified, so the head of the window gets the
        // settled continuation verdict rather than the warm-up guess.
        foreach (var text in window.Lines) clock.ObserveForDetection(text);

        var name = System.IO.Path.GetFileName(_path);
        var built = new List<LogLine>(window.Lines.Count);
        long number = window.FirstNumber;

        foreach (var text in window.Lines)
        {
            var own = clock.Read(text);
            bool continuation = own is null && clock.HasSettledFormat;
            built.Add(new LogLine(number++, text, Rules.Match(text, continuation), own ?? clock.Last, name,
                isContinuation: continuation));
        }

        // A window opened on a hit starts where the hit is, not at the bottom.
        if (_around is not null) FollowTail = false;

        AppendLines(built, out _);

        // AppendLines counts errors seen while the tab was not in front as unread
        // alerts. In an archive they are history, not news.
        AlertCount = 0;
        RaiseStats();
    }

    private void Reveal(long lineNumber)
    {
        // Posted, not called: when the tab was created a moment ago the pane has
        // not bound to it yet, and a reveal with no list behind it is lost.
        Ui.Post(() =>
        {
            if (RevealLineByNumber(lineNumber) == RevealOutcome.HiddenByFilters)
                NotifyUser?.Invoke(
                    $"Line {lineNumber:N0} is in this tab, but currently hidden by its filters — "
                    + "clear the Show/Hide filters or severity chips to see it.");
        });
    }

    public override void Dispose()
    {
        _load?.Cancel();
        _load = null;
        base.Dispose();
    }
}
