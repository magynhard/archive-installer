using ArchiveInstaller.Core.Platform;

namespace ArchiveInstaller.Core;

public sealed record ExecutableCandidate(
    string Name,
    string RelativePath,
    string FullPath,
    string SymlinkPath,
    bool AlreadyLinked,
    bool BlockedByOther);

public sealed class SymlinkManager
{
    public static readonly HashSet<string> InternalHelperBinaries = new(StringComparer.Ordinal)
    {
        "chrome-sandbox",
        "chrome_crashpad_handler",
        "crashpad_handler",
        "nacl_helper",
        "nacl_helper_bootstrap",
    };

    public string BinDir { get; }
    public PrivilegedRunner Runner { get; }

    public SymlinkManager(PrivilegedRunner runner, string? binDir = null)
    {
        Runner = runner;
        BinDir = binDir ?? runner.BinDir;
    }

    public List<ExecutableCandidate> DiscoverExecutables(string installDir)
    {
        if (!UnixFs.SafeDirectoryExists(installDir))
        {
            return [];
        }

        var candidates = new List<ExecutableCandidate>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        (string Dir, string RelPrefix, bool ElfOnly)[] scanDirs =
        [
            (Path.Combine(installDir, "bin"), "bin", false),
            (installDir, string.Empty, false),
        ];

        ScanExecutableDirs(scanDirs, seenNames, candidates);

        // Fallback for in-tree source builds (no `make install` target)
        if (candidates.Count == 0)
        {
            (string Dir, string RelPrefix, bool ElfOnly)[] fallbackDirs =
            [
                (Path.Combine(installDir, "_build"), "_build", true),
                (Path.Combine(installDir, "_build", "src"), "_build/src", true),
                (Path.Combine(installDir, "build"), "build", true),
                (Path.Combine(installDir, "build", "src"), "build/src", true),
                (Path.Combine(installDir, "src"), "src", true),
            ];
            ScanExecutableDirs(fallbackDirs, seenNames, candidates);
        }

        candidates.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return candidates;
    }

    private void ScanExecutableDirs(
        IReadOnlyList<(string Dir, string RelPrefix, bool ElfOnly)> scanDirs,
        HashSet<string> seenNames,
        List<ExecutableCandidate> candidates)
    {
        foreach (var (dir, relPrefix, elfOnly) in scanDirs)
        {
            if (!UnixFs.SafeDirectoryExists(dir))
            {
                continue;
            }

            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir)
                    .Select(Path.GetFileName)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Select(n => n!)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (entry.StartsWith('.'))
                {
                    continue;
                }

                var full = Path.Combine(dir, entry);
                var isExec = UnixFs.SafeFileExists(full) && !UnixFs.SafeDirectoryExists(full) && UnixFs.IsExecutable(full);
                if (!isExec || ShouldSkipFile(entry) || !IsRunnableExecutable(full))
                {
                    continue;
                }

                if (elfOnly && !IsElfBinary(full))
                {
                    continue;
                }

                if (!seenNames.Add(entry))
                {
                    continue;
                }

                var rel = string.IsNullOrEmpty(relPrefix) ? entry : Path.Combine(relPrefix, entry);
                var linkPath = Path.Combine(BinDir, entry);

                var alreadyLinked = false;
                var blocked = false;
                if (UnixFs.IsSymlink(linkPath))
                {
                    var target = UnixFs.ResolveRealPath(linkPath);
                    var expected = UnixFs.ResolveRealPath(full);
                    if (target is not null && expected is not null)
                    {
                        alreadyLinked = target == expected;
                        blocked = !alreadyLinked;
                    }
                    else
                    {
                        blocked = true;
                    }
                }
                else if (UnixFs.PathExistsOrSymlink(linkPath))
                {
                    blocked = true;
                }

                candidates.Add(new ExecutableCandidate(
                    Name: entry,
                    RelativePath: rel,
                    FullPath: full,
                    SymlinkPath: linkPath,
                    AlreadyLinked: alreadyLinked,
                    BlockedByOther: blocked));
            }
        }
    }

    private static bool IsRunnableExecutable(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> buf = stackalloc byte[4];
            var n = stream.Read(buf);
            if (n >= 4 && buf[0] == 0x7F && buf[1] == (byte)'E' && buf[2] == (byte)'L' && buf[3] == (byte)'F')
            {
                return true;
            }

            return n >= 2 && buf[0] == (byte)'#' && buf[1] == (byte)'!';
        }
        catch
        {
            return false;
        }
    }

    private static bool IsElfBinary(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> buf = stackalloc byte[4];
            return stream.Read(buf) == 4 && buf[0] == 0x7F && buf[1] == (byte)'E' && buf[2] == (byte)'L' && buf[3] == (byte)'F';
        }
        catch
        {
            return false;
        }
    }

    public List<string> Sync(
        IReadOnlyList<ExecutableCandidate> selected,
        IReadOnlyList<string> previouslyManaged)
    {
        var desiredLinks = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var candidate in selected)
        {
            if (candidate.BlockedByOther)
            {
                continue;
            }

            desiredLinks[candidate.SymlinkPath] = candidate.FullPath;
        }

        var additions = desiredLinks.Select(kvp => (kvp.Key, kvp.Value)).ToList();
        var removals = previouslyManaged.Where(oldLink => !desiredLinks.ContainsKey(oldLink)).ToList();

        Runner.RunSyncSymlinks(additions, removals);
        return desiredLinks.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    private static bool ShouldSkipFile(string filename)
    {
        var lower = filename.ToLowerInvariant();
        if (lower.EndsWith('~'))
        {
            return true;
        }

        if (InternalHelperBinaries.Contains(lower))
        {
            return true;
        }

        if (lower.Contains(".so.", StringComparison.Ordinal) || lower.EndsWith(".so", StringComparison.Ordinal))
        {
            return true;
        }

        var ext = Path.GetExtension(lower);
        return !string.IsNullOrEmpty(ext) && ArchiveInspector.SkipExecExts.Contains(ext);
    }
}
