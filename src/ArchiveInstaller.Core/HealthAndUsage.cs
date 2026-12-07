using System.Text;
using System.Text.RegularExpressions;
using ArchiveInstaller.Core.Platform;

namespace ArchiveInstaller.Core;

public enum HealthIssueKind
{
    MissingDirectory,
    BrokenSymlink,
    MissingDesktopFile,
    BrokenDesktopExec,
}

public static class HealthIssueKindExtensions
{
    public static string Code(this HealthIssueKind kind) => kind switch
    {
        HealthIssueKind.MissingDirectory => "missing_directory",
        HealthIssueKind.BrokenSymlink => "broken_symlink",
        HealthIssueKind.MissingDesktopFile => "missing_desktop_file",
        HealthIssueKind.BrokenDesktopExec => "broken_desktop_exec",
        _ => "unknown",
    };
}

public sealed record HealthIssue(
    HealthIssueKind Kind,
    string Target,
    string Detail);

public sealed record AppHealth(IReadOnlyList<HealthIssue> Issues)
{
    public bool Healthy => Issues.Count == 0;
    public bool MissingDirectory => Issues.Any(i => i.Kind == HealthIssueKind.MissingDirectory);
    public List<string> BrokenSymlinks => Issues.Where(i => i.Kind == HealthIssueKind.BrokenSymlink).Select(i => i.Target).ToList();
    public bool MissingDesktop => Issues.Any(i => i.Kind == HealthIssueKind.MissingDesktopFile);
    public bool BrokenDesktopExec => Issues.Any(i => i.Kind == HealthIssueKind.BrokenDesktopExec);
    public bool AutoRepairable => BrokenSymlinks.Count > 0 || MissingDesktop;
}

public sealed record RepairResult(
    IReadOnlyList<string> RemovedSymlinks,
    bool ClearedMissingDesktop,
    IReadOnlyList<HealthIssue> RemainingIssues);

public sealed record StorageSummary(
    IReadOnlyDictionary<string, ulong> AppBytes,
    IReadOnlyDictionary<string, ulong> BackupBytes,
    ulong TotalAppsBytes,
    ulong TotalBackupsBytes)
{
    public ulong TotalBytes => TotalAppsBytes + TotalBackupsBytes;

    public ulong? AppSize(string folderName) =>
        AppBytes.TryGetValue(folderName, out var sz) ? sz : null;

    public ulong? BackupSize(string path) =>
        BackupBytes.TryGetValue(path, out var sz) ? sz : null;

    public ulong BackupsSizeFor(IEnumerable<BackupInfo> backups)
    {
        ulong sum = 0;
        foreach (var b in backups)
        {
            if (BackupBytes.TryGetValue(b.Path, out var sz))
            {
                sum += sz;
            }
        }

        return sum;
    }
}

