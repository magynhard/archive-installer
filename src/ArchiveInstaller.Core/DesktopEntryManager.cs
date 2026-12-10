using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;

namespace ArchiveInstaller.Core;

public sealed record ParsedDesktopFile(
    string SourcePath,
    string Name,
    string Comment,
    string ExecLine,
    string Icon,
    IReadOnlyList<string> Categories,
    bool Terminal,
    string StartupWmClass = "",
    string WorkDir = "",
    bool NoDisplay = false,
    bool Hidden = false);

public sealed record DesktopEntryConfig(
    string DisplayName,
    string ExecPath,
    string? IconPath,
    IReadOnlyList<string> Categories,
    string Comment = "",
    bool Terminal = false,
    string? StartupWmClass = null,
    string? IncludedDesktopSource = null);

public sealed partial class DesktopEntryManager
{
    public static readonly string[] StandardCategories =
    [
        "Utility",
        "Development",
        "Graphics",
        "Network",
        "AudioVideo",
        "Office",
        "System",
        "Game",
        "Education",
        "Science",
    ];

    public static readonly HashSet<string> IconExtensions = new(StringComparer.Ordinal)
    {
        ".svg", ".png", ".xpm", ".ico",
    };

    private static readonly Dictionary<string, string> CLocaleEnv = new()
    {
        ["LC_ALL"] = "C",
        ["LANG"] = "C",
    };

    [GeneratedRegex(@"^(?:google-)?(?:chrome|chromium|msedge|brave|vivaldi|opera)-[a-z0-9]{16,}-.+\.desktop$", RegexOptions.IgnoreCase)]
    private static partial Regex PwaFilenameRegex();

    [GeneratedRegex(@"(?:^|\s)--app-id(?:=|\s)")]
    private static partial Regex PwaAppIdRegex();

    [GeneratedRegex(@"(?:^|\s)--app(?:=|\s)")]
    private static partial Regex PwaAppRegex();

    [GeneratedRegex(@"(?:^|\s)--application-mode(?:\s|$)")]
    private static partial Regex PwaApplicationModeRegex();

    [GeneratedRegex(@"(?:^|\s)--ssb(?:\s|$)")]
    private static partial Regex PwaSsbRegex();

    [GeneratedRegex(@"(?:^|\s|/)firefoxpwa(?:\s|$)")]
    private static partial Regex PwaFirefoxRegex();

    [GeneratedRegex(@"[\r\n]+")]
    private static partial Regex NewlineRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public string ApplicationsDir { get; }
    public string IconsDir { get; }

    public static string DefaultApplicationsDir() =>
        Path.Combine(XdgPaths.HostDataHome(), "applications");

    public static string DefaultIconsDir() =>
        Path.Combine(XdgPaths.HostDataHome(), "icons", "archive-installer");

    public DesktopEntryManager(string? applicationsDir = null, string? iconsDir = null)
    {
        ApplicationsDir = applicationsDir ?? DefaultApplicationsDir();
        IconsDir = iconsDir ?? DefaultIconsDir();
    }

    public string DesktopFilePathFor(string folderName)
    {
        var slug = Normalizer.SanitizeSlug(folderName);
        if (string.IsNullOrEmpty(slug))
        {
            slug = "application";
        }

        return Path.Combine(ApplicationsDir, $"archive-installer-{slug}.desktop");
    }

    public string? ExistingDesktopFile(string folderName, string? trackedPath = null)
    {
        if (!string.IsNullOrEmpty(trackedPath) && UnixFs.SafeFileExists(trackedPath))
        {
            return trackedPath;
        }

        var defaultPath = DesktopFilePathFor(folderName);
        return UnixFs.SafeFileExists(defaultPath) ? defaultPath : null;
    }

    public bool IsManagedDesktopFile(string path) =>
        Path.GetDirectoryName(path) == ApplicationsDir &&
        Path.GetFileName(path).StartsWith("archive-installer-", StringComparison.Ordinal);

    public string? FindExistingLauncherFor(string installDir, string folderName) =>
        FindExistingLaunchers([(installDir, folderName)]).GetValueOrDefault(installDir);

