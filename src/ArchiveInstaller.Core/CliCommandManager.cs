using ArchiveInstaller.Core.Platform;

namespace ArchiveInstaller.Core;

public enum CliCommandScope
{
    None,
    User,
    System,
}

public sealed record CliCommandStatus(
    RuntimeKind Runtime,
    string? ExecTarget,
    string UserPath,
    bool UserInstalled,
    bool UserUpToDate,
    bool UserConflict,
    string SystemPath,
    bool SystemInstalled,
    bool SystemUpToDate,
    bool SystemConflict,
    bool UserBinInPath,
    bool AutoInstallDisabled)
{
    public bool AnyInstalled => UserInstalled || SystemInstalled;
    public bool AnyUpToDate => UserUpToDate || SystemUpToDate;
    public CliCommandScope ActiveScope =>
        SystemInstalled ? CliCommandScope.System :
        UserInstalled ? CliCommandScope.User :
        CliCommandScope.None;
}

public sealed record CliCommandActionResult(
    bool Changed,
    string? Path,
    string Message,
    CliCommandStatus Status);

public sealed class CliCommandManager
{
    public const string CommandName = "archive-installer";
    public const string ManagedMarker = "# Managed by Archive Installer";

    private readonly PrivilegedRunner _runner;
    private readonly string _userBinDir;
    private readonly RuntimeKind _runtime;
    private readonly string? _execTarget;
    private readonly string? _pathEnvOverride;

    public static string DefaultUserBinDir() =>
        Path.Combine(UnixFs.HomeDir, ".local", "bin");

    public CliCommandManager(
        PrivilegedRunner? runner = null,
        string? userBinDir = null,
        RuntimeKind? runtime = null,
        string? execTarget = null,
        string? pathEnvOverride = null)
    {
        _runner = runner ?? new PrivilegedRunner();
        _userBinDir = userBinDir ?? DefaultUserBinDir();
        _runtime = runtime ?? Updater.DetectRuntime();
        _execTarget = execTarget ?? ResolveCurrentExecTarget(_runtime);
        _pathEnvOverride = pathEnvOverride;
    }

    public string UserCommandPath => Path.Combine(_userBinDir, CommandName);
    public string SystemCommandPath => Path.Combine(_runner.BinDir, CommandName);
    public RuntimeKind Runtime => _runtime;
    public string? ExecTarget => _execTarget;

    public static string? ResolveCurrentExecTarget(RuntimeKind runtime) => runtime switch
    {
        RuntimeKind.Flatpak => null,
        RuntimeKind.AppImage => Updater.ResolveAppImagePath(),
        _ => Environment.ProcessPath,
    };

    public static string ShellSingleQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    public static string BuildWrapperContent(RuntimeKind runtime, string? execTarget)
    {
        if (runtime == RuntimeKind.Flatpak)
        {
            return $"#!/bin/sh\n{ManagedMarker} (flatpak)\nexec flatpak run {VersionInfo.AppId} \"$@\"\n";
        }

        if (string.IsNullOrWhiteSpace(execTarget) || !execTarget.StartsWith('/') || execTarget.Contains('\n') || execTarget.Contains('\r'))
        {
            throw new PrivilegedError("Could not determine the executable path for the CLI command.");
        }

        var kindLabel = runtime == RuntimeKind.AppImage ? "appimage" : "native";
        return $"#!/bin/sh\n{ManagedMarker} ({kindLabel})\nexec {ShellSingleQuote(execTarget)} \"$@\"\n";
    }