public static partial class HealthChecker
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public static AppHealth Check(InstalledAppRecord rec, DesktopEntryManager desktopManager)
    {
        var issues = new List<HealthIssue>();

        var dirExists = UnixFs.SafeDirectoryExists(rec.TargetPath);
        if (!dirExists)
        {
            issues.Add(new HealthIssue(
                HealthIssueKind.MissingDirectory,
                rec.TargetPath,
                "Installation folder is missing on disk."));
        }

        var appRoot = UnixFs.CanonicalDir(rec.TargetPath);
        var appPrefix = appRoot + "/";

        foreach (var linkPath in rec.Symlinks)
        {
            if (!UnixFs.IsSymlink(linkPath))
            {
                issues.Add(new HealthIssue(
                    HealthIssueKind.BrokenSymlink,
                    linkPath,
                    "Tracked CLI symlink is missing."));
            }
            else
            {
                var resolved = UnixFs.ResolveRealPath(linkPath);
                if (resolved is null || !UnixFs.SafeFileExists(resolved))
                {
                    issues.Add(new HealthIssue(
                        HealthIssueKind.BrokenSymlink,
                        linkPath,
                        "CLI symlink target no longer exists."));
                }
                else if (dirExists && !(resolved == appRoot || resolved.StartsWith(appPrefix, StringComparison.Ordinal)))
                {
                    issues.Add(new HealthIssue(
                        HealthIssueKind.BrokenSymlink,
                        linkPath,
                        "CLI symlink points outside the installation folder."));
                }
            }
        }

        if (rec.DesktopFilePath is { } desktopPath)
        {
            if (!UnixFs.SafeFileExists(desktopPath))
            {
                issues.Add(new HealthIssue(
                    HealthIssueKind.MissingDesktopFile,
                    desktopPath,
                    "Desktop launcher file is missing."));
            }
            else if (desktopManager.ParseDesktopFile(desktopPath) is { } parsed)
            {
                var execCmd = ExtractExecCommand(parsed.ExecLine);
                if (execCmd is not null && execCmd.StartsWith('/') && !UnixFs.SafeFileExists(execCmd))
                {
                    issues.Add(new HealthIssue(
                        HealthIssueKind.BrokenDesktopExec,
                        execCmd,
                        "Desktop launcher executable does not exist."));
                }
            }
        }

        return new AppHealth(issues);
    }

    public static RepairResult Repair(
        InstalledAppRecord rec,
        StateStore store,
        Installer installer,
        DesktopEntryManager desktopManager)
    {
        var health = Check(rec, desktopManager);
        var brokenLinks = health.BrokenSymlinks;
        var removedLinks = new List<string>();
        var clearedDesktop = false;

        if (brokenLinks.Count > 0)
        {
            var toUnlink = brokenLinks
                .Where(linkPath => UnixFs.IsSymlink(linkPath) && !UnixFs.SafeFileExists(linkPath))
                .ToList();
            if (toUnlink.Count > 0)
            {
                installer.Runner.RunSyncSymlinks([], toUnlink);
            }

            var validLinks = rec.Symlinks.Where(l => !brokenLinks.Contains(l, StringComparer.Ordinal)).ToList();
            store.UpdateIntegration(rec.FolderName, symlinks: validLinks);
            removedLinks = brokenLinks;
        }

        if (health.MissingDesktop)
        {
            store.UpdateIntegration(rec.FolderName, desktopFilePath: null, updateDesktop: true);
            clearedDesktop = true;
        }

        var updatedRec = store.App(rec.FolderName) ?? rec;
        var remaining = Check(updatedRec, desktopManager).Issues;
        return new RepairResult(removedLinks, clearedDesktop, remaining);
    }

    public static string? ExtractExecCommand(string execLine)
    {
        var s = execLine.Trim();
        if (string.IsNullOrEmpty(s))
        {
            return null;
        }

        if (s.StartsWith('"'))
        {
            var i = 1;
            var buf = new StringBuilder();
            while (i < s.Length)
            {
                var ch = s[i];
                if (ch == '\\' && i + 1 < s.Length)
                {
                    buf.Append(s[i + 1]);
                    i += 2;
                    continue;
                }

                if (ch == '"')
                {
                    break;
                }

                buf.Append(ch);
                i++;
            }

            var cmd = buf.ToString();
            return string.IsNullOrEmpty(cmd) ? null : cmd;
        }

        if (s.StartsWith('\''))
        {
            var endIdx = s.IndexOf('\'', 1);
            var cmd = endIdx >= 0 ? s[1..endIdx] : s[1..];
            return string.IsNullOrEmpty(cmd) ? null : cmd;
        }

        var token = WhitespaceRegex().Split(s, 2)[0];
        return string.IsNullOrEmpty(token) ? null : token;
    }
}

public static class DiskUsage
{
    public static ulong DirectorySizeBytes(string path)
    {
        if (!UnixFs.SafeDirectoryExists(path))
        {
            return 0;
        }

        ulong total = 0;
        var stack = new Stack<string>();
        stack.Push(path);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir);
            }
            catch
            {
                continue;
            }

            foreach (var full in entries)
            {
                try
                {
                    if (UnixFs.IsSymlink(full))
                    {
                        continue;
                    }

                    if (Directory.Exists(full))
                    {
                        stack.Push(full);
                    }
                    else if (File.Exists(full))
                    {
                        total += (ulong)new FileInfo(full).Length;
                    }
                }
                catch
                {
                }
            }
        }

        return total;
    }

    public static StorageSummary MeasureAll(IReadOnlyList<InstalledAppRecord> apps, IReadOnlyList<BackupInfo> backups)
    {
        var appBytes = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var backupBytes = new Dictionary<string, ulong>(StringComparer.Ordinal);
        ulong totalApps = 0;
        ulong totalBackups = 0;

        foreach (var app in apps)
        {
            var sz = DirectorySizeBytes(app.TargetPath);
            appBytes[app.FolderName] = sz;
            totalApps += sz;
        }

        foreach (var bak in backups)
        {
            var sz = DirectorySizeBytes(bak.Path);
            backupBytes[bak.Path] = sz;
            totalBackups += sz;
        }

        return new StorageSummary(appBytes, backupBytes, totalApps, totalBackups);
    }
}
