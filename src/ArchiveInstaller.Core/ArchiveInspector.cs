using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArchiveInstaller.Core.Json;
using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;

namespace ArchiveInstaller.Core;

public sealed record ArchiveEntry(
    string Path,
    ulong Size,
    bool IsDir,
    bool IsExecutable,
    bool IsSymlink,
    string? LinkTarget);

public sealed record ArchiveInfo(
    string ArchivePath,
    string ArchiveName,
    string FormatLabel,
    ulong CompressedSize,
    ulong UncompressedSize,
    int FileCount,
    int DirCount,
    string? SingleRootDir,
    IReadOnlyList<string> TopLevelEntries,
    string NormalizedName,
    string DisplayName,
    string? DetectedVersion,
    IReadOnlyList<string> DesktopFiles,
    IReadOnlyList<string> ExecutableCandidates,
    IReadOnlyList<string> IconCandidates,
    SourceProjectInfo? SourceProject = null,
    string? OmittedAppArmorProfile = null);

public static partial class ArchiveInspector
{
    public static readonly HashSet<string> IconExtensions = new(StringComparer.Ordinal)
    {
        ".svg", ".png", ".xpm", ".ico",
    };

    public static readonly HashSet<string> SkipExecExts = new(StringComparer.Ordinal)
    {
        ".so", ".a", ".la", ".dll", ".dylib", ".exe", ".bat", ".cmd", ".ps1", ".msi",
        ".txt", ".md", ".json", ".xml", ".yml", ".yaml", ".toml", ".ini", ".cfg", ".conf",
        ".konfig", ".config", ".properties", ".rc", ".log", ".lock", ".csv",
        ".png", ".svg", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".xpm",
        ".wav", ".ogg", ".mp3", ".xm", ".ttf", ".otf", ".woff", ".woff2",
        ".desktop", ".css", ".html", ".js", ".py", ".rb", ".h", ".c", ".cpp", ".o",
        ".jar", ".zip", ".gz", ".xz", ".bz2", ".zst", ".pak", ".dat", ".bin",
        ".pdf", ".doc", ".docx", ".bak", ".old", ".orig", ".swp", ".tmp",
    };

    private const string ZipInspectScript = """
        import json, stat, sys, zipfile
        entries = []
        with zipfile.ZipFile(sys.argv[1], "r") as zf:
          for info in zf.infolist():
            mode = (info.external_attr >> 16) & 0xFFFF
            is_symlink = stat.S_ISLNK(mode)
            is_dir = info.is_dir() or stat.S_ISDIR(mode)
            is_special = stat.S_ISCHR(mode) or stat.S_ISBLK(mode) or stat.S_ISFIFO(mode) or stat.S_ISSOCK(mode)
            is_exec = (not is_dir) and (not is_symlink) and ((mode & 0o111) != 0)
            target = zf.read(info).decode("utf-8", "replace") if is_symlink else None
            entries.append({
              "path": info.filename,
              "size": info.file_size,
              "is_dir": is_dir,
              "is_executable": is_exec,
              "is_symlink": is_symlink,
              "is_special": is_special,
              "link_target": target,
            })
        print(json.dumps(entries))
        """;

    [GeneratedRegex(@"^([\-dlcbps])([rwxstST\-]{9})\s+\S+\s+(\d+(?:,\s*\d+)?)\s+\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}(?::\d{2})?\s+(.+)$")]
    private static partial Regex TarListingRegex();