    public static bool IsManagedWrapper(string path)
    {
        try
        {
            if (UnixFs.IsSymlink(path) || !UnixFs.SafeFileExists(path))
            {
                return false;
            }

            var info = new FileInfo(path);
            if (info.Length > 8192)
            {
                return false;
            }

            var content = File.ReadAllText(path);
            return content.Contains(ManagedMarker, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static void WriteWrapperFile(string targetPath, RuntimeKind runtime, string? execTarget)
    {
        if (UnixFs.PathExistsOrSymlink(targetPath) && !IsManagedWrapper(targetPath))
        {
            throw new PrivilegedError($"Refusing to overwrite existing file at {targetPath}.");
        }

        var content = BuildWrapperContent(runtime, execTarget);
        var dir = Path.GetDirectoryName(targetPath)
            ?? throw new PrivilegedError($"Invalid target path: {targetPath}");
        Directory.CreateDirectory(dir);

        var tmpPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.tmp.{Environment.ProcessId}.{Random.Shared.Next(10_000)}");
        try
        {
            File.WriteAllText(tmpPath, content);
            UnixFs.SetFileMode(
                tmpPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch
                {
                }
            }
        }
    }

    public static bool RemoveManagedWrapperFile(string targetPath)
    {
        if (!UnixFs.PathExistsOrSymlink(targetPath))
        {
            return false;
        }

        if (!IsManagedWrapper(targetPath))
        {
            throw new PrivilegedError($"Refusing to remove unmanaged file at {targetPath}.");
        }

        File.Delete(targetPath);
        return true;
    }

    public CliCommandStatus InspectStatus(StateStore? store = null)
    {
        var expected = TryBuildExpectedContent();
        var (userInstalled, userUpToDate, userConflict) = InspectPath(UserCommandPath, expected);
        var (sysInstalled, sysUpToDate, sysConflict) = InspectPath(ResolveInspectableSystemPath(), expected);

        var userBinInPath = IsDirInPath(_userBinDir, _runtime, _pathEnvOverride);
        return new CliCommandStatus(
            Runtime: _runtime,
            ExecTarget: _execTarget,
            UserPath: UserCommandPath,
            UserInstalled: userInstalled,
            UserUpToDate: userUpToDate,
            UserConflict: userConflict,
            SystemPath: SystemCommandPath,
            SystemInstalled: sysInstalled,
            SystemUpToDate: sysUpToDate,
            SystemConflict: sysConflict,
            UserBinInPath: userBinInPath,
            AutoInstallDisabled: store?.CliCommandDisabled ?? false);
    }

    public bool SyncOnStartup(StateStore store)
    {
        if (_runtime == RuntimeKind.Native || store.CliCommandDisabled)
        {
            return false;
        }

        try
        {
            var status = InspectStatus(store);
            if (status.UserConflict)
            {
                return false;
            }

            if (status.UserInstalled && status.UserUpToDate)
            {
                return false;
            }

            // If a managed, up-to-date system-wide wrapper is already present (and no
            // stale user wrapper needs updating), don't duplicate it in ~/.local/bin.
            if (!status.UserInstalled && status.SystemInstalled && status.SystemUpToDate)
            {
                return false;
            }

            WriteWrapperFile(UserCommandPath, _runtime, _execTarget);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public CliCommandActionResult InstallUser(StateStore store)
    {
        WriteWrapperFile(UserCommandPath, _runtime, _execTarget);
        store.SetCliCommandDisabled(false);
        var status = InspectStatus(store);
        return new CliCommandActionResult(
            Changed: true,
            Path: UserCommandPath,
            Message: $"Installed CLI command at {UserCommandPath}",
            Status: status);
    }

    public CliCommandActionResult InstallSystem(StateStore store)
    {
        _runner.RunInstallCliWrapper(_runtime, _execTarget);

        // Remove any redundant managed user-level wrapper so only one command is active.
        try
        {
            if (IsManagedWrapper(UserCommandPath))
            {
                File.Delete(UserCommandPath);
            }
        }
        catch
        {
        }

        store.SetCliCommandDisabled(false);
        var status = InspectStatus(store);
        return new CliCommandActionResult(
            Changed: true,
            Path: SystemCommandPath,
            Message: $"Installed CLI command at {SystemCommandPath}",
            Status: status);
    }

    public CliCommandActionResult RemoveAll(StateStore store)
    {
        var removedAny = false;
        if (IsManagedWrapper(UserCommandPath))
        {
            removedAny |= RemoveManagedWrapperFile(UserCommandPath);
        }

        if (IsManagedWrapper(ResolveInspectableSystemPath()))
        {
            _runner.RunRemoveCliWrapper();
            removedAny = true;
        }

        store.SetCliCommandDisabled(true);
        var status = InspectStatus(store);
        var msg = removedAny
            ? "Removed managed CLI command."
            : "No managed CLI command was installed.";
        return new CliCommandActionResult(
            Changed: removedAny,
            Path: null,
            Message: msg,
            Status: status);
    }

    private string ResolveInspectableSystemPath()
    {
        if (UnixFs.PathExistsOrSymlink(SystemCommandPath))
        {
            return SystemCommandPath;
        }

        if (_runtime == RuntimeKind.Flatpak && SystemCommandPath.StartsWith('/'))
        {
            var hostMapped = PrivilegedRunner.FlatpakHostRootPrefix + SystemCommandPath;
            if (UnixFs.PathExistsOrSymlink(hostMapped))
            {
                return hostMapped;
            }
        }

        return SystemCommandPath;
    }

    private string? TryBuildExpectedContent()
    {
        try
        {
            return BuildWrapperContent(_runtime, _execTarget);
        }
        catch
        {
            return null;
        }
    }

    private static (bool Installed, bool UpToDate, bool Conflict) InspectPath(string path, string? expectedContent)
    {
        if (!UnixFs.PathExistsOrSymlink(path))
        {
            return (false, false, false);
        }

        if (!IsManagedWrapper(path))
        {
            return (false, false, true);
        }

        var upToDate = false;
        if (expectedContent is not null)
        {
            try
            {
                upToDate = string.Equals(File.ReadAllText(path), expectedContent, StringComparison.Ordinal);
            }
            catch
            {
                upToDate = false;
            }
        }

        return (true, upToDate, false);
    }

    private static bool IsDirInPath(string dir, RuntimeKind runtime, string? pathEnvOverride)
    {
        // Inside Flatpak, PATH reflects the sandbox (/app/bin:/usr/bin), not the host shell PATH.
        if (runtime == RuntimeKind.Flatpak && pathEnvOverride is null)
        {
            return true;
        }

        var pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return false;
        }

        var normalized = dir.TrimEnd('/');
        foreach (var entry in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.TrimEnd('/') == normalized)
            {
                return true;
            }
        }

        return false;
    }
}
