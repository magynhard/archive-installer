using ArchiveInstaller.Core;

namespace ArchiveInstaller;

public sealed class MainWindowOptions
{
    public StateStore? Store { get; init; }
    public Installer? Installer { get; init; }
    public DesktopEntryManager? DesktopManager { get; init; }
    public SymlinkManager? SymlinkManager { get; init; }
    public Action<string>? FolderOpener { get; init; }
    public Action<InstalledAppRecord>? AppLauncher { get; init; }
    public Func<string, bool>? ToolChecker { get; init; }
    public RuntimeKind? UpdateRuntime { get; init; }
    public SoftwareCenterInfo? SoftwareCenter { get; init; }
    public bool SoftwareCenterOverride { get; init; }
    public Func<CancellationToken, UpdateCheckResult>? UpdateChecker { get; init; }
    public Func<UpdateReleaseInfo, string, CancellationToken, Action<UpdateProgress>, string>? UpdateInstaller { get; init; }
    public Func<string, bool>? AppRelauncher { get; init; }
    public Func<SoftwareCenterInfo, bool>? SoftwareCenterLauncher { get; init; }
    public bool AutoCheckUpdates { get; init; } = true;
    public CliCommandManager? CliCommandManager { get; init; }
    public bool AutoInstallCliCommand { get; init; } = true;
}
