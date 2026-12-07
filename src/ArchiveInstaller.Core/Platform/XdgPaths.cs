namespace ArchiveInstaller.Core.Platform;

/// <summary>
/// Resolves user XDG data directories consistently across native, AppImage,
/// CLI, and Flatpak runtimes.
/// </summary>
public static class XdgPaths
{
    public const string AppDataDirName = VersionInfo.AppId;

    public static bool IsSandboxed() => File.Exists("/.flatpak-info");

    public static string HostDataHome(
        bool? sandboxed = null,
        string? envXdgDataHome = null,
        string? homeDir = null,
        bool envProvided = false)
    {
        var isSandboxed = sandboxed ?? IsSandboxed();
        var xdg = envProvided ? envXdgDataHome : Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var home = homeDir ?? UnixFs.HomeDir;

        if (!string.IsNullOrEmpty(xdg))
        {
            if (!isSandboxed || !IsFlatpakSandboxDataDir(xdg))
            {
                return xdg;
            }
        }

        return Path.Combine(home, ".local", "share");
    }

    public static string? LegacyFlatpakDataDir(
        bool? sandboxed = null,
        string? envXdgDataHome = null,
        bool envProvided = false)
    {
        var isSandboxed = sandboxed ?? IsSandboxed();
        if (!isSandboxed)
        {
            return null;
        }

        var xdg = envProvided ? envXdgDataHome : Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(xdg) || !IsFlatpakSandboxDataDir(xdg))
        {
            return null;
        }

        return Path.Combine(xdg, AppDataDirName);
    }

    private static bool IsFlatpakSandboxDataDir(string path)
    {
        var expanded = Path.GetFullPath(path);
        return expanded.Contains("/.var/app/", StringComparison.Ordinal);
    }
}
