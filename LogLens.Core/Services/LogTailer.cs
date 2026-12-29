using System.Buffers;
using System.IO;
using System.Text;

namespace LogLens.Services;

public sealed record TailBatch(IReadOnlyList<string> Lines, bool Rewound, string ResolvedPath);

/// <summary>
/// Polls one file and raises new lines as they are appended.
///
/// Deliberate design choices:
///  - Opens with FileShare.ReadWrite | Delete so we never block the writing process.
///    Without Delete, a rotating logger fails to rename its own file while we watch it.
///  - Polls instead of using FileSystemWatcher: watcher events are unreliable on SMB
///    shares and on files written with buffered handles, which is exactly where prod
///    logs live. A length check every 250 ms is cheap and never misses.
///  - Keeps a stateful Decoder so a multi-byte character split across two reads
///    doesn't turn into garbage.
///  - Holds back a trailing partial line until its newline arrives, so you never see
///    a half-written line flicker and then change.
///  - Keeps at most <see cref="MaxLineChars"/> of any one line. The held-back partial
///    line used to grow for as long as no newline came, so a file that never writes
///    one (a binary file, a single-line JSON dump that keeps growing) took memory
///    without limit; and a line of many megabytes was handed whole to the list to
///    measure and draw. Both could take a machine down.
///  - Costs little while nothing happens. A workspace can hold a hundred files, and
///    each poll is a file open - on a share, a round trip, and on a work machine one
///    more thing for the virus scanner to look at. So a file that has been quiet for
///    <see cref="QuietAfterMs"/> is looked at every <see cref="QuietIntervalMs"/>
///    instead of every tick, a wildcard's folder is listed at most once every
///    <see cref="WildcardRelistMs"/>, tailers do not all fire on the same tick, and
///    the read buffers are pooled (each is big enough to land on the large object
///    heap, and one pair per poll per busy file was a steady stream of that).
///    What it does NOT do is ask the folder for the file's size before opening it:
///    for a file the logger keeps open, Windows reports a stale size until the
///    handle closes, and the tail would simply stop.
/// </summary>
public sealed class LogTailer : IDisposable
{
    private readonly string _pathSpec;
    private readonly int _initialTailBytes;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private Timer? _timer;

    private string? _resolvedPath;
    private long _position;
    private Decoder? _decoder;
    private Encoding _encoding = new UTF8Encoding(false);
    private readonly StringBuilder _partial = new();
    private long _dropped;   // characters of the current line past MaxLineChars
    private bool _pendingCr;
    private bool _primed;
    private string? _lastError;
    private long _lastActivity = Environment.TickCount64;
    private long _lastLook;
    private long _lastListed;

    public event Action<TailBatch>? Batch;
    public event Action<string?>? StatusChanged;

    public string PathSpec => _pathSpec;
    public string? ResolvedPath => _resolvedPath;
    public string? LastError => _lastError;

    /// <summary>
    /// The most characters kept of one line; the rest is counted and dropped, and the
    /// line says so at its end (<see cref="TruncationNote"/>). Generous on purpose - a
    /// minified-JSON line of tens of thousands of characters is ordinary and must
    /// arrive whole - but it is a ceiling, where before there was none.
    /// </summary>
    public const int MaxLineChars = 100_000;

    /// <summary>What a cut line ends with, so nobody mistakes it for the whole line.</summary>
    public static string TruncationNote(long dropped)
        => $" … [LogLens cut this line: {dropped:N0} more characters not shown]";

    /// <summary>The same cap for a line that was read whole by something else (archives).</summary>
    public static string Clip(string line)
        => line.Length <= MaxLineChars
            ? line
            : string.Concat(line.AsSpan(0, MaxLineChars), TruncationNote(line.Length - MaxLineChars));

    /// <summary>A file with nothing new for this long is polled at the quiet rate.</summary>
    public int QuietAfterMs { get; set; } = 10_000;

    /// <summary>
    /// How often a quiet file is looked at; 0 means every tick. Set by the tab to half
    /// the merge window: the merged timeline assumes every source delivers within the
    /// window, and a quiet file that wakes up later than that forces a full re-sort.
    /// </summary>
    public int QuietIntervalMs { get; set; }

    /// <summary>
    /// A wildcard's folder is listed again at most this often. Listing on every tick
    /// was a whole directory read four times a second per wildcard tab; on a share
    /// holding months of logs that is most of what LogLens did. A roll to a new file
    /// is therefore noticed up to a second late.
    /// </summary>
    public const int WildcardRelistMs = 1000;

