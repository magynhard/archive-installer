using System.Globalization;
using System.Text.RegularExpressions;
using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;

namespace ArchiveInstaller.Core;

public sealed record UnmanagedFolderInfo(
    string FolderName,
    string DisplayName,
    string TargetPath,
    string? DetectedVersion,
    int ExecutableCount = 0);

public sealed record BackupInfo(
    string FolderName,
    string Path,
    string Name,
    DateTimeOffset CreatedAt,
    bool Expired);

public sealed record InstallResult(
    string FolderName,
    string TargetPath,
    bool Overwritten,
    string? BackupPath,
    IReadOnlyList<string> CleanedBackups,
    InstalledAppRecord AppRecord);

public sealed partial class Installer
{
    public static readonly TimeSpan BackupRetention = TimeSpan.FromDays(7);

    public static readonly HashSet<string> AppInternalDirs = new(StringComparer.Ordinal)
    {
        "bin", "sbin", "lib", "lib64", "lib32", "libs", "libexec",
        "share", "include", "etc", "var", "opt", "usr",
        "src", "doc", "docs", "man", "info", "redist", "resources",
        "locales", "plugins", "modules", "jre", "jbr", "jdk", "runtime",
        "data", "assets", "config", "cache", "logs", "tmp", "templates",
        "themes", "icons", "fonts", "licenses", "help", "scripts", "tools",
        "vendor", "node_modules", "contents", "app", "meta-inf", "web-inf",
    };

    public static readonly HashSet<string> ProtectedHomeSubdirs = new(StringComparer.Ordinal)
    {
        "desktop", "documents", "downloads", "music", "pictures", "videos",
        "public", "templates", ".config", ".local", ".cache", ".ssh", ".gnupg",
    };

    private static readonly Dictionary<string, string> CLocaleEnv = new()
    {
        ["LC_ALL"] = "C",
        ["LANG"] = "C",
    };

    [GeneratedRegex(@"^(.+)\.bak\.(\d{4}-\d{2}-\d{2})(?:-(\d{6}))?$")]
    public static partial Regex BackupPattern();

    [GeneratedRegex(@"^.+\.installing\.\d+$")]
    public static partial Regex StagingPattern();

    public string OptRoot { get; }
    public PrivilegedRunner Runner { get; }
    public StateStore Store { get; }

    public Installer(
        StateStore store,
        string optRoot = "/opt",
        string binDir = "/usr/local/bin",
        PrivilegedRunner? runner = null)
    {
        Store = store;
        OptRoot = optRoot;
        Runner = runner ?? new PrivilegedRunner(optRoot, binDir);
    }

    public string TargetPathFor(string folderName) => Path.Combine(OptRoot, folderName);

    public bool TargetExists(string folderName)
    {
        if (!Normalizer.IsValidFolderName(folderName))
        {
            return false;
        }

        return UnixFs.PathExistsOrSymlink(TargetPathFor(folderName));
    }

    public bool IsManagedInOptRoot(string targetPath)
    {
        var root = UnixFs.CanonicalDir(OptRoot);
        var parentDir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrEmpty(parentDir))
        {
            return false;
        }

