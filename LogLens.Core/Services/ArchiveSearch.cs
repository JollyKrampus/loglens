using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LogLens.Services;

/// <summary>A matching line in an archived file. The number is 1-based, as read.</summary>
public sealed record ArchiveHit(ArchiveFile File, long LineNumber, string Text)
{
    public string FileName => File.Name;
}

/// <summary>A slice of a file: the lines, and where the slice sits in the whole.</summary>
/// <param name="FirstNumber">Line number of <c>Lines[0]</c>; 1 when the slice is empty.</param>
/// <param name="TotalLines">Lines in the whole file, or null when reading stopped early.</param>
public sealed record ArchiveWindow(IReadOnlyList<string> Lines, long FirstNumber, long? TotalLines);

/// <summary>
/// Reads archived log files — whole, and from disk, which is exactly what the live
/// tailer refuses to do.
///
/// A live tab reads the last 2 MB and keeps 200k lines, and that cap is what keeps
/// the app light. Archives are different in the one way that matters: nobody is
/// appending to them. So they are streamed straight through — never loaded, never
/// indexed — and only what was asked for is kept: the hits of a search, or one
/// window of lines for a tab. Memory is bounded by the answer, not by the file.
///
/// Every reader here goes through <see cref="ReadLines"/>, so the line numbers a
/// search reports are the line numbers a tab shows. Two hand-rolled splitters
/// would disagree about a bare <c>\r</c> eventually, and "open at this hit" would
/// land a line off.
///
/// Opened with <c>FileShare.ReadWrite | Delete</c> like the tailer: an "archive"
/// may still be the logger's to rename, and a file being rolled as we read it must
/// not make the logger fail.
/// </summary>
public static class ArchiveReader
{
    /// <summary>A minified-JSON line can be megabytes; a results list has no use for that.</summary>
    public const int MaxHitTextLength = 2000;

    public static IEnumerable<string> ReadLines(string path)
    {
        using var fs = new FileStream(
            path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1 << 16, FileOptions.SequentialScan);

        // BOM-detecting, UTF-8 otherwise — the same choice the tailer makes.
        using var reader = new StreamReader(fs, new UTF8Encoding(false),
            detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16);

        // Clipped like a live line (LogTailer.MaxLineChars): an archive tab keeps what
        // it is given and hands it to the same list to draw. The line is still read
        // whole first, so this bounds what is kept, not the read itself; a search
        // term that only occurs past the cut is not found.
        while (reader.ReadLine() is { } line) yield return LogTailer.Clip(line);
    }

    /// <summary>
    /// Compiles a search term the way find-in-tab and the Show/Hide filters do:
    /// plain text unless asked, a bad pattern reported instead of thrown, and a
    /// pathological one timing out into "no match" on that line.
    /// </summary>
    public static Func<string, bool>? BuildMatcher(string? term, bool isRegex, bool matchCase, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(term)) return null;

        if (!isRegex)
        {
            var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return line => line.Contains(term, cmp);
        }

        Regex rx;
        try
        {
            // Compiled: this pattern is about to meet every line of every archive.
            var opts = RegexOptions.CultureInvariant | RegexOptions.Compiled;
            if (!matchCase) opts |= RegexOptions.IgnoreCase;
            rx = new Regex(term, opts, TimeSpan.FromMilliseconds(100));
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }

        return line =>
        {
            try { return rx.IsMatch(line); }
            catch (RegexMatchTimeoutException) { return false; }
        };
    }

    /// <summary>
    /// Appends up to <paramref name="room"/> hits from one file. Returns false when
    /// it stopped because the room ran out, i.e. the file may hold more.
    /// </summary>
    public static bool SearchFile(ArchiveFile file, Func<string, bool> matches, int room,
                                  List<ArchiveHit> into, CancellationToken ct)
    {
        long number = 0;
        foreach (var line in ReadLines(file.Path))
        {
            number++;
            // Checked every 4096 lines: often enough that Cancel feels instant,
            // rarely enough to cost nothing.
            if ((number & 0xFFF) == 0) ct.ThrowIfCancellationRequested();

            if (!matches(line)) continue;
            if (room-- <= 0) return false;

            into.Add(new ArchiveHit(file, number,
                line.Length > MaxHitTextLength ? line[..MaxHitTextLength] + "…" : line));
        }
        return true;
    }

    /// <summary>
    /// Reads at most <paramref name="capacity"/> lines: the end of the file when
    /// <paramref name="aroundLine"/> is null, otherwise a window with that line in
    /// the middle. The tail has to read the whole file to know where the end is, so
    /// it also learns the total; a window stops as soon as it is full.
    /// </summary>
    public static ArchiveWindow ReadWindow(string path, long? aroundLine, int capacity, CancellationToken ct)
    {
        capacity = Math.Max(1, capacity);
        long number = 0;

        if (aroundLine is { } target)
        {
            long first = Math.Max(1, target - capacity / 2);
            var lines = new List<string>(Math.Min(capacity, 4096));

            foreach (var line in ReadLines(path))
            {
                number++;
                if ((number & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
                if (number < first) continue;

                lines.Add(line);
                if (lines.Count >= capacity) return new ArchiveWindow(lines, first, null);
            }

            // The file ended inside the window, so the count is exact after all. A
            // target past the end leaves nothing here — fall through to the tail,
            // which is more use than an empty tab.
            if (lines.Count > 0) return new ArchiveWindow(lines, first, number);
            number = 0;
        }

        // Tail: a ring of the last `capacity` lines.
        var ring = new string[capacity];
        foreach (var line in ReadLines(path))
        {
            ring[number % capacity] = line;
            number++;
            if ((number & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
        }

        int kept = (int)Math.Min(number, capacity);
        var tail = new string[kept];
        long start = number - kept;
        for (int i = 0; i < kept; i++) tail[i] = ring[(start + i) % capacity];

        return new ArchiveWindow(tail, start + 1, number);
    }
}