    public Dictionary<string, string> FindExistingLaunchers(IReadOnlyList<(string InstallDir, string FolderName)> folders)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        var remaining = new List<(string InstallDir, string FolderName, List<string> Roots)>();

        foreach (var (installDir, folderName) in folders)
        {
            var managed = ExistingDesktopFile(folderName);
            if (managed is not null)
            {
                results[installDir] = managed;
                continue;
            }

            var roots = new List<string> { installDir.TrimEnd('/') };
            var real = UnixFs.ResolveRealPath(installDir)?.TrimEnd('/');
            if (!string.IsNullOrEmpty(real) && !roots.Contains(real, StringComparer.Ordinal))
            {
                roots.Add(real);
            }

            remaining.Add((installDir, folderName, roots));
        }

        if (remaining.Count == 0)
        {
            return results;
        }

        var execTargetCache = new Dictionary<string, (string? Resolved, string? WrapperContent)>(StringComparer.Ordinal);
        foreach (var appsDir in SearchApplicationDirs())
        {
            if (remaining.Count == 0)
            {
                break;
            }

            if (!UnixFs.SafeDirectoryExists(appsDir))
            {
                continue;
            }

            List<string> entries;
            try
            {
                entries = Directory.EnumerateFiles(appsDir)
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
                if (remaining.Count == 0)
                {
                    break;
                }

                if (!entry.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var full = Path.Combine(appsDir, entry);
                if (!UnixFs.SafeFileExists(full))
                {
                    continue;
                }

                var parsed = ParseDesktopFile(full);
                if (parsed is null || parsed.NoDisplay || parsed.Hidden || IsPwaDesktopEntry(parsed))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(parsed.ExecLine) && string.IsNullOrEmpty(parsed.WorkDir))
                {
                    continue;
                }

                remaining.RemoveAll(item =>
                {
                    if (ExecReferencesDir(parsed.ExecLine, item.Roots, execTargetCache) ||
                        PathMatchesDir(parsed.WorkDir, item.Roots))
                    {
                        results[item.InstallDir] = full;
                        return true;
                    }

                    return false;
                });
            }
        }