        var parent = UnixFs.CanonicalDir(parentDir);
        return parent == root && Normalizer.IsValidFolderName(Path.GetFileName(targetPath));
    }

    public bool IsUnderOptRoot(string targetPath)
    {
        var root = UnixFs.CanonicalDir(OptRoot);
        var expanded = UnixFs.CanonicalDir(targetPath);
        var prefix = root.EndsWith('/') ? root : root + "/";
        return expanded.StartsWith(prefix, StringComparison.Ordinal) && expanded != root;
    }

    public bool CanDeleteManually(string targetPath, string? homeDir = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        if (UnixFs.IsSymlink(targetPath))
        {
            return false;
        }

        if (IsUnderOptRoot(targetPath))
        {
            return true;
        }

        return IsSafeUserDeletablePath(targetPath, homeDir ?? UnixFs.HomeDir);
    }

    public bool IsSafeUserDeletablePath(string targetPath, string? homeDir = null)
    {
        var home = UnixFs.CanonicalDir(homeDir ?? UnixFs.HomeDir);
        var expanded = UnixFs.CanonicalDir(targetPath);
        var prefix = home.EndsWith('/') ? home : home + "/";
        if (!expanded.StartsWith(prefix, StringComparison.Ordinal) || expanded == home)
        {
            return false;
        }

        var rel = expanded[prefix.Length..];
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        if (parts.Length == 1 && ProtectedHomeSubdirs.Contains(parts[0].ToLowerInvariant()))
        {
            return false;
        }

        return true;
    }

    public string? PackageManagerOwner(string targetPath)
    {
        try
        {
            if (!UnixFs.SafeDirectoryExists(targetPath) && !UnixFs.SafeFileExists(targetPath))
            {
                return null;
            }

            var hostSpawn = PrivilegedRunner.IsHostSpawnAvailable();
            List<string> Prefix(params string[] args) =>
                hostSpawn ? ["flatpak-spawn", "--host", .. args] : [.. args];

            if (hostSpawn || UnixFs.FindExecutable("pacman") is not null)
            {
                var res = SubprocessOutput.Run(Prefix("pacman", "-Qoq", targetPath), CLocaleEnv);
                if (res.Success)
                {
                    var pkg = res.Stdout.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                    if (pkg is not null)
                    {
                        return $"pacman: {pkg}";
                    }
                }
            }

            if (hostSpawn || UnixFs.FindExecutable("dpkg") is not null)
            {
                var res = SubprocessOutput.Run(Prefix("dpkg", "-S", targetPath), CLocaleEnv);
                if (res.Success)
                {
                    var line = res.Stdout.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                    if (line is not null)
                    {
                        var pkg = line.Split(':', 2)[0].Trim();
                        if (!string.IsNullOrEmpty(pkg))
                        {
                            return $"dpkg: {pkg}";
                        }
                    }
                }
            }

            if (hostSpawn || UnixFs.FindExecutable("rpm") is not null)
            {
                var res = SubprocessOutput.Run(Prefix("rpm", "-qf", "--qf", "%{NAME}\n", targetPath), CLocaleEnv);
                if (res.Success)
                {
                    var pkg = res.Stdout.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                    if (pkg is not null)
                    {
                        return $"rpm: {pkg}";
                    }
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public List<UnmanagedFolderInfo> DiscoverUnmanagedFolders(SymlinkManager? symlinkManager = null)
    {
        if (!UnixFs.SafeDirectoryExists(OptRoot))
        {
            return [];
        }

        var sm = symlinkManager ?? new SymlinkManager(Runner);
        var results = new List<UnmanagedFolderInfo>();

        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(OptRoot);
        }
        catch
        {
            return [];
        }

        foreach (var fullPath in children)
        {
            try
            {
                var entry = Path.GetFileName(fullPath);
                if (string.IsNullOrEmpty(entry) ||
                    entry.StartsWith('.') ||
                    BackupPattern().IsMatch(entry) ||
                    StagingPattern().IsMatch(entry) ||
                    !Normalizer.IsValidFolderName(entry))
                {
                    continue;
                }

                if (!UnixFs.SafeDirectoryExists(fullPath) || UnixFs.IsSymlink(fullPath) || !UnixFs.IsReadable(fullPath))
                {
                    continue;
                }

                if (Store.App(entry) is not null || Store.AppByTargetPath(fullPath) is not null)
                {
                    continue;
                }

                var vendorChildren = InspectVendorChildren(fullPath);
                if (vendorChildren is not null)
                {
                    foreach (var (childName, childPath) in vendorChildren)
                    {
                        if (Store.AppByTargetPath(childPath) is not null)
                        {
                            continue;
                        }

                        var execs = sm.DiscoverExecutables(childPath);
                        if (execs.Count == 0)
                        {
                            continue;
                        }

                        var norm = Normalizer.Normalize(childName);
                        results.Add(new UnmanagedFolderInfo(
                            FolderName: childName,
                            DisplayName: norm.DisplayName,
                            TargetPath: childPath,
                            DetectedVersion: norm.DetectedVersion,
                            ExecutableCount: execs.Count));
                    }
                }
                else
                {
                    var execs = sm.DiscoverExecutables(fullPath);
                    if (execs.Count == 0)
                    {
                        continue;
                    }

                    var norm = Normalizer.Normalize(entry);
                    results.Add(new UnmanagedFolderInfo(
                        FolderName: entry,
                        DisplayName: norm.DisplayName,
                        TargetPath: fullPath,
                        DetectedVersion: norm.DetectedVersion,
                        ExecutableCount: execs.Count));
                }
            }
            catch
            {
            }
        }

        return results
            .OrderBy(f => f.DisplayName.ToLowerInvariant(), StringComparer.Ordinal)
            .ThenBy(f => f.TargetPath.ToLowerInvariant(), StringComparer.Ordinal)
            .ToList();
    }

    private static List<(string Name, string Path)>? InspectVendorChildren(string dirPath)
    {
        var subdirs = new List<(string Name, string Path)>();
        try
        {
            foreach (var childPath in Directory.EnumerateFileSystemEntries(dirPath))
            {
                var child = Path.GetFileName(childPath);
                if (string.IsNullOrEmpty(child) || child.StartsWith('.'))
                {
                    continue;
                }

                if (UnixFs.IsSymlink(childPath) || UnixFs.SafeFileExists(childPath))
                {
                    return null;
                }

                if (!UnixFs.SafeDirectoryExists(childPath))
                {
                    continue;
                }

                if (AppInternalDirs.Contains(child.ToLowerInvariant()))
                {
                    return null;
                }

                if (BackupPattern().IsMatch(child) || StagingPattern().IsMatch(child))
                {
                    continue;
                }

                if (!Normalizer.IsValidFolderName(child) || !UnixFs.IsReadable(childPath))
                {
                    continue;
                }

                subdirs.Add((child, childPath));
            }

            return subdirs.Count == 0 ? null : subdirs;
        }
        catch
        {
            return null;
        }
    }

    public InstalledAppRecord AdoptExisting(
        string path,
        DesktopEntryManager desktopManager,
        SymlinkManager symlinkManager,
        DateTimeOffset? now = null)
    {
        var effectiveNow = now ?? DateTimeOffset.UtcNow;
        var expanded = Path.GetFullPath(path).TrimEnd('/');
        if (!UnixFs.SafeDirectoryExists(expanded))
        {
            throw new ArchiveError($"Directory does not exist: {path}");
        }

        if (Store.AppByTargetPath(expanded) is not null)
        {
            throw new ArchiveError("This folder is already listed in Installed Programs.");
        }

        var baseName = Path.GetFileName(expanded);
        var inOpt = IsManagedInOptRoot(expanded);
        var norm = Normalizer.Normalize(baseName);

        string folderName;
        if (inOpt)
        {
            if (!Normalizer.IsValidFolderName(baseName))
            {
                throw new ArchiveError($"Invalid target folder name: {baseName}");
            }

            if (Store.App(baseName) is not null)
            {
                throw new ArchiveError($"A program with folder name '{baseName}' is already registered.");
            }

            folderName = baseName;
        }
        else
        {
            var seed = Normalizer.IsValidFolderName(norm.FolderName)
                ? norm.FolderName
                : Normalizer.SanitizeSlug(baseName);
            if (string.IsNullOrEmpty(seed) || !Normalizer.IsValidFolderName(seed))
            {
                seed = "program";
            }

            folderName = Store.UniqueFolderName(seed);
        }

        var existingDesktop = desktopManager.FindExistingLauncherFor(expanded, folderName);
        var parsedExisting = existingDesktop is not null ? desktopManager.ParseDesktopFile(existingDesktop) : null;
        var includedDesktop = parsedExisting is not null ? null : desktopManager.FindIncludedDesktopFiles(expanded).FirstOrDefault();

        string displayName;
        if (parsedExisting is not null && !string.IsNullOrWhiteSpace(parsedExisting.Name))
        {
            displayName = parsedExisting.Name.Trim();
        }
        else if (includedDesktop is not null && !string.IsNullOrWhiteSpace(includedDesktop.Name))
        {
            displayName = includedDesktop.Name.Trim();
        }
        else
        {
            displayName = norm.DisplayName;
        }

        string? iconPath = null;
        if (parsedExisting is not null && !string.IsNullOrEmpty(parsedExisting.Icon))
        {
            iconPath = desktopManager.ResolveDesktopIcon(parsedExisting.Icon, expanded);
        }
        else if (includedDesktop is not null && !string.IsNullOrEmpty(includedDesktop.Icon))
        {
            iconPath = desktopManager.ResolveDesktopIcon(includedDesktop.Icon, expanded);
        }

        iconPath ??= desktopManager.FindIcons(expanded, folderName).FirstOrDefault();

        var existingSymlinks = symlinkManager.DiscoverExecutables(expanded)
            .Where(e => e.AlreadyLinked)
            .Select(e => e.SymlinkPath)
            .ToList();

        DateTimeOffset installedAt;
        try
        {
            installedAt = new DateTimeOffset(Directory.GetLastWriteTimeUtc(expanded), TimeSpan.Zero);
        }
        catch
        {
            installedAt = effectiveNow;
        }

        return Store.RecordExisting(
            folderName: folderName,
            normalizedName: norm.FolderName,
            displayName: displayName,
            targetPath: expanded,
            version: norm.DetectedVersion,
            desktopFilePath: existingDesktop,
            iconPath: iconPath,
            symlinks: existingSymlinks,
            rememberMapping: inOpt,
            installedAt: installedAt,
            now: effectiveNow);
    }

    public string BackupPathFor(string folderName, DateTimeOffset? now = null)
    {
        var utc = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var dateStr = utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var candidate = Path.Combine(OptRoot, $"{folderName}.bak.{dateStr}");
        if (!UnixFs.PathExistsOrSymlink(candidate))
        {
            return candidate;
        }

        var timeStr = utc.ToString("HHmmss", CultureInfo.InvariantCulture);
        var candidateWithTime = Path.Combine(OptRoot, $"{folderName}.bak.{dateStr}-{timeStr}");
        if (!UnixFs.PathExistsOrSymlink(candidateWithTime))
        {
            return candidateWithTime;
        }

        return Path.Combine(OptRoot, $"{folderName}.bak.{dateStr}-{timeStr}{Environment.ProcessId % 100}");
    }

    public string StagingPathFor(string folderName) =>
        Path.Combine(OptRoot, $"{folderName}.installing.{Environment.ProcessId}");

    public List<BackupInfo> ListBackups(string? folderName = null, DateTimeOffset? now = null)
    {
        if (!UnixFs.SafeDirectoryExists(OptRoot))
        {
            return [];
        }

        var utcNow = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var cutoff = utcNow - BackupRetention;
        var backups = new List<BackupInfo>();

        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(OptRoot);
        }
        catch
        {
            return [];
        }

        foreach (var fullPath in children)
        {
            try
            {
                var entry = Path.GetFileName(fullPath);
                var match = BackupPattern().Match(entry);
                if (!match.Success)
                {
                    continue;
                }

                var baseName = match.Groups[1].Value;
                if (folderName is not null && baseName != folderName)
                {
                    continue;
                }

                if (!UnixFs.SafeDirectoryExists(fullPath))
                {
                    continue;
                }

                var timeStr = match.Groups[3].Success ? match.Groups[3].Value : null;
                var created = ParseBackupTime(match.Groups[2].Value, timeStr, fullPath);
                backups.Add(new BackupInfo(
                    FolderName: baseName,
                    Path: fullPath,
                    Name: entry,
                    CreatedAt: created,
                    Expired: created < cutoff));
            }
            catch
            {
            }
        }

        return backups.OrderByDescending(b => b.CreatedAt).ToList();
    }

    public List<BackupInfo> ExpiredBackups(DateTimeOffset? now = null) =>
        ListBackups(null, now).Where(b => b.Expired).ToList();

    public InstallResult Install(ArchiveInfo info, string folderName, DateTimeOffset? now = null, bool skipAppArmorProfile = false)
    {
        if (info.OmittedAppArmorProfile is { } profile && !skipAppArmorProfile)
        {
            throw new ArchiveError($"Import omits {profile}. The application may not start without this AppArmor profile. Confirm with --skip-apparmor-profile.");
        }
        if (!Normalizer.IsValidFolderName(folderName))
        {
            throw new ArchiveError($"Invalid target folder name: {folderName}");
        }

        var effectiveNow = now ?? DateTimeOffset.UtcNow;
        var target = TargetPathFor(folderName);
        var overwritten = UnixFs.PathExistsOrSymlink(target);
        var backup = overwritten ? BackupPathFor(folderName, effectiveNow) : null;
        var staging = StagingPathFor(folderName);
        var expired = ExpiredBackups(effectiveNow).Select(b => b.Path).ToList();

        Runner.RunInstall(
            archivePath: info.ArchivePath,
            targetPath: target,
            stagingPath: staging,
            backupPath: backup,
            singleRootDir: info.SingleRootDir,
            expiredBackups: expired,
            acceptedProfile: skipAppArmorProfile ? info.OmittedAppArmorProfile : null);

        return FinalizeInstall(info, folderName, target, overwritten, backup, expired, effectiveNow);
    }

    public InstallResult InstallBuiltDirectory(
        ArchiveInfo info,
        string folderName,
        string sourceDir,
        DateTimeOffset? now = null)
    {
        if (!Normalizer.IsValidFolderName(folderName))
        {
            throw new ArchiveError($"Invalid target folder name: {folderName}");
        }

        var effectiveNow = now ?? DateTimeOffset.UtcNow;
        var target = TargetPathFor(folderName);
        var overwritten = UnixFs.PathExistsOrSymlink(target);
        var backup = overwritten ? BackupPathFor(folderName, effectiveNow) : null;
        var staging = StagingPathFor(folderName);
        var expired = ExpiredBackups(effectiveNow).Select(b => b.Path).ToList();

        Runner.RunInstallDirectory(
            sourceDir: sourceDir,
            targetPath: target,
            stagingPath: staging,
            backupPath: backup,
            expiredBackups: expired);

        return FinalizeInstall(info, folderName, target, overwritten, backup, expired, effectiveNow);
    }

    private InstallResult FinalizeInstall(
        ArchiveInfo info,
        string folderName,
        string target,
        bool overwritten,
        string? backup,
        List<string> expired,
        DateTimeOffset now)
    {
        string display;
        if (Store.App(folderName) is { } existing)
        {
            display = existing.DisplayName;
        }
        else if (folderName == info.NormalizedName)
        {
            display = info.DisplayName;
        }
        else
        {
            display = Normalizer.Normalize(folderName).DisplayName;
        }

        var record = Store.RecordInstall(
            folderName: folderName,
            normalizedName: info.NormalizedName,
            displayName: display,
            targetPath: target,
            archiveName: info.ArchiveName,
            version: info.DetectedVersion,
            overwritten: overwritten,
            backupPath: backup,
            now: now);

        if (expired.Count > 0)
        {
            Store.RecordBackupCleanup(expired, "*", now);
        }

        return new InstallResult(
            FolderName: folderName,
            TargetPath: target,
            Overwritten: overwritten,
            BackupPath: backup,
            CleanedBackups: expired,
            AppRecord: record);
    }

    public string Rollback(string folderName, BackupInfo backup, DateTimeOffset? now = null)
    {
        if (!Normalizer.IsValidFolderName(folderName))
        {
            throw new ArchiveError($"Invalid folder name: {folderName}");
        }

        var effectiveNow = now ?? DateTimeOffset.UtcNow;
        var target = TargetPathFor(folderName);
        var stash = BackupPathFor(folderName, effectiveNow);
        Runner.RunRollback(target, backup.Path, stash);
        Store.RecordRollback(folderName, backup.Path, stash, effectiveNow);
        return stash;
    }

    public void DeleteBackups(IReadOnlyList<BackupInfo> backups, string folderName = "*", DateTimeOffset? now = null)
    {
        if (backups.Count == 0)
        {
            return;
        }

        var paths = backups.Select(b => b.Path).ToList();
        Runner.RunRemovePaths(paths);
        Store.RecordBackupCleanup(paths, folderName, now);
    }

    public List<BackupInfo> CleanupExpiredBackups(DateTimeOffset? now = null)
    {
        var expired = ExpiredBackups(now);
        DeleteBackups(expired, "*", now);
        return expired;
    }

    public void Uninstall(
        string folderName,
        bool removeBackups = true,
        bool removeFiles = true,
        bool allowManualDelete = false,
        string? homeDir = null,
        DateTimeOffset? now = null)
    {
        if (!Normalizer.IsValidFolderName(folderName))
        {
            throw new ArchiveError($"Invalid folder name: {folderName}");
        }

        var effectiveNow = now ?? DateTimeOffset.UtcNow;
        var effectiveHome = homeDir ?? UnixFs.HomeDir;
        var record = Store.App(folderName);
        var target = record?.TargetPath ?? TargetPathFor(folderName);
        var inOpt = IsManagedInOptRoot(target);
        var underOpt = IsUnderOptRoot(target);
        var deletedFiles = false;

        if (removeFiles)
        {
            if (inOpt || (allowManualDelete && underOpt))
            {
                var optPaths = new List<string>();
                if (UnixFs.PathExistsOrSymlink(target))
                {
                    optPaths.Add(target);
                }

                if (removeBackups && inOpt)
                {
                    foreach (var b in ListBackups(folderName, effectiveNow))
                    {
                        optPaths.Add(b.Path);
                    }
                }

                if (optPaths.Count > 0)
                {
                    Runner.RunRemovePaths(optPaths);
                    deletedFiles = true;
                }
            }
            else if (allowManualDelete && IsSafeUserDeletablePath(target, effectiveHome))
            {
                if (UnixFs.PathExistsOrSymlink(target) && !UnixFs.IsSymlink(target))
                {
                    UnixFs.DeleteRecursively(target);
                    deletedFiles = true;
                }
            }
        }

        if (record is not null)
        {
            if (record.Symlinks.Count > 0)
            {
                Runner.RunSyncSymlinks([], record.Symlinks);
            }

            if (record.DesktopFilePath is { } desktop && UnixFs.SafeFileExists(desktop))
            {
                var desktopDir = Path.GetDirectoryName(desktop) ?? string.Empty;
                var canRemoveDesktop = allowManualDelete
                    ? UnixFs.IsWritable(desktop) || UnixFs.IsWritable(desktopDir)
                    : removeFiles || Path.GetFileName(desktop).StartsWith("archive-installer-", StringComparison.Ordinal);

                if (canRemoveDesktop)
                {
                    try
                    {
                        File.Delete(desktop);
                    }
                    catch
                    {
                    }

                    try
                    {
                        var updater = UnixFs.FindExecutable("update-desktop-database");
                        if (updater is not null)
                        {
                            SubprocessOutput.Run([updater, "-q", desktopDir], CLocaleEnv);
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }

        string details;
        if (!removeFiles || (!inOpt && !deletedFiles))
        {
            details = "Removed from list";
        }
        else if (allowManualDelete)
        {
            details = "Deleted manually added program";
        }
        else if (removeBackups)
        {
            details = "Removed program and backups";
        }
        else
        {
            details = "Removed program";
        }

        Store.RecordUninstall(folderName, details, effectiveNow);
    }

    public void RemoveFromList(string folderName, DateTimeOffset? now = null)
    {
        if (!Normalizer.IsValidFolderName(folderName))
        {
            throw new ArchiveError($"Invalid folder name: {folderName}");
        }

        var record = Store.App(folderName);
        Store.RecordRemovedFromList(folderName, record?.TargetPath, now);
    }

    public ulong? FreeSpaceBytes()
    {
        try
        {
            var checkPath = UnixFs.SafeDirectoryExists(OptRoot) ? OptRoot : "/";
            var df = UnixFs.FindExecutable("df") ?? "/usr/bin/df";
            var res = SubprocessOutput.Run([df, "-B1", "--output=avail", checkPath], CLocaleEnv);
            if (!res.Success)
            {
                return null;
            }

            var last = res.Stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            return ulong.TryParse(last, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset ParseBackupTime(string dateStr, string? timeStr, string fullPath)
    {
        try
        {
            if (timeStr is not null)
            {
                return DateTimeOffset.ParseExact(
                    $"{dateStr} {timeStr}",
                    "yyyy-MM-dd HHmmss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            }

            var parsed = DateTimeOffset.ParseExact(
                dateStr,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            var mtime = new DateTimeOffset(Directory.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero);
            return mtime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == dateStr ? mtime : parsed;
        }
        catch
        {
            try
            {
                return new DateTimeOffset(Directory.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero);
            }
            catch
            {
                return DateTimeOffset.UtcNow;
            }
        }
    }
}
