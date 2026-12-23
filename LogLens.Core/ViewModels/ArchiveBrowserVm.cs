using System.Collections.ObjectModel;
using System.Diagnostics;
using LogLens.Core;
using LogLens.Models;
using LogLens.Services;

namespace LogLens.ViewModels;

/// <summary>
/// The Archives window, minus the window: the list of one log's archived files,
/// and a search across all of them.
///
/// It lives in Core for the reason <see cref="LineFinder"/> does — the parts that
/// matter (what counts as an archive, plain versus regex, where the hit cap falls,
/// what the status line admits to) are the parts two shells would disagree on.
/// Each shell keeps a list, a text box and a results list.
///
/// Everything slow happens on a background thread and only when asked: listing the
/// folders when the window opens or Refresh is pressed, reading the files when
/// Search is pressed. Opening the app, tailing, and the merged timeline never touch
/// an archive. Hits come back in batches per file, so a long search is useful from
/// its first second and cancellable throughout.
/// </summary>
public sealed class ArchiveBrowserVm : ObservableObject, IDisposable
{
    /// <summary>
    /// Enough to see what is going on; beyond it the answer is "narrow the search",
    /// and a list of a million rows would only say that more slowly.
    /// </summary>
    public const int MaxHits = 5000;

    private readonly ViewVm _view;
    private readonly LogSource _source;
    private readonly IUiThread _ui;

    private CancellationTokenSource? _listing;
    private CancellationTokenSource? _search;

    private string _term = "";
    private bool _isRegex;
    private bool _matchCase;
    private bool _isSearching;
    private bool _isListing;
    private string _listStatus = "";
    private string _searchStatus = "";

    public ArchiveBrowserVm(ViewVm view, LogTab tab, IUiThread ui)
    {
        _view = view;
        _source = tab.Source;
        _ui = ui;
        Title = $"Archives — {tab.Header}";
    }

    public string Title { get; }

    /// <summary>The live log these are archives of, wildcards and all.</summary>
    public string LivePath => _source.Path;

    public ObservableCollection<ArchiveFile> Files { get; } = [];
    public BulkObservableCollection<ArchiveHit> Hits { get; } = new();

    /// <summary>Raised when the override is edited, so the shell marks the workspace dirty.</summary>
    public event Action? SourceChanged;

    /// <summary>
    /// The source's explicit archive location; blank is automatic. Stored on the
    /// source, so it is saved with the workspace and shared with it.
    /// </summary>
    public string ArchivePath
    {
        get => _source.ArchivePath;
        set
        {
            var v = (value ?? "").Trim();
            if (v == _source.ArchivePath) return;
            _source.ArchivePath = v;
            Raise(nameof(ArchivePath));
            SourceChanged?.Invoke();
            Refresh();
        }
    }

    public string Term { get => _term; set => Set(ref _term, value ?? ""); }
    public bool IsRegex { get => _isRegex; set => Set(ref _isRegex, value); }
    public bool MatchCase { get => _matchCase; set => Set(ref _matchCase, value); }

    public bool IsListing { get => _isListing; private set => Set(ref _isListing, value); }
    public bool IsSearching { get => _isSearching; private set => Set(ref _isSearching, value); }

    /// <summary>"12 files · 1.4 GB", or why there are none.</summary>
    public string ListStatus { get => _listStatus; private set => Set(ref _listStatus, value); }

    /// <summary>Progress while searching; the tally, and anything left out, after.</summary>
    public string SearchStatus { get => _searchStatus; private set => Set(ref _searchStatus, value); }

    // ---- listing ----------------------------------------------------------------

    public void Refresh()
    {
        _listing?.Cancel();
        var cts = _listing = new CancellationTokenSource();
        var live = _source.Path;
        var over = _source.ArchivePath;

        IsListing = true;
        ListStatus = "Looking for archives…";

        _ = Task.Run(() =>
        {
            var listing = ArchiveLocator.Find(live, over);
            _ui.Post(() =>
            {
                if (cts.IsCancellationRequested || !ReferenceEquals(_listing, cts)) return;
                IsListing = false;

                Files.Clear();
                foreach (var f in listing.Files) Files.Add(f);
                ListStatus = Describe(listing, over);
            });
        });
    }

