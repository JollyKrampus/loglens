using LogLens.Core;
using LogLens.Models;
using LogLens.Services;

namespace LogLens.ViewModels;

/// <summary>Fired when a file tab ingests new lines, so the merged view and the alert service can react.</summary>
public sealed record LinesAppendedEventArgs(LogTab Tab, IReadOnlyList<LogLine> Lines, bool Rewound);

/// <summary>One tailed file.</summary>
public sealed class LogTab : LogPaneVm
{
    private readonly List<string> _pending = new();
    private readonly TimestampExtractor _clock = new();

    private LogTailer? _tailer;
    private long _nextNumber = 1;

    public LogSource Source { get; }

    /// <summary>Position within the view — used as a stable tie-break when merging.</summary>
    public int SourceIndex { get; set; }

    /// <summary>Colour for this file in the merged view's source column.</summary>
    public string SourceColor { get; set; } = "#9E9E9E";

    public event Action<LinesAppendedEventArgs>? LinesAppended;

    public LogTab(LogSource source, AppSettings settings, IUiThread ui) : base(settings, ui)
    {
        Source = source;

        Source.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LogSource.Name) or nameof(LogSource.Path)) Raise(nameof(Header));
            if (e.PropertyName == nameof(LogSource.Path)) Restart();
        };
        Settings.PropertyChanged += OnSettingsChanged;
    }

    public override string Header => Source.Name;
    public override string PathSpec => Source.Path;

    /// <summary>Resolved fresh each time, so a wildcard tab opens today's file, not yesterday's.</summary>
    public override string? ResolvedFilePath => PathResolver.Resolve(Source.Path);
    public override bool SupportsOpenInEditor => true;
    public override bool SupportsArchives => true;

    private bool _isPrimed;

    /// <summary>
    /// True once the first batch (even an empty one) has arrived — i.e. the initial
    /// tail read finished. Drives the startup "Opening logs… n/m" progress.
    /// </summary>
    public bool IsPrimed { get => _isPrimed; private set => Set(ref _isPrimed, value); }

    /// <summary>Which timestamp layout was detected, shown in the merged view's status.</summary>
    public string TimestampFormatName => _clock.FormatName;

    // ---- lifecycle --------------------------------------------------------------

    public void Start(RuleSet rules)
    {
        Rules = rules;
        Restart();
    }

    public void Restart()
    {
        _tailer?.Dispose();
        _tailer = null;

        _pending.Clear();
        _clock.Reset();
        ResetBuffer();
        _nextNumber = 1;
        IsPrimed = false;
        RaiseStats();

        if (string.IsNullOrWhiteSpace(Source.Path))
        {
            Status = "No file selected";
            IsPrimed = true;   // nothing to load counts as loaded
            return;
        }

        // Date-less layouts need a base date; the file's own write date beats today's.
        try
        {
            var resolved = PathResolver.Resolve(Source.Path);
            if (resolved is not null) _clock.SetBaseDate(System.IO.File.GetLastWriteTime(resolved));
        }
        catch { /* today is a fine fallback */ }

        _tailer = new LogTailer(Source.Path, Settings.InitialTailKb * 1024);
        _tailer.Batch += OnBatch;
        _tailer.StatusChanged += m => Ui.Post(() =>
        {
            Status = m;
            Raise(nameof(HasError));
            // A missing or unreadable file never produces a batch; for the startup
            // progress it still counts as "finished loading".
            if (m is not null) IsPrimed = true;
        });
        _tailer.QuietIntervalMs = QuietInterval();
        _tailer.Start(Settings.PollIntervalMs);
    }

    /// <summary>
    /// How often a file with nothing new is looked at: half the merge window, and
    /// never faster than the ordinary poll. Half, because the merged timeline holds
    /// lines for one window on the assumption that every source reports within it.
    /// </summary>
    private int QuietInterval()
        => Math.Max(Settings.PollIntervalMs, Math.Min(2000, Settings.MergeWindowMs / 2));

    public override void ReloadFromDisk() => _ = _tailer?.ReloadAsync();

    public override void ClearBuffer()
    {
        _pending.Clear();
        base.ClearBuffer();
    }

    private void OnSettingsChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettings.PollIntervalMs) or nameof(AppSettings.MergeWindowMs) && _tailer is not null)
            _tailer.QuietIntervalMs = QuietInterval();

        if (e.PropertyName == nameof(AppSettings.PollIntervalMs))
            _tailer?.SetInterval(Settings.PollIntervalMs);
        else if (e.PropertyName == nameof(AppSettings.MaxLines))
            TrimIfNeeded();
    }

    // ---- ingest -----------------------------------------------------------------

    private void OnBatch(TailBatch batch)
    {
        Ui.Post(() =>
        {
            IsPrimed = true;
            if (batch.Rewound)
            {
                _pending.Clear();
                _clock.Reset();
                ResetBuffer();
                _nextNumber = 1;
                LinesAppended?.Invoke(new LinesAppendedEventArgs(this, Array.Empty<LogLine>(), true));
            }

            if (Paused)
            {
                _pending.AddRange(batch.Lines);

                // Pause holds lines back, but a busy log left paused must not grow
                // the buffer without limit. Oldest go first, same as the ring buffer.
                int cap = Math.Max(1000, Settings.MaxLines);
                if (_pending.Count > cap) _pending.RemoveRange(0, _pending.Count - cap);

                RaiseStats();
                return;
            }

            Ingest(batch.Lines);
        });
    }

    protected override void FlushPending()
    {
        if (_pending.Count == 0) return;
        var copy = _pending.ToArray();
        _pending.Clear();
        Ingest(copy);
    }

    /// <summary>
    /// The file looks pipe-delimited (NLog/log4net) but the active rules still use
    /// loose keyword matching — the shell shows the message once as a nudge towards
    /// the anchored preset. Checked once, on the first batch big enough to judge.
    /// </summary>
    public event Action<string>? FormatHintDetected;
    private bool _formatHintChecked;

    private void Ingest(IReadOnlyList<string> texts)
    {
        if (texts.Count == 0) { RaiseStats(); return; }

        if (!_formatHintChecked && texts.Count >= 5)
        {
            _formatHintChecked = true;
            if (Rules.HasLooseSeverityRules && RuleSet.LooksPipeLevelled(texts))
                FormatHintDetected?.Invoke(
                    $"{Header} looks pipe-delimited — load the \"NLog / log4net\" preset "
                    + "under Tools ▸ Highlight rules to match the level field exactly");
        }

        // Let timestamp detection see the whole batch BEFORE classifying any of
        // it: on the big initial read this settles the verdict up front, so the
        // head of the buffer gets the same continuation semantics as the rest —
        // classification baked under warm-up rules is never revisited.
        foreach (var text in texts) _clock.ObserveForDetection(text);

        var built = new List<LogLine>(texts.Count);

        foreach (var text in texts)
        {
            // A line with no timestamp of its own (a stack frame, an exception header)
            // inherits the previous one, which is what keeps an exception block
            // together instead of scattering it across the merged timeline.
            var own = _clock.Read(text);
            var ts = own ?? _clock.Last;

            // The same signal drives severity: in a file whose lines carry
            // timestamps, a timestampless line is a continuation of the event above
            // it — loose severity keywords inside it ("STDOUT: ****Fatal error…"
            // under an |ERROR| entry) must not mint a fresh severity. Gated on the
            // SETTLED verdict, never the provisional guess: a warm-up line that
            // merely embeds a date in its message must not strip severity from a
            // file the verdict later calls timestampless — those files keep full
            // keyword matching everywhere.
            bool continuation = own is null && _clock.HasSettledFormat;
            var rule = Rules.Match(text, continuation);

            built.Add(new LogLine(_nextNumber++, text, rule, ts, Source.Name, SourceIndex, SourceColor,
                isContinuation: continuation));
        }

        AppendLines(built, out _);
        LinesAppended?.Invoke(new LinesAppendedEventArgs(this, built, false));

        // Every batch, not only the ones with errors in them: whether a line is
        // worth an alert is AlertPolicy's call, and it can say yes to a warning
        // (minimum severity lowered to Warn) or to a plain INFO line ("also alert
        // on this pattern"). Gating on newAlerts here made both settings work only
        // when an error happened to arrive in the same poll.
        AlertsDetected?.Invoke(this, built);
    }

    /// <summary>
    /// Raised with every ingested batch, for the notification service to judge.
    /// Not to be confused with <see cref="LogPaneVm.AlertCount"/>, the unread badge,
    /// which stays errors-and-fatals only.
    /// </summary>
    public event Action<LogTab, IReadOnlyList<LogLine>>? AlertsDetected;

    public override void Dispose()
    {
        Settings.PropertyChanged -= OnSettingsChanged;
        _tailer?.Dispose();
        _tailer = null;
        base.Dispose();
    }
}
