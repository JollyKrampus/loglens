using System.IO;

namespace LogLens.Services;

/// <summary>One archived log file, as listed. Sizes and dates are a snapshot.</summary>
public sealed record ArchiveFile(string Path, string Name, string Folder, long Length, DateTime LastWriteTime)
{
    /// <summary>"12.4 MB" — for the list, where a byte count is noise.</summary>
    public string SizeText => ArchiveLocator.FormatSize(Length);
}

/// <summary>
/// What a look for archives found. <see cref="Compressed"/> counts files that
/// matched but were left out because LogLens reads plain text only — reported so
/// an empty list beside a folder full of .zip files explains itself.
/// </summary>
public sealed record ArchiveListing(
    IReadOnlyList<ArchiveFile> Files, int Compressed, bool Truncated, string? Error)
{
    public static readonly ArchiveListing Empty = new([], 0, false, null);
}

/// <summary>
/// Finds the rolled-over files that belong to a live log.
///
/// A logger's archive naming is configuration, not convention — NLog alone can
/// produce <c>archive/app.2026-08-14.log</c>, <c>app.1.log</c> beside the live file,
/// or <c>archive/2026-08/app.log</c> — and LogLens never reads NLog.config. So this
/// works from the one thing every layout shares: an archive keeps the live file's
/// base name. Automatic discovery looks
///
///  - in the live file's own folder, for names that extend the base name with a
///    number (a date or a sequence);
///  - for a wildcard tab, at every other match of the wildcard — yesterday's
///    <c>app-20260813.log</c> is the archive of today's;
///  - in sub-folders, two levels down, for the base name alone or numbered.
///
/// See <see cref="IsArchiveName"/> for exactly what counts, and why it is strict.
///
/// When that guesses wrong, an explicit pattern on the source overrides it entirely.
///
/// Nothing here runs unless the user asks for archives: listing a folder on an SMB
/// share is slow, and the live tail must never wait on it.
/// </summary>
public static class ArchiveLocator
{
    /// <summary>A runaway folder must not turn the list into a memory problem.</summary>
    public const int MaxFiles = 2000;

    private const int MaxDepth = 2;

    private static readonly string[] CompressedExtensions =
        [".zip", ".gz", ".7z", ".bz2", ".xz", ".rar", ".zst", ".tgz"];