    public static ArchiveInfo Inspect(string archivePath, CancellationToken cancellationToken = default)
    {
        archivePath = PrivilegedRunner.ResolveReadableFilePath(archivePath);
        if (!File.Exists(archivePath))
        {
            throw new ArchiveError($"Archive does not exist: {archivePath}");
        }

        if (!Normalizer.IsSupportedArchive(archivePath))
        {
            throw new ArchiveError($"Unsupported archive format: {Path.GetFileName(archivePath)}");
        }

        var compressedSize = (ulong)new FileInfo(archivePath).Length;
        string? profile = null;
        var entries = Normalizer.IsDebianPackage(archivePath)
            ? ListDebianEntries(archivePath, cancellationToken, out profile)
            : ListEntries(archivePath, cancellationToken);
        if (entries.Count == 0)
        {
            throw new ArchiveError("The archive is empty.");
        }

        ValidateSafety(entries);

        var singleRoot = DetectSingleRoot(entries);
        ulong uncompressedSize = 0;
        var fileCount = 0;
        var dirCount = 0;
        var topLevel = new HashSet<string>(StringComparer.Ordinal);
        var desktopFiles = new List<string>();
        var executables = new List<string>();
        var icons = new List<string>();

        foreach (var entry in entries)
        {
            var rel = StripRoot(entry.Path, singleRoot);
            if (string.IsNullOrEmpty(rel))
            {
                continue;
            }

            if (entry.IsDir)
            {
                dirCount++;
            }
            else
            {
                fileCount++;
                uncompressedSize += entry.Size;
            }

            var slashIdx = rel.IndexOf('/');
            var firstPart = slashIdx >= 0 ? rel[..slashIdx] : rel;
            if (!string.IsNullOrEmpty(firstPart))
            {
                topLevel.Add(firstPart);
            }

            if (entry.IsDir)
            {
                continue;
            }

            if (rel.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase))
            {
                desktopFiles.Add(rel);
            }

            if (IsIconCandidate(rel))
            {
                icons.Add(rel);
            }

            if (IsExecutableCandidate(rel, entry))
            {
                executables.Add(rel);
            }
        }

        var normalized = Normalizer.Normalize(Path.GetFileName(archivePath), singleRoot);
        executables.Sort(StringComparer.Ordinal);
        desktopFiles.Sort(StringComparer.Ordinal);
        var sortedTopLevel = topLevel.OrderBy(x => x, StringComparer.Ordinal).ToList();

        var sourceProject = Normalizer.IsDebianPackage(archivePath) ? null : SourceBuilder.Detect(
            entries,
            singleRoot,
            executables,
            archivePath: archivePath,
            cancellationToken: cancellationToken);