    private static string Describe(ArchiveListing listing, string over)
    {
        if (listing.Error is not null) return listing.Error;

        var compressed = listing.Compressed > 0
            ? $" · {listing.Compressed:N0} compressed file(s) not listed — LogLens reads plain-text archives only"
            : "";

        if (listing.Files.Count == 0)
        {
            return (string.IsNullOrWhiteSpace(over)
                ? "No archives found beside this log or in its sub-folders. If they are kept elsewhere "
                  + "or named differently, set the archive location above."
                : "Nothing matches that archive location.") + compressed;
        }

        long bytes = 0;
        foreach (var f in listing.Files) bytes += f.Length;

        return $"{listing.Files.Count:N0} file(s) · {ArchiveLocator.FormatSize(bytes)}"
            + (listing.Truncated ? $" · only the newest {ArchiveLocator.MaxFiles:N0} are listed" : "")
            + compressed;
    }

    // ---- search -----------------------------------------------------------------

    /// <summary>
    /// Searches <paramref name="only"/> if given (the list's selection), otherwise
    /// every listed file, newest first.
    /// </summary>
    public void Search(IReadOnlyList<ArchiveFile>? only = null)
    {
        CancelSearch();
        Hits.ReplaceAll([]);

        var matcher = ArchiveReader.BuildMatcher(Term, IsRegex, MatchCase, out var error);
        if (matcher is null)
        {
            SearchStatus = error ?? "Type something to search for.";
            return;
        }

        var files = (only is { Count: > 0 } ? only : Files).ToArray();
        if (files.Length == 0)
        {
            SearchStatus = "There are no archives to search.";
            return;
        }

        var cts = _search = new CancellationTokenSource();
        var ct = cts.Token;
        IsSearching = true;
        SearchStatus = $"Searching {files.Length:N0} file(s)…";

        _ = Task.Run(() =>
        {
            var clock = Stopwatch.StartNew();
            int total = 0, unreadable = 0, done = 0;
            long bytes = 0;
            bool capped = false, cancelled = false;

            try
            {
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();

                    var hits = new List<ArchiveHit>();
                    try
                    {
                        if (!ArchiveReader.SearchFile(file, matcher, MaxHits - total, hits, ct)) capped = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        // Rolled away or locked mid-search: count it and carry on. One
                        // bad file must not cost the hits from the other forty.
                        unreadable++;
                    }

                    total += hits.Count;
                    bytes += file.Length;
                    done++;

                    int doneNow = done, totalNow = total;
                    _ui.Post(() =>
                    {
                        if (ct.IsCancellationRequested) return;
                        if (hits.Count > 0) Hits.AddRange(hits);
                        SearchStatus = $"Searching… {doneNow:N0} of {files.Length:N0} files · {totalNow:N0} hit(s)";
                    });

                    if (capped) break;
                }
            }
            catch (OperationCanceledException) { cancelled = true; }

            _ui.Post(() =>
            {
                // Cancel() already said so, and a newer search owns the status now.
                if (!ReferenceEquals(_search, cts)) return;
                _search = null;
                IsSearching = false;
                if (cancelled) return;

                var s = total == 0
                    ? $"No matches in {done:N0} file(s)"
                    : $"{total:N0} hit(s) in {done:N0} file(s)";
                s += $" · {ArchiveLocator.FormatSize(bytes)} read in {clock.Elapsed.TotalSeconds:0.0} s";

                if (capped)
                    s += $" · stopped at the first {MaxHits:N0} hits — narrow the search, or select fewer files";
                if (unreadable > 0)
                    s += $" · {unreadable:N0} file(s) could not be read";

                SearchStatus = s;
            });
        });
    }

    public void CancelSearch()
    {
        if (_search is null) return;
        _search.Cancel();
        _search = null;
        IsSearching = false;
        SearchStatus = $"Cancelled · {Hits.Count:N0} hit(s) so far";
    }

    // ---- opening ----------------------------------------------------------------

    public void Open(ArchiveFile file) => _view.OpenArchive(file.Path);

    public void Open(ArchiveHit hit) => _view.OpenArchive(hit.File.Path, hit.LineNumber);

    public void Dispose()
    {
        _listing?.Cancel();
        _search?.Cancel();
        _listing = _search = null;
    }
}