    /// <summary>
    /// The most lines handed over at once. The rest of a big read follows on the next
    /// tick, so a tab trims as it goes and never holds a whole large file's lines at
    /// the same moment (the limit used to be 500,000).
    /// </summary>
    public const int MaxBatchLines = 50_000;

    public LogTailer(string pathSpec, int initialTailBytes)
    {
        _pathSpec = pathSpec;
        _initialTailBytes = initialTailBytes;
    }

    public void Start(int pollMs)
    {
        // Not all at once: a workspace's files would otherwise be opened, and their
        // first two megabytes read, on the same tick.
        _timer = new Timer(_ => _ = PollAsync(), null, Random.Shared.Next(0, Math.Clamp(pollMs, 1, 500)), pollMs);
    }

    public void SetInterval(int pollMs) => _timer?.Change(0, pollMs);

    /// <summary>Re-read the file from the beginning (or from the initial tail window).</summary>
    public async Task ReloadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _primed = false;
            _position = 0;
            _decoder = null;
            _partial.Clear();
            _dropped = 0;
            _pendingCr = false;
            _resolvedPath = null;
            _lastListed = 0;
            _lastActivity = Environment.TickCount64;
        }
        finally { _gate.Release(); }

        await PollAsync();
    }

    private async Task PollAsync()
    {
        if (_cts.IsCancellationRequested) return;
        if (!await _gate.WaitAsync(0)) return;   // a slow read is still running; skip this tick

        byte[]? buffer = null;
        char[]? chars = null;

        try
        {
            long now = Environment.TickCount64;
            if (QuietIntervalMs > 0 && now - _lastActivity > QuietAfterMs && now - _lastLook < QuietIntervalMs)
                return;
            _lastLook = now;

            string? path;
            // File.Exists: the file a wildcard resolved to can be renamed away between
            // listings, and that must read as a roll, not flash "File not found".
            if (_resolvedPath is not null && PathResolver.IsWildcard(_pathSpec)
                && now - _lastListed < WildcardRelistMs && File.Exists(_resolvedPath))
            {
                path = _resolvedPath;
            }
            else
            {
                path = PathResolver.Resolve(_pathSpec);
                _lastListed = now;
            }

            if (path is null)
            {
                SetError($"No file matches {_pathSpec}");
                return;
            }

            bool rewound = false;

            // Wildcard rolled onto a different file, or the file was recreated.
            if (!string.Equals(path, _resolvedPath, StringComparison.OrdinalIgnoreCase))
            {
                _resolvedPath = path;
                _position = 0;
                _decoder = null;
                _partial.Clear();
                _dropped = 0;
                _pendingCr = false;
                _primed = false;
                rewound = true;
            }

            await using var fs = new FileStream(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1 << 16, useAsync: true);

            long length = fs.Length;

            // Truncated in place (log rotated by overwrite, or someone cleared it).
            // _primed must be cleared too: the decoder is discarded here, and only the
            // priming block below recreates it. Leaving _primed set skipped that block
            // and the next read dereferenced a null decoder.
            if (length < _position)
            {
                _position = 0;
                _decoder = null;
                _partial.Clear();
                _dropped = 0;
                _pendingCr = false;
                _primed = false;
                rewound = true;
            }

            bool skipFirstPartialLine = false;

            if (!_primed)
            {
                _primed = true;
                _encoding = await DetectEncodingAsync(fs);
                _decoder = _encoding.GetDecoder();

                if (_initialTailBytes > 0 && length > _initialTailBytes)
                {
                    _position = length - _initialTailBytes;
                    // We almost certainly landed mid-line; drop that fragment.
                    skipFirstPartialLine = true;
                }
                else
                {
                    _position = PreambleLength(_encoding, fs);
                }
                rewound = true;
            }

            if (length == _position)
            {
                SetError(null);
                if (rewound) Batch?.Invoke(new TailBatch(Array.Empty<string>(), true, path));
                return;
            }

            fs.Seek(_position, SeekOrigin.Begin);

            const int chunk = 1 << 16;
            var lines = new List<string>();
            buffer = ArrayPool<byte>.Shared.Rent(chunk);
            chars = ArrayPool<char>.Shared.Rent(_encoding.GetMaxCharCount(chunk));
            long remaining = length - _position;
            _lastActivity = now;

            while (remaining > 0)
            {
                int want = (int)Math.Min(chunk, remaining);
                int read = await fs.ReadAsync(buffer.AsMemory(0, want), _cts.Token);
                if (read <= 0) break;
                remaining -= read;

                int charCount = _decoder!.GetChars(buffer, 0, read, chars, 0);
                Consume(chars.AsSpan(0, charCount), lines);

                // The rest comes on the next tick (see MaxBatchLines).
                if (lines.Count > MaxBatchLines) break;
            }

            _position = fs.Position;

            if (skipFirstPartialLine && lines.Count > 0) lines.RemoveAt(0);

            SetError(null);

            if (lines.Count > 0 || rewound)
                Batch?.Invoke(new TailBatch(lines, rewound, path));
        }
        catch (OperationCanceledException) { }
        catch (FileNotFoundException) { _lastListed = 0; SetError("File not found"); }
        catch (DirectoryNotFoundException) { _lastListed = 0; SetError("Folder not found"); }
        catch (IOException ex) { SetError(ex.Message); }
        catch (UnauthorizedAccessException) { SetError("Access denied"); }
        catch (Exception ex) { SetError(ex.Message); }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
            if (chars is not null) ArrayPool<char>.Shared.Return(chars);
            _gate.Release();
        }
    }

    /// <summary>Split on \n, tolerate \r\n and bare \r, buffer the tail fragment.</summary>
    private void Consume(ReadOnlySpan<char> span, List<string> into)
    {
        int start = 0;

        // A \r\n pair can straddle two reads. Without this the trailing \n opens the
        // next chunk and is emitted as an empty line, which happens on any CRLF file
        // larger than the 64 KB read buffer.
        if (_pendingCr)
        {
            _pendingCr = false;
            if (span.Length > 0 && span[0] == '\n') start = 1;
        }

        for (int i = start; i < span.Length; i++)
        {
            char c = span[i];
            if (c != '\n' && c != '\r') continue;

            Hold(span[start..i]);
            if (_dropped > 0) _partial.Append(TruncationNote(_dropped));
            into.Add(_partial.ToString());
            _partial.Clear();
            _dropped = 0;

            // Treat \r\n as one break, remembering a \r that ends the chunk.
            if (c == '\r')
            {
                if (i + 1 < span.Length)
                {
                    if (span[i + 1] == '\n') i++;
                }
                else
                {
                    _pendingCr = true;
                }
            }

            start = i + 1;
        }

        if (start < span.Length) Hold(span[start..]);
    }

    /// <summary>
    /// Adds to the line being assembled, up to <see cref="MaxLineChars"/>. Past that
    /// the characters are only counted - this is what keeps a line with no end from
    /// growing in memory for as long as the file does.
    /// </summary>
    private void Hold(ReadOnlySpan<char> chars)
    {
        int room = MaxLineChars - _partial.Length;
        if (room >= chars.Length) { _partial.Append(chars); return; }
        if (room > 0) _partial.Append(chars[..room]);
        _dropped += chars.Length - Math.Max(room, 0);
    }

    private static async Task<Encoding> DetectEncodingAsync(FileStream fs)
    {
        long saved = fs.Position;
        try
        {
            fs.Seek(0, SeekOrigin.Begin);
            var bom = new byte[4];
            int n = await fs.ReadAsync(bom.AsMemory(0, 4));

            if (n >= 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF) return new UTF8Encoding(true);
            if (n >= 4 && bom[0] == 0xFF && bom[1] == 0xFE && bom[2] == 0 && bom[3] == 0) return new UTF32Encoding(false, true);
            if (n >= 4 && bom[0] == 0 && bom[1] == 0 && bom[2] == 0xFE && bom[3] == 0xFF) return new UTF32Encoding(true, true);
            if (n >= 2 && bom[0] == 0xFF && bom[1] == 0xFE) return new UnicodeEncoding(false, true);
            if (n >= 2 && bom[0] == 0xFE && bom[1] == 0xFF) return new UnicodeEncoding(true, true);

            // No BOM: UTF-8 is the safe default and degrades gracefully on ASCII.
            return new UTF8Encoding(false);
        }
        finally { fs.Seek(saved, SeekOrigin.Begin); }
    }

    private static long PreambleLength(Encoding enc, FileStream fs)
    {
        var pre = enc.GetPreamble();
        if (pre.Length == 0 || fs.Length < pre.Length) return 0;

        long saved = fs.Position;
        try
        {
            fs.Seek(0, SeekOrigin.Begin);
            var head = new byte[pre.Length];
            if (fs.Read(head, 0, head.Length) != head.Length) return 0;
            return head.SequenceEqual(pre) ? pre.Length : 0;
        }
        finally { fs.Seek(saved, SeekOrigin.Begin); }
    }

    private void SetError(string? message)
    {
        if (_lastError == message) return;
        _lastError = message;
        StatusChanged?.Invoke(message);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _timer?.Dispose();
        _timer = null;
    }
}