        return new ArchiveInfo(
            ArchivePath: Path.GetFullPath(archivePath),
            ArchiveName: Path.GetFileName(archivePath),
            FormatLabel: Normalizer.FormatLabel(archivePath),
            CompressedSize: compressedSize,
            UncompressedSize: uncompressedSize,
            FileCount: fileCount,
            DirCount: dirCount,
            SingleRootDir: singleRoot,
            TopLevelEntries: sortedTopLevel,
            NormalizedName: normalized.FolderName,
            DisplayName: normalized.DisplayName,
            DetectedVersion: normalized.DetectedVersion,
            DesktopFiles: desktopFiles,
            ExecutableCandidates: executables,
            IconCandidates: RankIcons(icons, normalized.FolderName),
            SourceProject: sourceProject,
            OmittedAppArmorProfile: profile);
    }

    public static List<ArchiveEntry> ListEntries(string archivePath, CancellationToken cancellationToken = default)
    {
        if (Normalizer.IsDebianPackage(archivePath))
        {
            return ListDebianEntries(archivePath, cancellationToken, out _);
        }

        if (Normalizer.IsZipArchive(archivePath))
        {
            return ListZipEntries(archivePath, cancellationToken);
        }

        var tar = UnixFs.FindExecutable("tar") ?? "/usr/bin/tar";
        var result = SubprocessOutput.Run(
            [tar, "--auto-compress", "-tvf", archivePath],
            new Dictionary<string, string> { ["LC_ALL"] = "C", ["LANG"] = "C", ["TZ"] = "UTC" },
            cancellationToken: cancellationToken);

        if (!result.Success)
        {
            var detail = result.Stderr.Trim();
            throw new ArchiveError(string.IsNullOrEmpty(detail) ? "Failed to read archive contents." : detail);
        }

        return ParseTarListing(result.Stdout);
    }

    public static List<ArchiveEntry> ListZipEntries(string archivePath, CancellationToken cancellationToken = default)
    {
        try
        {
            var python3 = UnixFs.FindExecutable("python3");
            if (python3 is not null)
            {
                var result = SubprocessOutput.Run(
                    [python3, "-c", ZipInspectScript, archivePath],
                    new Dictionary<string, string> { ["LC_ALL"] = "C", ["LANG"] = "C" },
                    cancellationToken: cancellationToken);

                if (!result.Success)
                {
                    var detail = result.Stderr.Trim();
                    throw new ArchiveError(string.IsNullOrEmpty(detail) ? "Failed to read zip archive contents." : detail);
                }

                return ParseEntryJson(result.Stdout);
            }

            var entries = new List<ArchiveEntry>();
            using var zip = ZipFile.OpenRead(archivePath);
            foreach (var entry in zip.Entries)
            {
                var isDir = entry.FullName.EndsWith('/') || string.IsNullOrEmpty(entry.Name);
                var cleaned = NormalizeEntryPath(entry.FullName);
                if (string.IsNullOrEmpty(cleaned) || cleaned == ".")
                {
                    continue;
                }

                var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
                var isSymlink = (unixMode & 0xF000) == 0xA000;
                var isExec = !isDir && !isSymlink && (unixMode == 0 || (unixMode & 0x49) != 0);
                string? linkTarget = null;
                if (isSymlink)
                {
                    using var sr = new StreamReader(entry.Open());
                    linkTarget = sr.ReadToEnd();
                }

                entries.Add(new ArchiveEntry(
                    Path: cleaned,
                    Size: (ulong)Math.Max(0, entry.Length),
                    IsDir: isDir,
                    IsExecutable: isExec,
                    IsSymlink: isSymlink,
                    LinkTarget: linkTarget));
            }

            return entries;
        }
        catch (ArchiveError)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ArchiveError(string.IsNullOrEmpty(ex.Message) ? "Failed to read zip archive contents." : ex.Message, ex);
        }
    }

    private static List<ArchiveEntry> ListDebianEntries(string path, CancellationToken token, out string? profile)
    {
        using var doc = JsonDocument.Parse(DebianPackage.ReadPayload(path, token: token));
        profile = doc.RootElement.GetProperty("profile").GetString();
        return ParseEntryJson(doc.RootElement.GetProperty("entries").GetRawText());
    }

    private static List<ArchiveEntry> ParseEntryJson(string output)
    {
        var entries = new List<ArchiveEntry>();
        var parsed = JsonSerializer.Deserialize(output, ArchiveInstallerJsonContext.Default.ListZipInspectEntryDto)
            ?? [];

        foreach (var item in parsed)
        {
            if (item.IsSpecial)
            {
                throw new UnsafeArchiveError($"Archive contains unsupported special file: {item.Path}");
            }

            var cleaned = NormalizeEntryPath(item.Path);
            if (string.IsNullOrEmpty(cleaned) || cleaned == ".")
            {
                continue;
            }

            entries.Add(new ArchiveEntry(
                Path: cleaned,
                Size: (ulong)Math.Max(0, item.Size),
                IsDir: item.IsDir,
                IsExecutable: item.IsExecutable,
                IsSymlink: item.IsSymlink,
                LinkTarget: item.LinkTarget));
        }

        return entries;
    }

    public static List<ArchiveEntry> ParseTarListing(string output)
    {
        var entries = new List<ArchiveEntry>();
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var match = TarListingRegex().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var kind = match.Groups[1].Value;
            var perms = match.Groups[2].Value;
            var sizeStr = match.Groups[3].Value;
            var rawPath = match.Groups[4].Value;

            if (kind is "c" or "b" or "p")
            {
                throw new UnsafeArchiveError($"Archive contains unsupported special file: {rawPath}");
            }

            var isDir = kind == "d";
            var isSymlink = kind == "l";
            var isExecutable = !isDir && !isSymlink && perms.Contains('x');
            _ = ulong.TryParse(sizeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);

            var path = rawPath;
            string? linkTarget = null;
            if (isSymlink)
            {
                var arrowIdx = rawPath.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrowIdx >= 0)
                {
                    path = rawPath[..arrowIdx];
                    linkTarget = rawPath[(arrowIdx + 4)..];
                }
            }
            else if (kind == "h" || rawPath.Contains(" link to ", StringComparison.Ordinal))
            {
                var linkIdx = rawPath.IndexOf(" link to ", StringComparison.Ordinal);
                if (linkIdx >= 0)
                {
                    path = rawPath[..linkIdx];
                    linkTarget = rawPath[(linkIdx + 9)..];
                }
            }

            var cleaned = NormalizeEntryPath(path);
            if (string.IsNullOrEmpty(cleaned) || cleaned == ".")
            {
                continue;
            }

            entries.Add(new ArchiveEntry(
                Path: cleaned,
                Size: size,
                IsDir: isDir,
                IsExecutable: isExecutable,
                IsSymlink: isSymlink,
                LinkTarget: linkTarget));
        }

        return entries;
    }

    public static void ValidateSafety(IReadOnlyList<ArchiveEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Path.StartsWith('/') || entry.Path.StartsWith('\\'))
            {
                throw new UnsafeArchiveError($"Archive contains an absolute path: {entry.Path}");
            }

            var segments = entry.Path.Split(['/', '\\']);
            if (segments.Any(seg => seg == ".."))
            {
                throw new UnsafeArchiveError($"Archive contains a path traversal entry: {entry.Path}");
            }

            if (entry.IsSymlink && entry.LinkTarget is { } target)
            {
                if (target.StartsWith('/'))
                {
                    throw new UnsafeArchiveError($"Archive contains an absolute symlink: {entry.Path} -> {target}");
                }

                var depth = entry.Path.Split('/').Length - 1;
                foreach (var seg in target.Split('/'))
                {
                    if (string.IsNullOrEmpty(seg) || seg == ".")
                    {
                        continue;
                    }

                    if (seg == "..")
                    {
                        depth--;
                        if (depth < 0)
                        {
                            throw new UnsafeArchiveError($"Archive contains a symlink escaping target directory: {entry.Path} -> {target}");
                        }
                    }
                    else
                    {
                        depth++;
                    }
                }
            }
        }
    }

    public static string? DetectSingleRoot(IReadOnlyList<ArchiveEntry> entries)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        var hasRootFile = false;

        foreach (var entry in entries)
        {
            var parts = entry.Path.Split('/');
            var first = parts[0];
            if (string.IsNullOrEmpty(first))
            {
                continue;
            }

            roots.Add(first);
            if (parts.Length == 1 && !entry.IsDir)
            {
                hasRootFile = true;
            }
        }

        if (hasRootFile || roots.Count != 1)
        {
            return null;
        }

        var candidate = roots.First();
        var prefix = candidate + "/";
        return entries.Any(e => e.Path.StartsWith(prefix, StringComparison.Ordinal)) ? candidate : null;
    }

    public static string FormatBytes(ulong bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        var unitIdx = 0;
        while (value >= 1024.0 && unitIdx < units.Length - 1)
        {
            value /= 1024.0;
            unitIdx++;
        }

        return unitIdx == 0
            ? $"{bytes} B"
            : string.Create(CultureInfo.InvariantCulture, $"{value:F1} {units[unitIdx]}");
    }

    public static List<string> RankIcons(IEnumerable<string> paths, string folderName)
    {
        var needle = folderName.ToLowerInvariant();
        return paths
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path =>
            {
                var lower = path.ToLowerInvariant();
                var baseName = Path.GetFileName(lower);
                var score = 0;
                if (lower.EndsWith(".svg", StringComparison.Ordinal))
                {
                    score -= 40;
                }

                if (lower.EndsWith(".png", StringComparison.Ordinal))
                {
                    score -= 20;
                }

                if (!string.IsNullOrEmpty(needle) && baseName.Contains(needle, StringComparison.Ordinal))
                {
                    score -= 30;
                }

                if (baseName.Contains("icon", StringComparison.Ordinal) || baseName.Contains("logo", StringComparison.Ordinal))
                {
                    score -= 20;
                }

                if (lower.Contains("icons/", StringComparison.Ordinal) || lower.Contains("pixmaps/", StringComparison.Ordinal))
                {
                    score -= 15;
                }

                if (!path.Contains('/'))
                {
                    score -= 10;
                }

                score += path.Count(c => c == '/') * 3;
                return score;
            })
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToList();
    }

    private static string NormalizeEntryPath(string raw)
    {
        var path = raw.Trim();
        while (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..];
        }

        return path.TrimEnd('/');
    }

    internal static string StripRoot(string path, string? singleRoot)
    {
        if (string.IsNullOrEmpty(singleRoot))
        {
            return path;
        }

        if (path == singleRoot)
        {
            return string.Empty;
        }

        var prefix = singleRoot + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
    }

    private static bool IsIconCandidate(string rel)
    {
        var ext = Path.GetExtension(rel).ToLowerInvariant();
        return IconExtensions.Contains(ext);
    }

    private static bool IsExecutableCandidate(string rel, ArchiveEntry entry)
    {
        if (!entry.IsExecutable)
        {
            return false;
        }

        var parts = rel.Split('/');
        var inRoot = parts.Length == 1;
        var inBin = parts.Length == 2 && parts[0] == "bin";
        if (!inRoot && !inBin)
        {
            return false;
        }

        var baseName = parts[^1].ToLowerInvariant();
        if (baseName.StartsWith('.') || baseName.EndsWith('~'))
        {
            return false;
        }

        var ext = Path.GetExtension(baseName);
        if (!string.IsNullOrEmpty(ext) && SkipExecExts.Contains(ext))
        {
            return false;
        }

        if (baseName.Contains(".so.", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }
}
