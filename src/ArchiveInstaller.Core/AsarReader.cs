using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArchiveInstaller.Core.Platform;

namespace ArchiveInstaller.Core;

public sealed record AsarEntry(
    string Path,
    ulong Size,
    ulong Offset,
    bool Unpacked = false);

/// <summary>
/// Read-only parser for Electron ASAR archives (<c>resources/*.asar</c>, <c>*.asar</c>).
/// </summary>
public static partial class AsarReader
{
    public const uint MaxHeaderBytes = 16_777_216;
    public const int MaxDepth = 20;
    public const int MaxEntries = 100_000;

    private static readonly HashSet<string> SkipPathParts = new(StringComparer.Ordinal)
    {
        "node_modules", "tests", "test", "__tests__", "docs", "doc",
        "examples", "fixtures", "pdfjs", "vendor", "third_party",
    };

    [GeneratedRegex(@"[^A-Za-z0-9._-]")]
    private static partial Regex SafeFileCharRegex();

    public static List<string> LocateAsars(string installDir)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        string[] dirs = [Path.Combine(installDir, "resources"), installDir];
        foreach (var dir in dirs)
        {
            if (!UnixFs.SafeDirectoryExists(dir))
            {
                continue;
            }

            try
            {
                foreach (var entryPath in Directory.EnumerateFiles(dir))
                {
                    var name = Path.GetFileName(entryPath);
                    if (!name.EndsWith(".asar", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!seen.Add(entryPath))
                    {
                        continue;
                    }

                    if (UnixFs.IsRegularNonSymlinkFile(entryPath) && UnixFs.IsReadable(entryPath))
                    {
                        results.Add(entryPath);
                    }
                }
            }
            catch
            {
            }
        }

        return results
            .OrderBy(path =>
            {
                var baseName = Path.GetFileName(path).ToLowerInvariant();
                return baseName switch
                {
                    "app.asar" => 0,
                    "default_app.asar" => 2,
                    _ => 1,
                };
            })
            .ThenBy(path => Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty) == "resources" ? 0 : 1)
            .ThenBy(path => Path.GetFileName(path).ToLowerInvariant(), StringComparer.Ordinal)
            .ThenBy(path => path, StringComparer.Ordinal)
            .ToList();
    }

    public static string? LocateAsar(string installDir) => LocateAsars(installDir).FirstOrDefault();

    public static (ulong BaseOffset, List<AsarEntry> Entries)? ReadIndex(string asarPath)
    {
        try
        {
            if (!UnixFs.IsRegularNonSymlinkFile(asarPath))
            {
                return null;
            }

            var fileSize = (ulong)new FileInfo(asarPath).Length;
            if (fileSize < 16)
            {
                return null;
            }

            using var stream = File.OpenRead(asarPath);
            Span<byte> hdr = stackalloc byte[16];
            if (!ReadFully(stream, hdr))
            {
                return null;
            }

            var pickleLen = BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]);
            var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
            var jsonSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);

            if (pickleLen != 4 || jsonSize == 0 || jsonSize > MaxHeaderBytes)
            {
                return null;
            }

            if ((ulong)headerSize < (ulong)jsonSize + 8UL)
            {
                return null;
            }

            var baseOffset = 8UL + headerSize;
            if (baseOffset > fileSize || 16UL + jsonSize > baseOffset)
            {
                return null;
            }

            var jsonBytes = new byte[jsonSize];
            if (!ReadFully(stream, jsonBytes))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(jsonBytes);
            var entries = new List<AsarEntry>();
            WalkNode(doc.RootElement, string.Empty, 0, baseOffset, fileSize, entries);
            return (baseOffset, entries);
        }
        catch
        {
            return null;
        }
    }

    public static byte[]? ReadFile(string asarPath, string relPath, long maxBytes = 1_048_576)
    {
        try
        {
            var index = ReadIndex(asarPath);
            if (index is null)
            {
                return null;
            }

            var (baseOffset, entries) = index.Value;
            var cleaned = relPath.TrimStart('/');
            if (cleaned.StartsWith("./", StringComparison.Ordinal))
            {
                cleaned = cleaned[2..];
            }

            var entry = entries.FirstOrDefault(e => e.Path == cleaned)
                ?? entries.FirstOrDefault(e => e.Path.Equals(cleaned, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return null;
            }

            return ReadEntryBytes(asarPath, baseOffset, entry, maxBytes);
        }
        catch
        {
            return null;
        }
    }

    public static string? ReadText(string asarPath, string relPath, long maxBytes = 262_144)
    {
        var bytes = ReadFile(asarPath, relPath, maxBytes);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public static List<string> ExtractIconCandidates(string asarPath, string folderName, string destDir, int limit = 12) =>
        ExtractIconCandidates([asarPath], folderName, destDir, limit);

    public static List<string> ExtractIconCandidates(
        IReadOnlyList<string> asarPaths,
        string folderName,
        string destDir,
        int limit = 12)
    {
        if (asarPaths.Count == 0)
        {
            return [];
        }

        try
        {
            var primary = asarPaths
                .Where(p => !Path.GetFileName(p).Equals("default_app.asar", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var fallback = asarPaths
                .Where(p => Path.GetFileName(p).Equals("default_app.asar", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var groups = new List<List<string>>();
            if (primary.Count > 0)
            {
                groups.Add(primary);
            }

            if (fallback.Count > 0)
            {
                groups.Add(fallback);
            }

            foreach (var group in groups)
            {
                var extracted = ExtractIconCandidatesFromGroup(group, folderName, destDir, limit);
                if (extracted.Count > 0)
                {
                    return extracted;
                }
            }

            return [];
        }
        catch
        {
            return [];
        }
    }

    private static List<string> ExtractIconCandidatesFromGroup(
        List<string> asarPaths,
        string folderName,
        string destDir,
        int limit)
    {
        var byPath = new Dictionary<string, (string AsarPath, ulong BaseOffset, AsarEntry Entry)>(StringComparer.Ordinal);

        foreach (var asarPath in asarPaths)
        {
            var index = ReadIndex(asarPath);
            if (index is null)
            {
                continue;
            }

            var (baseOffset, entries) = index.Value;
            foreach (var entry in entries)
            {
                if (entry.Size == 0 || entry.Size > 1_048_576UL)
                {
                    continue;
                }

                var ext = Path.GetExtension(entry.Path).ToLowerInvariant();
                if (!ArchiveInspector.IconExtensions.Contains(ext))
                {
                    continue;
                }

                var parts = entry.Path.ToLowerInvariant().Split('/');
                if (parts.Any(part => SkipPathParts.Contains(part)))
                {
                    continue;
                }

                byPath.TryAdd(entry.Path, (asarPath, baseOffset, entry));
            }
        }

        if (byPath.Count == 0)
        {
            return [];
        }

        var ranked = ArchiveInspector.RankIcons(byPath.Keys, folderName).Take(limit).ToList();
        if (ranked.Count == 0)
        {
            return [];
        }

        Directory.CreateDirectory(destDir);
        var extracted = new List<string>();

        for (var idx = 0; idx < ranked.Count; idx++)
        {
            var rel = ranked[idx];
            if (!byPath.TryGetValue(rel, out var source))
            {
                continue;
            }

            var bytes = ReadEntryBytes(source.AsarPath, source.BaseOffset, source.Entry, 1_048_576);
            if (bytes is null || bytes.Length == 0)
            {
                continue;
            }

            var safeBase = SafeFileCharRegex().Replace(Path.GetFileName(rel), "_");
            var outPath = Path.Combine(destDir, $"{idx}_{safeBase}");
            File.WriteAllBytes(outPath, bytes);
            extracted.Add(outPath);
        }

        return extracted;
    }

    private static byte[]? ReadEntryBytes(string asarPath, ulong baseOffset, AsarEntry entry, long maxBytes)
    {
        try
        {
            if (entry.Size == 0 || entry.Size > (ulong)maxBytes)
            {
                return null;
            }

            if (entry.Unpacked)
            {
                var unpackedPath = Path.Combine($"{asarPath}.unpacked", entry.Path);
                if (!UnixFs.IsRegularNonSymlinkFile(unpackedPath))
                {
                    return null;
                }

                if (new FileInfo(unpackedPath).Length > maxBytes)
                {
                    return null;
                }

                return File.ReadAllBytes(unpackedPath);
            }

            using var stream = File.OpenRead(asarPath);
            stream.Seek((long)(baseOffset + entry.Offset), SeekOrigin.Begin);
            var buf = new byte[entry.Size];
            return ReadFully(stream, buf) ? buf : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WalkNode(
        JsonElement node,
        string prefix,
        int depth,
        ulong baseOffset,
        ulong fileSize,
        List<AsarEntry> entries)
    {
        if (depth > MaxDepth || entries.Count >= MaxEntries)
        {
            return;
        }

        if (node.ValueKind != JsonValueKind.Object ||
            !node.TryGetProperty("files", out var files) ||
            files.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var prop in files.EnumerateObject())
        {
            if (entries.Count >= MaxEntries)
            {
                break;
            }

            var name = prop.Name;
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.Contains('/') || name.Contains('\0'))
            {
                continue;
            }

            var child = prop.Value;
            if (child.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (child.TryGetProperty("link", out _))
            {
                continue;
            }

            var rel = string.IsNullOrEmpty(prefix) ? name : $"{prefix}/{name}";
            if (child.TryGetProperty("files", out _))
            {
                WalkNode(child, rel, depth + 1, baseOffset, fileSize, entries);
            }
            else if (child.TryGetProperty("size", out var sizeElem) &&
                     sizeElem.ValueKind == JsonValueKind.Number &&
                     sizeElem.TryGetInt64(out var sizeI64) &&
                     sizeI64 >= 0)
            {
                var size = (ulong)sizeI64;
                var unpacked = child.TryGetProperty("unpacked", out var unpackedElem) &&
                               unpackedElem.ValueKind == JsonValueKind.True;

                ulong offset = 0;
                if (child.TryGetProperty("offset", out var offElem))
                {
                    if (offElem.ValueKind == JsonValueKind.String &&
                        ulong.TryParse(offElem.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedOff))
                    {
                        offset = parsedOff;
                    }
                    else if (offElem.ValueKind == JsonValueKind.Number &&
                             offElem.TryGetInt64(out var offI64) &&
                             offI64 >= 0)
                    {
                        offset = (ulong)offI64;
                    }
                }

                if (!unpacked && (baseOffset + offset + size > fileSize))
                {
                    continue;
                }

                entries.Add(new AsarEntry(rel, size, offset, unpacked));
            }
        }
    }

    private static bool ReadFully(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer[total..]);
            if (n <= 0)
            {
                return false;
            }

            total += n;
        }

        return true;
    }
}