        return results;
    }

    public bool IsPwaDesktopEntry(ParsedDesktopFile parsed)
    {
        var baseName = Path.GetFileName(parsed.SourcePath);
        if (PwaFilenameRegex().IsMatch(baseName))
        {
            return true;
        }

        var wm = parsed.StartupWmClass.Trim().ToLowerInvariant();
        if (wm.StartsWith("crx_", StringComparison.Ordinal) || wm.StartsWith("webapp-", StringComparison.Ordinal))
        {
            return true;
        }

        var execLower = parsed.ExecLine.ToLowerInvariant();
        return PwaAppIdRegex().IsMatch(execLower) ||
               PwaAppRegex().IsMatch(execLower) ||
               PwaApplicationModeRegex().IsMatch(execLower) ||
               PwaSsbRegex().IsMatch(execLower) ||
               PwaFirefoxRegex().IsMatch(execLower);
    }

    public string? ResolveDesktopIcon(string iconValue, string installDir)
    {
        var cleaned = iconValue.Trim().Trim('"').Trim('\'');
        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

        if (cleaned.StartsWith("~/", StringComparison.Ordinal))
        {
            cleaned = Path.Combine(UnixFs.HomeDir, cleaned[2..]);
        }

        if (cleaned.StartsWith('/') && UnixFs.SafeFileExists(cleaned))
        {
            return cleaned;
        }

        var relBase = cleaned.TrimStart('.', '/');
        var relCandidates = new List<string>();
        var relExt = Path.GetExtension(relBase).ToLowerInvariant();
        if (IconExtensions.Contains(relExt))
        {
            relCandidates.Add(Path.Combine(installDir, relBase));
        }
        else if (string.IsNullOrEmpty(relExt))
        {
            foreach (var ext in new[] { ".svg", ".png", ".xpm", ".ico" })
            {
                relCandidates.Add(Path.Combine(installDir, $"{relBase}{ext}"));
            }
        }

        var foundRel = relCandidates.FirstOrDefault(UnixFs.SafeFileExists);
        if (foundRel is not null)
        {
            return foundRel;
        }

        if (!cleaned.Contains('/'))
        {
            var iconSearchRoots = new List<string> { IconsDir };
            if (ApplicationsDir == DefaultApplicationsDir())
            {
                var homeIcons = Path.Combine(XdgPaths.HostDataHome(), "icons");
                iconSearchRoots.Add(homeIcons);
                iconSearchRoots.Add("/usr/share/pixmaps");
                iconSearchRoots.Add("/usr/local/share/pixmaps");
                foreach (var sz in new[] { "scalable", "512x512", "256x256", "128x128", "64x64", "48x48" })
                {
                    iconSearchRoots.Add(Path.Combine(homeIcons, "hicolor", sz, "apps"));
                    iconSearchRoots.Add(Path.Combine("/usr/share/icons/hicolor", sz, "apps"));
                }
            }

            string[] exts = string.IsNullOrEmpty(Path.GetExtension(cleaned))
                ? [".svg", ".png", ".xpm", ".ico"]
                : [string.Empty];

            foreach (var root in iconSearchRoots)
            {
                foreach (var ext in exts)
                {
                    var candidate = Path.Combine(root, $"{cleaned}{ext}");
                    if (UnixFs.SafeFileExists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return cleaned;
        }

        return null;
    }

    public List<ParsedDesktopFile> FindIncludedDesktopFiles(string installDir)
    {
        if (!UnixFs.SafeDirectoryExists(installDir))
        {
            return [];
        }

        var results = new List<ParsedDesktopFile>();
        WalkFiles(installDir, maxDepth: 4, maxEntries: 2000, (path, _) =>
        {
            if (!path.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var parsed = ParseDesktopFile(path);
            if (parsed is not null)
            {
                results.Add(parsed);
            }
        });

        results.Sort((a, b) => string.CompareOrdinal(a.SourcePath, b.SourcePath));
        return results;
    }

    public List<string> FindIcons(string installDir, string folderName, int maxDepth = 5, int maxEntries = 2500)
    {
        if (!UnixFs.SafeDirectoryExists(installDir))
        {
            return [];
        }

        var relativeIcons = new List<string>();
        var prefix = installDir.EndsWith('/') ? installDir : installDir + "/";

        WalkFiles(installDir, maxDepth, maxEntries, (path, size) =>
        {
            if (size == 0 || size > 1_048_576UL)
            {
                return;
            }

            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (!IconExtensions.Contains(ext) || !UnixFs.IsReadable(path))
            {
                return;
            }

            var rel = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
            var lowerRel = rel.ToLowerInvariant();
            if (lowerRel.Contains("node_modules/", StringComparison.Ordinal) ||
                lowerRel.Contains("/tests/", StringComparison.Ordinal))
            {
                return;
            }

            relativeIcons.Add(rel);
        });

        var ranked = ArchiveInspector.RankIcons(relativeIcons, folderName)
            .Take(18)
            .Select(rel => Path.Combine(installDir, rel))
            .ToList();

        if (ranked.Count == 0)
        {
            var asarPaths = AsarReader.LocateAsars(installDir);
            if (asarPaths.Count > 0)
            {
                var slug = Normalizer.SanitizeSlug(folderName);
                if (string.IsNullOrEmpty(slug))
                {
                    slug = "app";
                }

                var cacheDir = Path.Combine(UnixFs.TempDir, "archive-installer-asar-icons", slug);
                ranked = AsarReader.ExtractIconCandidates(asarPaths, folderName, cacheDir);
            }
        }

        return ranked;
    }

    public ParsedDesktopFile? ParseDesktopFile(string path)
    {
        try
        {
            if (!UnixFs.SafeFileExists(path) || new FileInfo(path).Length > 262_144)
            {
                return null;
            }

            var inEntry = false;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                {
                    continue;
                }

                if (line.StartsWith('['))
                {
                    inEntry = line == "[Desktop Entry]";
                    continue;
                }

                if (!inEntry)
                {
                    continue;
                }

                var eqIdx = line.IndexOf('=');
                if (eqIdx > 0)
                {
                    var key = line[..eqIdx].Trim();
                    var value = line[(eqIdx + 1)..].Trim();
                    fields.TryAdd(key, value);
                }
            }

            if (fields.Count == 0)
            {
                return null;
            }

            var cats = (fields.GetValueOrDefault("Categories") ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim())
                .Where(c => c.Length > 0)
                .ToList();

            return new ParsedDesktopFile(
                SourcePath: path,
                Name: fields.GetValueOrDefault("Name") ?? string.Empty,
                Comment: fields.GetValueOrDefault("Comment") ?? string.Empty,
                ExecLine: fields.GetValueOrDefault("Exec") ?? string.Empty,
                Icon: fields.GetValueOrDefault("Icon") ?? string.Empty,
                Categories: cats,
                Terminal: string.Equals(fields.GetValueOrDefault("Terminal"), "true", StringComparison.OrdinalIgnoreCase),
                StartupWmClass: fields.GetValueOrDefault("StartupWMClass") ?? string.Empty,
                WorkDir: fields.GetValueOrDefault("Path") ?? string.Empty,
                NoDisplay: string.Equals(fields.GetValueOrDefault("NoDisplay"), "true", StringComparison.OrdinalIgnoreCase),
                Hidden: string.Equals(fields.GetValueOrDefault("Hidden"), "true", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    public string? DetectStartupWmClass(
        string installDir,
        string? execPath = null,
        string folderName = "",
        ParsedDesktopFile? includedDesktop = null,
        IReadOnlyList<ParsedDesktopFile>? includedDesktops = null)
    {
        if (includedDesktop is not null && !string.IsNullOrWhiteSpace(includedDesktop.StartupWmClass))
        {
            return includedDesktop.StartupWmClass.Trim();
        }

        foreach (var desktop in includedDesktops ?? FindIncludedDesktopFiles(installDir))
        {
            if (!string.IsNullOrWhiteSpace(desktop.StartupWmClass))
            {
                return desktop.StartupWmClass.Trim();
            }
        }

        // Electron / VS Code-based apps
        if (ReadJsonField(Path.Combine(installDir, "resources", "app", "product.json"), ["applicationName", "linuxIconName", "nameShort"]) is { } wm1)
        {
            return wm1;
        }

        if (ReadJsonField(Path.Combine(installDir, "resources", "app", "package.json"), ["name", "productName"]) is { } wm2)
        {
            return wm2;
        }

        if (ReadJsonField(Path.Combine(installDir, "package.json"), ["name", "productName"]) is { } wm3)
        {
            return wm3;
        }

        foreach (var asarPath in AsarReader.LocateAsars(installDir))
        {
            if (ReadJsonFieldFromText(AsarReader.ReadText(asarPath, "product.json"), ["applicationName", "linuxIconName", "nameShort"]) is { } wm4)
            {
                return wm4;
            }

            if (ReadJsonFieldFromText(AsarReader.ReadText(asarPath, "package.json"), ["name", "productName"]) is { } wm5)
            {
                return wm5;
            }
        }

        if (!string.IsNullOrWhiteSpace(execPath))
        {
            var firstToken = WhitespaceRegex().Split(execPath.Trim(), 2)[0].Trim('"').Trim('\'');
            var baseName = Path.GetFileName(firstToken);
            foreach (var ext in new[] { ".sh", ".bin", ".AppImage", ".appimage", ".py", ".run" })
            {
                if (baseName.EndsWith(ext, StringComparison.Ordinal) && baseName.Length > ext.Length)
                {
                    baseName = baseName[..(baseName.Length - ext.Length)];
                    break;
                }
            }

            if (!string.IsNullOrEmpty(baseName))
            {
                return baseName;
            }
        }

        var trimmedFolder = folderName.Trim();
        return string.IsNullOrEmpty(trimmedFolder) ? null : trimmedFolder;
    }

    public string InstallIncludedDesktop(
        string folderName,
        string installDir,
        string sourceDesktopPath,
        string? fallbackExec = null,
        string? fallbackIcon = null)
    {
        var parsed = ParseDesktopFile(sourceDesktopPath)
            ?? throw new ArchiveError($"Could not parse desktop file: {sourceDesktopPath}");

        var debianLauncher = Path.GetRelativePath(installDir, sourceDesktopPath)
            .StartsWith("debian-integration/applications/", StringComparison.Ordinal);
        var rewrittenExec = RewriteExecLine(parsed.ExecLine, installDir, fallbackExec, debianLauncher);
        var rewrittenIcon = RewriteIconValue(parsed.Icon, installDir, fallbackIcon);
        var wmClass = DetectStartupWmClass(installDir, rewrittenExec, folderName, parsed);

        var lines = new List<string>();
        var inEntry = false;
        var wroteExec = false;
        var wrotePath = false;
        var wroteIcon = false;
        var wroteWmClass = false;

        foreach (var rawLine in File.ReadLines(sourceDesktopPath))
        {
            var stripped = rawLine.Trim();
            if (stripped.StartsWith('['))
            {
                if (inEntry)
                {
                    AppendMissingDesktopFields(lines, installDir, rewrittenExec, rewrittenIcon, wmClass, wroteExec, wrotePath, wroteIcon, wroteWmClass);
                }

                inEntry = stripped == "[Desktop Entry]";
                lines.Add(rawLine);
                continue;
            }

            if (inEntry)
            {
                var eqIdx = stripped.IndexOf('=');
                if (eqIdx > 0)
                {
                    var key = stripped[..eqIdx].Trim();
                    var val = stripped[(eqIdx + 1)..].Trim();
                    switch (key)
                    {
                        case "Exec":
                            lines.Add($"Exec={rewrittenExec}");
                            wroteExec = true;
                            continue;
                        case "Path":
                            lines.Add(val.StartsWith('/') && UnixFs.SafeDirectoryExists(val)
                                ? rawLine
                                : $"Path={SanitizeDesktopValue(installDir)}");
                            wrotePath = true;
                            continue;
                        case "Icon" when !string.IsNullOrEmpty(rewrittenIcon):
                            lines.Add($"Icon={rewrittenIcon}");
                            wroteIcon = true;
                            continue;
                        case "StartupWMClass":
                            wroteWmClass = true;
                            break;
                        case "TryExec":
                            continue;
                    }
                }
            }

            lines.Add(rawLine);
        }

        if (inEntry)
        {
            AppendMissingDesktopFields(lines, installDir, rewrittenExec, rewrittenIcon, wmClass, wroteExec, wrotePath, wroteIcon, wroteWmClass);
        }

        return WriteDesktopFile(folderName, string.Join('\n', lines) + "\n");
    }

    private static void AppendMissingDesktopFields(
        List<string> lines,
        string installDir,
        string rewrittenExec,
        string? rewrittenIcon,
        string? wmClass,
        bool wroteExec,
        bool wrotePath,
        bool wroteIcon,
        bool wroteWmClass)
    {
        if (!wroteExec && !string.IsNullOrEmpty(rewrittenExec))
        {
            lines.Add($"Exec={rewrittenExec}");
        }

        if (!wrotePath)
        {
            lines.Add($"Path={SanitizeDesktopValue(installDir)}");
        }

        if (!wroteIcon && !string.IsNullOrEmpty(rewrittenIcon))
        {
            lines.Add($"Icon={rewrittenIcon}");
        }

        if (!wroteWmClass && !string.IsNullOrEmpty(wmClass))
        {
            lines.Add($"StartupWMClass={SanitizeDesktopValue(wmClass)}");
        }
    }

    public string CreateDesktopEntry(string folderName, string installDir, DesktopEntryConfig config)
    {
        var iconValue = ResolveIconForInstall(folderName, installDir, config.IconPath);
        var execValue = QuoteExecPath(config.ExecPath);
        var cats = config.Categories.Where(c => !string.IsNullOrEmpty(c)).ToList();
        if (cats.Count == 0)
        {
            cats.Add("Utility");
        }

        var wmClass = config.StartupWmClass?.Trim();
        if (string.IsNullOrEmpty(wmClass))
        {
            wmClass = DetectStartupWmClass(installDir, config.ExecPath, folderName);
        }

        var sb = new StringBuilder();
        sb.AppendLine("[Desktop Entry]");
        sb.AppendLine("Type=Application");
        sb.Append("Name=").AppendLine(SanitizeDesktopValue(config.DisplayName));
        if (!string.IsNullOrWhiteSpace(config.Comment))
        {
            sb.Append("Comment=").AppendLine(SanitizeDesktopValue(config.Comment));
        }

        sb.Append("Exec=").AppendLine(execValue);
        sb.Append("Path=").AppendLine(SanitizeDesktopValue(installDir));
        if (!string.IsNullOrEmpty(iconValue))
        {
            sb.Append("Icon=").AppendLine(SanitizeDesktopValue(iconValue));
        }

        sb.Append("Terminal=").AppendLine(config.Terminal ? "true" : "false");
        sb.Append("Categories=").Append(string.Join(';', cats)).AppendLine(";");
        sb.AppendLine("StartupNotify=true");
        if (!string.IsNullOrEmpty(wmClass))
        {
            sb.Append("StartupWMClass=").AppendLine(SanitizeDesktopValue(wmClass));
        }

        return WriteDesktopFile(folderName, sb.ToString());
    }

    public void RemoveDesktopEntry(string? path)
    {
        if (string.IsNullOrEmpty(path) || !UnixFs.SafeFileExists(path))
        {
            return;
        }

        File.Delete(path);
        RefreshDesktopDatabase();
    }

    public string? ResolveIconForInstall(string folderName, string installDir, string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath))
        {
            return null;
        }

        var cleaned = iconPath.Trim();
        if (!UnixFs.SafeFileExists(cleaned))
        {
            return cleaned;
        }

        var expandedIcon = Path.GetFullPath(cleaned);
        var expandedInstall = Path.GetFullPath(installDir);
        if (expandedIcon.StartsWith(expandedInstall.TrimEnd('/') + "/", StringComparison.Ordinal))
        {
            return expandedIcon;
        }

        Directory.CreateDirectory(IconsDir);
        var ext = Path.GetExtension(expandedIcon).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext))
        {
            ext = ".png";
        }

        var slug = Normalizer.SanitizeSlug(folderName);
        var dest = Path.Combine(IconsDir, $"{slug}{ext}");
        File.Copy(expandedIcon, dest, overwrite: true);
        return dest;
    }

    private string WriteDesktopFile(string folderName, string content)
    {
        Directory.CreateDirectory(ApplicationsDir);
        var target = DesktopFilePathFor(folderName);
        File.WriteAllText(target, content);
        try
        {
            UnixFs.SetFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        catch
        {
        }

        RefreshDesktopDatabase();
        return target;
    }

    private void RefreshDesktopDatabase()
    {
        try
        {
            var updater = UnixFs.FindExecutable("update-desktop-database");
            if (updater is not null)
            {
                SubprocessOutput.Run([updater, "-q", ApplicationsDir], CLocaleEnv);
            }
        }
        catch
        {
        }
    }

    private static string? ReadJsonField(string path, string[] keys)
    {
        try
        {
            return File.Exists(path) ? ReadJsonFieldFromText(File.ReadAllText(path), keys) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadJsonFieldFromText(string? text, string[] keys)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var key in keys)
            {
                if (doc.RootElement.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    var val = prop.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(val))
                    {
                        return val;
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

    private static string RewriteExecLine(string execLine, string installDir, string? fallbackExec, bool debianLauncher)
    {
        var trimmed = execLine.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return fallbackExec is not null ? QuoteExecPath(fallbackExec) : string.Empty;
        }

        var endQuote = trimmed[0] == '"' ? trimmed.IndexOf('"', 1) : -1;
        var parts = endQuote > 0
            ? new[] { trimmed[1..endQuote], trimmed[(endQuote + 1)..].TrimStart() }
            : WhitespaceRegex().Split(trimmed, 2);
        var cmd = parts[0].Trim('"').Trim('\'');
        var rest = parts.Length > 1 ? parts[1] : null;

        string resolvedCmd;
        var packagePath = cmd.Split('/', 4);
        if (debianLauncher && cmd.StartsWith("/opt/", StringComparison.Ordinal) &&
            packagePath.Length == 4 && !Path.IsPathRooted(packagePath[3]) &&
            !packagePath[3].Split('/').Contains("..") &&
            UnixFs.SafeFileExists(Path.Combine(installDir, packagePath[3])))
        {
            resolvedCmd = Path.Combine(installDir, packagePath[3]);
        }
        else if (cmd.StartsWith('/') && UnixFs.SafeFileExists(cmd))
        {
            resolvedCmd = cmd;
        }
        else
        {
            var baseName = Path.GetFileName(cmd);
            string[] candidates =
            [
                Path.Combine(installDir, cmd.TrimStart('.', '/')),
                Path.Combine(installDir, baseName),
                Path.Combine(installDir, "bin", baseName),
            ];
            resolvedCmd = candidates.FirstOrDefault(UnixFs.SafeFileExists) ?? fallbackExec ?? cmd;
        }

        var quoted = QuoteExecPath(resolvedCmd);
        return !string.IsNullOrEmpty(rest) ? $"{quoted} {rest}" : quoted;
    }

    private static string? RewriteIconValue(string icon, string installDir, string? fallbackIcon)
    {
        var trimmed = icon.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return fallbackIcon;
        }

        if (trimmed.StartsWith('/') && UnixFs.SafeFileExists(trimmed))
        {
            return trimmed;
        }

        string[] candidates =
        [
            Path.Combine(installDir, trimmed.TrimStart('.', '/')),
            Path.Combine(installDir, $"{trimmed}.svg"),
            Path.Combine(installDir, $"{trimmed}.png"),
        ];
        var found = candidates.FirstOrDefault(path =>
            IconExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()) && UnixFs.SafeFileExists(path));
        if (found is not null)
        {
            return found;
        }

        var baseNeedle = Path.GetFileNameWithoutExtension(trimmed).ToLowerInvariant();
        string? matchedIcon = null;
        WalkFiles(installDir, maxDepth: 5, maxEntries: 2500, (path, _) =>
        {
            if (matchedIcon is not null)
            {
                return;
            }

            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (!IconExtensions.Contains(ext))
            {
                return;
            }

            if (Path.GetFileNameWithoutExtension(path).Equals(baseNeedle, StringComparison.OrdinalIgnoreCase))
            {
                matchedIcon = path;
            }
        });

        return matchedIcon ?? fallbackIcon ?? trimmed;
    }

    private List<string> SearchApplicationDirs()
    {
        var dirs = new List<string> { ApplicationsDir };
        if (ApplicationsDir == DefaultApplicationsDir())
        {
            dirs.Add("/usr/local/share/applications");
            dirs.Add("/usr/share/applications");
        }

        return dirs.Distinct(StringComparer.Ordinal).ToList();
    }

    private static bool PathMatchesDir(string workDir, IReadOnlyList<string> roots)
    {
        var cleaned = workDir.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(cleaned))
        {
            return false;
        }

        return roots.Any(root =>
            !string.IsNullOrEmpty(root) &&
            (cleaned == root || cleaned.StartsWith(root + "/", StringComparison.Ordinal)));
    }

    private static bool ExecReferencesDir(
        string execLine,
        IReadOnlyList<string> roots,
        Dictionary<string, (string? Resolved, string? WrapperContent)> targetCache)
    {
        if (DirectExecMatches(execLine, roots))
        {
            return true;
        }

        var (resolved, wrapperContent) = ResolveExecTarget(execLine, targetCache);
        if (resolved is not null && PathMatchesDir(resolved, roots))
        {
            return true;
        }

        return wrapperContent is not null && DirectExecMatches(wrapperContent, roots);
    }

    private static bool DirectExecMatches(string execLine, IReadOnlyList<string> roots)
    {
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root))
            {
                continue;
            }

            var idx = execLine.IndexOf(root, StringComparison.Ordinal);
            while (idx >= 0)
            {
                var beforeOk = idx == 0 || execLine[idx - 1] is ' ' or '\t' or '"' or '\'' or '=' or '\n';
                var afterIdx = idx + root.Length;
                var afterOk = afterIdx >= execLine.Length || execLine[afterIdx] is '/' or ' ' or '\t' or '"' or '\'' or '\n' or '\r';
                if (beforeOk && afterOk)
                {
                    return true;
                }

                idx = execLine.IndexOf(root, idx + 1, StringComparison.Ordinal);
            }
        }

        return false;
    }

    private static (string? Resolved, string? WrapperContent) ResolveExecTarget(
        string execLine,
        Dictionary<string, (string? Resolved, string? WrapperContent)> cache)
    {
        var cmd = ExtractFirstExecToken(execLine);
        if (string.IsNullOrEmpty(cmd))
        {
            return (null, null);
        }

        if (cache.TryGetValue(cmd, out var cached))
        {
            return cached;
        }

        string? resolved = null;
        string? wrapperContent = null;
        try
        {
            var target = cmd.StartsWith('/') ? cmd : UnixFs.FindExecutable(cmd);
            if (target is not null)
            {
                resolved = UnixFs.ResolveRealPath(target);
                if (resolved is not null && UnixFs.SafeFileExists(resolved) && new FileInfo(resolved).Length <= 16_384)
                {
                    Span<byte> head = stackalloc byte[2];
                    int n;
                    using (var fs = File.OpenRead(resolved))
                    {
                        n = fs.Read(head);
                    }

                    if (n == 2 && head[0] == (byte)'#' && head[1] == (byte)'!')
                    {
                        wrapperContent = File.ReadAllText(resolved);
                    }
                }
            }
        }
        catch
        {
        }

        var entry = (resolved, wrapperContent);
        cache[cmd] = entry;
        return entry;
    }

    private static string? ExtractFirstExecToken(string execLine)
    {
        var s = execLine.Trim();
        if (string.IsNullOrEmpty(s))
        {
            return null;
        }

        if (s.StartsWith('"'))
        {
            var endIdx = s.IndexOf('"', 1);
            return endIdx >= 0 ? s[1..endIdx] : s[1..];
        }

        if (s.StartsWith('\''))
        {
            var endIdx = s.IndexOf('\'', 1);
            return endIdx >= 0 ? s[1..endIdx] : s[1..];
        }

        return WhitespaceRegex().Split(s, 2)[0];
    }

    private static string QuoteExecPath(string path) =>
        path.Contains(' ') ? $"\"{path.Replace("\"", "\\\"", StringComparison.Ordinal)}\"" : path;

    private static string SanitizeDesktopValue(string value) =>
        NewlineRegex().Replace(value, " ").Trim();

    private static void WalkFiles(string dir, int maxDepth, int maxEntries, Action<string, ulong> onFile)
    {
        var remaining = maxEntries;
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((dir, 0));

        while (queue.Count > 0 && remaining > 0)
        {
            var (currentDir, depth) = queue.Dequeue();
            if (depth > maxDepth)
            {
                continue;
            }

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(currentDir);
            }
            catch
            {
                continue;
            }

            foreach (var full in children)
            {
                if (remaining <= 0)
                {
                    break;
                }

                remaining--;
                try
                {
                    if (UnixFs.IsSymlink(full))
                    {
                        continue;
                    }

                    if (Directory.Exists(full))
                    {
                        if (depth < maxDepth)
                        {
                            queue.Enqueue((full, depth + 1));
                        }
                    }
                    else if (File.Exists(full))
                    {
                        onFile(full, (ulong)new FileInfo(full).Length);
                    }
                }
                catch
                {
                }
            }
        }
    }
}