    private static readonly StringComparison PathCmp =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <param name="liveSpec">The tab's path, wildcards and all.</param>
    /// <param name="overrideSpec">
    /// Blank for automatic. Otherwise a folder, or a path whose file name may contain
    /// * or ?. A relative value is taken from the live log's folder, so
    /// <c>archive\app.*.log</c> survives the workspace being shared between machines
    /// that keep their logs in different places.
    /// </param>
    public static ArchiveListing Find(string liveSpec, string? overrideSpec = null)
    {
        if (string.IsNullOrWhiteSpace(liveSpec)) return ArchiveListing.Empty;

        try
        {
            var liveDir = Path.GetDirectoryName(liveSpec);
            if (string.IsNullOrEmpty(liveDir)) return ArchiveListing.Empty;

            // The file being tailed right now is never its own archive.
            var live = PathResolver.Resolve(liveSpec);

            var found = new Dictionary<string, ArchiveFile>(
                PathCmp == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            int compressed = 0;
            bool truncated = false;

            void Consider(FileInfo f)
            {
                if (live is not null && string.Equals(f.FullName, live, PathCmp)) return;
                if (IsCompressed(f.Name)) { compressed++; return; }
                if (found.Count >= MaxFiles) { truncated = true; return; }
                found[f.FullName] = new ArchiveFile(
                    f.FullName, f.Name, f.DirectoryName ?? "", f.Length, f.LastWriteTime);
            }

            if (!string.IsNullOrWhiteSpace(overrideSpec))
            {
                var spec = overrideSpec.Trim();
                if (!Path.IsPathRooted(spec)) spec = Path.Combine(liveDir, spec);

                string dir, pattern;
                if (!PathResolver.IsWildcard(spec) && Directory.Exists(spec)) { dir = spec; pattern = "*"; }
                else
                {
                    dir = Path.GetDirectoryName(spec) ?? "";
                    pattern = Path.GetFileName(spec);
                }

                if (dir.Length == 0 || pattern.Length == 0 || !Directory.Exists(dir))
                    return new ArchiveListing([], 0, false, $"No folder at {(dir.Length == 0 ? spec : dir)}");

                foreach (var f in new DirectoryInfo(dir).EnumerateFiles(pattern, SearchOption.TopDirectoryOnly))
                    Consider(f);
            }
            else
            {
                if (!Directory.Exists(liveDir))
                    return new ArchiveListing([], 0, false, $"No folder at {liveDir}");

                var name = Path.GetFileName(liveSpec);
                bool wildcard = PathResolver.IsWildcard(name);
                var stem = BaseName(name);
                var ext = Path.GetExtension(name);
                var root = new DirectoryInfo(liveDir);

                foreach (var f in root.EnumerateFiles(wildcard ? name : "*", SearchOption.TopDirectoryOnly))
                {
                    // Beside the live file a digit is required as well: an exact
                    // name match there IS the live file.
                    if (wildcard || IsArchiveName(WithoutCompression(f.Name), stem, ext, requireDigit: true)) Consider(f);
                }

                foreach (var f in FilesBelow(root, MaxDepth))
                {
                    if (stem.Length == 0
                            ? string.Equals(f.Extension, ext, StringComparison.OrdinalIgnoreCase)
                            : IsArchiveName(WithoutCompression(f.Name), stem, ext, requireDigit: false))
                        Consider(f);
                }
            }

            var files = found.Values.ToList();
            files.Sort(static (a, b) =>
            {
                int c = b.LastWriteTime.CompareTo(a.LastWriteTime);   // newest first
                return c != 0 ? c : string.CompareOrdinal(a.Path, b.Path);
            });
            return new ArchiveListing(files, compressed, truncated, null);
        }
        catch (Exception ex)
        {
            // An unreachable share or a denied folder is a message, not a crash.
            return new ArchiveListing([], 0, false, ex.Message);
        }
    }

    /// <summary>
    /// The part of a log's file name its archives keep: <c>app.log</c> → <c>app</c>,
    /// <c>service-*.log</c> → <c>service</c>, <c>*.log</c> → nothing.
    /// </summary>
    public static string BaseName(string fileNameOrPattern)
    {
        int wild = fileNameOrPattern.IndexOfAny(['*', '?']);
        var stem = wild >= 0
            ? fileNameOrPattern[..wild]
            : Path.GetFileNameWithoutExtension(fileNameOrPattern);
        return stem.TrimEnd('.', '-', '_', ' ');
    }

    /// <summary>
    /// Whether <paramref name="name"/> reads as an archive of the log called
    /// <paramref name="stem"/>: the base name, then nothing but digits and
    /// punctuation once the live extension is set aside. So <c>app.1.log</c>,
    /// <c>app_2026-08-14.log</c>, <c>app.log.3</c> and a plain <c>app.log</c> in an
    /// archive folder all belong to <c>app.log</c>, while <c>app-errors.1.log</c> —
    /// another log's archive sharing the prefix — does not. Listing a neighbour's
    /// archives would be worse than listing none: search hits would be attributed to
    /// the wrong application, silently. Names this rejects (day names, words) are
    /// what the explicit pattern is for.
    /// </summary>
    public static bool IsArchiveName(string name, string stem, string liveExtension, bool requireDigit)
    {
        if (stem.Length == 0 || name.Length < stem.Length) return false;
        if (!name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) return false;

        var rest = name.AsSpan(stem.Length);
        bool digit = false;

        while (rest.Length > 0)
        {
            if (liveExtension.Length > 1 && rest.StartsWith(liveExtension, StringComparison.OrdinalIgnoreCase))
            {
                rest = rest[liveExtension.Length..];
                continue;
            }

            char c = rest[0];
            if (char.IsLetter(c)) return false;
            if (char.IsAsciiDigit(c)) digit = true;
            rest = rest[1..];
        }

        return digit || !requireDigit;
    }

    private static IEnumerable<FileInfo> FilesBelow(DirectoryInfo dir, int depth)
    {
        if (depth <= 0) yield break;

        DirectoryInfo[] subs;
        try { subs = dir.GetDirectories(); }
        catch { yield break; }   // one unreadable folder must not hide the rest

        foreach (var sub in subs)
        {
            FileInfo[] files;
            try { files = sub.GetFiles(); }
            catch { continue; }

            foreach (var f in files) yield return f;
            foreach (var f in FilesBelow(sub, depth - 1)) yield return f;
        }
    }

    /// <summary>
    /// <c>app.2026-08-10.log.zip</c> is judged as <c>app.2026-08-10.log</c>: it has to
    /// be recognised as this log's archive before it can be counted as one LogLens
    /// cannot read, and "zip" would otherwise fail the no-letters rule first.
    /// </summary>
    private static string WithoutCompression(string name)
    {
        foreach (var ext in CompressedExtensions)
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return name[..^ext.Length];
        return name;
    }

    private static bool IsCompressed(string name)
    {
        foreach (var ext in CompressedExtensions)
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB"
    };
}
