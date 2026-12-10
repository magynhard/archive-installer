using System.Globalization;
using System.Text;
using System.Text.Json;
using ArchiveInstaller.Core.Json;
using ArchiveInstaller.Core.Platform;

namespace ArchiveInstaller.Core;

public sealed class Cli
{
    public static readonly HashSet<string> Subcommands = new(StringComparer.Ordinal)
    {
        "help",
        "version",
        "list",
        "info",
        "inspect",
        "discover",
        "install",
        "add",
        "integrate",
        "open",
        "remove",
        "uninstall",
        "repair",
        "backups",
        "rollback",
        "cleanup-backups",
        "log",
        "check-update",
        "self-update",
        "cli-command",
    };

    private static readonly string[] GtkPassthroughPrefixes =
    [
        "--gapplication-",
        "--gtk-",
        "--gdk-",
    ];

    private static readonly string[] GtkPassthroughFlags =
    [
        "--display",
        "--g-fatal-warnings",
        "--class",
        "--name",
        "--screen",
        "--sync",
    ];

    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly TextReader _stdin;
    private readonly bool? _interactive;
    private readonly Func<string, bool>? _toolChecker;
    private readonly Action<InstalledAppRecord>? _appLauncher;
    private readonly Func<UpdateCheckResult>? _updateChecker;
    private readonly Func<UpdateReleaseInfo, string, Action<UpdateProgress>, string>? _updateInstaller;

    private StateStore? _store;
    private Installer? _installer;
    private DesktopEntryManager? _desktopManager;
    private SymlinkManager? _symlinkManager;
    private CliCommandManager? _cliCommandManager;

    public static int? RunIfCli(
        IReadOnlyList<string> args,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        TextReader? stdin = null,
        StateStore? store = null,
        Installer? installer = null,
        DesktopEntryManager? desktopManager = null,
        SymlinkManager? symlinkManager = null,
        bool? interactive = null,
        Func<string, bool>? toolChecker = null,
        Action<InstalledAppRecord>? appLauncher = null,
        Func<UpdateCheckResult>? updateChecker = null,
        Func<UpdateReleaseInfo, string, Action<UpdateProgress>, string>? updateInstaller = null,
        CliCommandManager? cliCommandManager = null)
    {
        if (!IsCliInvocation(args))
        {
            return null;
        }

        return new Cli(
            stdout,
            stderr,
            stdin,
            store,
            installer,
            desktopManager,
            symlinkManager,
            interactive,
            toolChecker,
            appLauncher,
            updateChecker,
            updateInstaller,
            cliCommandManager).Run(args);
    }

    public static bool IsCliInvocation(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return false;
        }

        var first = args[0];
        if (Subcommands.Contains(first))
        {
            return true;
        }

        if (!first.StartsWith('-'))
        {
            return false;
        }

        if (GtkPassthroughPrefixes.Any(p => first.StartsWith(p, StringComparison.Ordinal)))
        {
            return false;
        }

        if (GtkPassthroughFlags.Any(f => first == f || first.StartsWith(f + "=", StringComparison.Ordinal)))
        {
            return false;
        }

        return true;
    }

    public Cli(
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        TextReader? stdin = null,
        StateStore? store = null,
        Installer? installer = null,
        DesktopEntryManager? desktopManager = null,
        SymlinkManager? symlinkManager = null,
        bool? interactive = null,
        Func<string, bool>? toolChecker = null,
        Action<InstalledAppRecord>? appLauncher = null,
        Func<UpdateCheckResult>? updateChecker = null,
        Func<UpdateReleaseInfo, string, Action<UpdateProgress>, string>? updateInstaller = null,
        CliCommandManager? cliCommandManager = null)
    {
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
        _stdin = stdin ?? Console.In;
        _store = store;
        _installer = installer;
        _desktopManager = desktopManager;
        _symlinkManager = symlinkManager;
        _interactive = interactive;
        _toolChecker = toolChecker;
        _appLauncher = appLauncher;
        _updateChecker = updateChecker;
        _updateInstaller = updateInstaller;
        _cliCommandManager = cliCommandManager;
    }

    private StateStore Store => _store ??= new StateStore();
    private Installer Installer => _installer ??= new Installer(Store);
    private DesktopEntryManager DesktopManager => _desktopManager ??= new DesktopEntryManager();
    private SymlinkManager SymlinkManager => _symlinkManager ??= new SymlinkManager(Installer.Runner);
    private CliCommandManager CliCommandManager => _cliCommandManager ??= new CliCommandManager(Installer.Runner);
    private bool IsInteractive => _interactive ?? !Console.IsInputRedirected;

    public int Run(IReadOnlyList<string> args)
    {
        try
        {
            if (args.Count == 0)
            {
                return PrintHelp(null);
            }

            var cmd = args[0];
            var rest = args.Skip(1).ToList();

            return cmd switch
            {
                "-v" or "--version" or "version" => RunVersion(),
                "-h" or "--help" or "help" => PrintHelp(rest.FirstOrDefault()),
                "-l" or "--list" or "list" => CmdList(rest),
                "info" => CmdInfo(rest),
                "inspect" => CmdInspect(rest),
                "discover" => CmdDiscover(rest),
                "install" => CmdInstall(rest),
                "add" => CmdAdd(rest),
                "integrate" => CmdIntegrate(rest),
                "open" => CmdOpen(rest),
                "remove" => CmdRemove(rest),
                "uninstall" => CmdUninstall(rest),
                "repair" => CmdRepair(rest),
                "backups" => CmdBackups(rest),
                "rollback" => CmdRollback(rest),
                "cleanup-backups" => CmdCleanupBackups(rest),
                "log" => CmdLog(rest),
                "check-update" => CmdCheckUpdate(rest),
                "self-update" => CmdSelfUpdate(rest),
                "cli-command" => CmdCliCommand(rest),
                _ => UsageError($"Unknown option or command: {cmd}"),
            };
        }
        catch (PrivilegedError ex)
        {
            var msg = ex.Cancelled ? "Authorization was cancelled." : (string.IsNullOrEmpty(ex.Message) ? "Privileged operation failed." : ex.Message);
            _stderr.WriteLine($"Error: {msg}");
            return 1;
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private int RunVersion()
    {
        _stdout.WriteLine($"{VersionInfo.AppName} {VersionInfo.Version}");
        return 0;
    }

    private int UsageError(string message)
    {
        _stderr.WriteLine($"Error: {message}");
        _stderr.WriteLine("Run 'archive-installer --help' for usage.");
        return 2;
    }

    private int PrintHelp(string? topic)
    {
        string text;
        switch (topic)
        {
            case "list":
                text = """
                    Usage: archive-installer list [--json]
                           archive-installer --list [--json]

                    List all programs currently tracked by Archive Installer.

                    Options:
                      --json          Output machine-readable JSON
                      -h, --help      Show this help message
                    """;
                break;
            case "info":
                text = """
                    Usage: archive-installer info <name> [--json]

                    Show detailed information, launcher, CLI symlinks, backups, and recent
                    history for an installed program.

                    Arguments:
                      <name>          Folder name, display name, or install path

                    Options:
                      --json          Output machine-readable JSON
                      -h, --help      Show this help message
                    """;
                break;
            case "inspect":
                text = """
                    Usage: archive-installer inspect <archive> [--json]

                    Inspect an archive without modifying disk, reporting structure, detected
                    version, executables, source-code build detection, and required build tool
                    availability.

                    Options:
                      --json          Output machine-readable JSON
                      -h, --help      Show this help message
                    """;
                break;
            case "discover":
                text = """
                    Usage: archive-installer discover [--json]

                    Scan /opt (including vendor subdirectories) for existing unmanaged program
                    folders with executables that can be added with 'archive-installer add'.

                    Options:
                      --json          Output machine-readable JSON
                      -h, --help      Show this help message
                    """;
                break;
            case "install":
                text = """
                    Usage: archive-installer install <archive> [options]

                    Inspect, validate, and install or update a supported Linux tar or zip
                    archive into /opt. Source-code archives are automatically detected and can
                    be compiled unprivileged before installing.

                    Arguments:
                      <archive>             Path to a supported archive (.tar.gz, .tgz, .tar.xz,
                                            .txz, .tar.zst, .tzst, .tar.bz2, .tbz2, .tbz, .tar, .zip, .deb)

                    Options:
                      -n, --name <folder>   Override the normalized target folder name in /opt
                      --build               Build from source before installing (auto for source archives)
                      --no-build            Extract the archive directly without building from source
                      --skip-apparmor-profile  Import without the listed Debian AppArmor profile
                      --build-cmd <script>  Custom POSIX shell build commands (implies --build)
                      --build-cmd-file <p>  Read custom build commands from a file (implies --build)
                      --keep-on-fail        On build failure, copy unpacked sources into /opt/<folder>
                      --desktop             Install/create a .desktop launcher if none exists
                      --replace-desktop     Install/overwrite the .desktop launcher even if one exists
                      --link-all            Create CLI symlinks in /usr/local/bin for all executables
                      --link <exe>          Create a CLI symlink for a specific executable (repeatable)
                      --dry-run             Inspect and validate the archive without installing
                      -h, --help            Show this help message
                    """;
                break;
            case "integrate":
                text = """
                    Usage: archive-installer integrate <name> [options]

                    Configure or update the desktop launcher and CLI symlinks for an already
                    tracked program without reinstalling it.

                    Options:
                      --desktop             Create/install a .desktop launcher if none exists
                      --replace-desktop     Create/overwrite the .desktop launcher even if one exists
                      --link-all            Create CLI symlinks in /usr/local/bin for all executables
                      --link <exe>          Create a CLI symlink for a specific executable (repeatable)
                      --unlink-all          Remove all managed CLI symlinks for this program
                      -h, --help            Show this help message
                    """;
                break;
            case "open":
                text = """
                    Usage: archive-installer open <name>

                    Launch an installed program using its configured desktop launcher or
                    detected primary executable.
                    """;
                break;
            case "repair":
                text = """
                    Usage: archive-installer repair <name>

                    Check an installed program for health issues and automatically repair
                    dangling CLI symlinks and stale missing desktop launcher references.

                    Arguments:
                      <name>          Folder name, display name, or install path
                    """;
                break;
            case "add":
                text = """
                    Usage: archive-installer add <directory> [options]

                    Add a previously manually installed program folder to Archive Installer,
                    automatically detecting existing launchers, icons, and CLI symlinks.

                    Options:
                      --desktop             Create/install a .desktop launcher if none exists
                      --replace-desktop     Create/overwrite the .desktop launcher even if one exists
                      --link-all            Create CLI symlinks in /usr/local/bin for all executables
                      --link <exe>          Create a CLI symlink for a specific executable (repeatable)
                      -h, --help            Show this help message
                    """;
                break;
            case "remove":
                text = """
                    Usage: archive-installer remove <name>

                    Remove a program from Archive Installer's Installed list without deleting
                    its installation files, backups, desktop launcher, or CLI symlinks.

                    Arguments:
                      <name>          Folder name, display name, or install path
                    """;
                break;
            case "uninstall":
                text = """
                    Usage: archive-installer uninstall <name> [options]

                    Completely uninstall an /opt-managed program (or a manually added program
                    with --allow-manual), removing its installation folder, user-writable
                    desktop launcher, managed CLI symlinks, and backups.

                    Arguments:
                      <name>          Folder name, display name, or install path

                    Options:
                      --allow-manual  Allow deleting a manually added program (under /opt or safe $HOME path)
                      --keep-backups  Keep timestamped backup folders in /opt
                      -y, --yes       Skip confirmation prompt (required when non-interactive)
                      -h, --help      Show this help message
                    """;
                break;
            case "backups":
                text = """
                    Usage: archive-installer backups [name] [--json]

                    List stored timestamped backups in /opt (all or for a single program).

                    Options:
                      --json          Output machine-readable JSON
                      -h, --help      Show this help message
                    """;
                break;
            case "rollback":
                text = """
                    Usage: archive-installer rollback <name> [backup-name]

                    Restore the newest (or specified) backup for an installed program.
                    The current version is preserved as a new backup.
                    """;
                break;
            case "cleanup-backups":
                text = """
                    Usage: archive-installer cleanup-backups

                    Delete all timestamped backups in /opt older than 7 days.
                    """;
                break;
            case "log":
                text = """
                    Usage: archive-installer log [--limit <n>] [--action <type>] [--json]

                    Show the chronological activity log.

                    Options:
                      --limit <n>     Maximum number of entries to show (default: 25, 0 = all)
                      --action <type> Filter by action (installed, added, overwritten, rolled_back,
                                      uninstalled, removed, backup_deleted, backups_cleaned,
                                      desktop_updated, symlinks_updated)
                      --json          Output machine-readable JSON
                      -h, --help      Show this help message
                    """;
                break;
            case "check-update":
                text = """
                    Usage: archive-installer check-update [--json]

                    Check GitHub Releases for a newer version of Archive Installer.

                    Options:
                      --json          Output machine-readable JSON
                      -h, --help      Show this help message
                    """;
                break;
            case "self-update":
                text = """
                    Usage: archive-installer self-update [--yes] [--json]

                    Download, SHA-256 verify, and atomically install the latest AppImage
                    release when running as an AppImage.

                    Options:
                      -y, --yes       Skip interactive confirmation prompt
                      --json          Output machine-readable JSON
                      -h, --help      Show this help message
                    """;
                break;
            case null:
                text = $"""
                    {VersionInfo.AppName} {VersionInfo.Version}
                    Install, update, and manage standalone Linux tar and zip releases in /opt.

                    Usage:
                      archive-installer                         Launch the graphical interface
                      archive-installer <archive>               Open an archive in the GUI
                      archive-installer <command> [options]     Run in headless CLI mode

                    Commands:
                      list, --list, -l            List installed programs (with size and health)
                      info <name>                 Show details, disk usage, and health for a program
                      inspect <archive> [--json]  Inspect an archive, source build system, and tools
                      discover [--json]           Scan /opt for unmanaged existing programs
                      install <archive> [opts]    Install, update, or build a tar/zip archive into /opt
                      add <directory> [opts]      Add an existing program folder to the list
                      integrate <name> [opts]     Configure desktop launcher and CLI symlinks
                      open <name>                 Launch an installed program
                      remove <name>               Remove from list without deleting program files
                      uninstall <name> [opts]     Uninstall a program and remove its files
                      repair <name>               Repair broken symlinks and stale launcher entries
                      backups [name]              List stored backups and their disk usage in /opt
                      rollback <name> [backup]    Restore a backup for a program
                      cleanup-backups             Delete backups older than 7 days
                      log [opts]                  Show the chronological activity log
                      check-update [--json]       Check GitHub Releases for a newer version
                      self-update [--yes]         Update the running AppImage in place
                      cli-command [opts]          Install, update, or remove the 'archive-installer' CLI command
                      version, --version, -v      Print version information
                      help [command], --help, -h  Show help for Archive Installer or a command

                    Examples:
                      archive-installer --version
                      archive-installer --list
                      archive-installer inspect ~/Downloads/blobby2-linux-1.1.1.tar.gz --json
                      archive-installer install ~/Downloads/tool-1.2.0-linux-x86_64.tar.gz --desktop --link-all
                      archive-installer install ~/Downloads/blobby2-linux-1.1.1.tar.gz --build --desktop --link-all
                      archive-installer discover --json
                      archive-installer add /opt/my-tool --desktop
                      archive-installer integrate my-tool --link-all
                      archive-installer open my-tool
                      archive-installer remove my-tool
                      archive-installer uninstall my-tool --allow-manual --yes

                    Run 'archive-installer help <command>' for detailed command options.
                    """;
                break;
            case "cli-command":
                text = """
                    Usage: archive-installer cli-command [--json]
                           archive-installer cli-command --install [--system] [--json]
                           archive-installer cli-command --remove [--json]

                    Inspect, install, update, or remove the 'archive-installer' shell command
                    wrapper for Flatpak, AppImage, or native builds.

                    Options:
                      --install       Install or update 'archive-installer' in ~/.local/bin (default)
                                      or /usr/local/bin when combined with --system
                      --system        Target /usr/local/bin instead of ~/.local/bin (uses pkexec)
                      --remove        Remove managed 'archive-installer' wrapper(s) and disable
                                      automatic setup on launch
                      --json          Output machine-readable JSON
                      -h, --help      Show this help message
                    """;
                break;
            default:
                return UsageError($"Unknown help topic: {topic}");
        }

        _stdout.WriteLine(text);
        return 0;
    }

    private int CmdList(List<string> args)
    {
        var jsonMode = false;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("list");
                case "--json":
                    jsonMode = true;
                    break;
                default:
                    return UsageError($"Unknown option for list: {arg}");
            }
        }

        var apps = Store.Apps();
        var allBackups = Installer.ListBackups();
        var storage = DiskUsage.MeasureAll(apps, allBackups);

        if (jsonMode)
        {
            _stdout.WriteLine(BuildJson(writer =>
            {
                writer.WriteStartArray();
                foreach (var app in apps)
                {
                    var health = HealthChecker.Check(app, DesktopManager);
                    var appBaks = allBackups.Where(b => b.FolderName == app.FolderName).ToList();
                    writer.WriteStartObject();
                    writer.WriteString("folder_name", app.FolderName);
                    writer.WriteString("display_name", app.DisplayName);
                    writer.WriteString("target_path", app.TargetPath);
                    WriteNullableString(writer, "current_version", app.CurrentVersion);
                    writer.WriteString("last_archive", app.LastArchive);
                    writer.WriteBoolean("manual", string.IsNullOrEmpty(app.LastArchive));
                    writer.WriteBoolean("can_delete_manually", Installer.CanDeleteManually(app.TargetPath));
                    WriteNullableString(writer, "desktop_file_path", DesktopManager.ExistingDesktopFile(app.FolderName, app.DesktopFilePath));
                    WriteStringArray(writer, "symlinks", app.Symlinks);
                    writer.WriteNumber("size_bytes", storage.AppSize(app.FolderName) ?? 0UL);
                    writer.WriteNumber("backup_bytes", storage.BackupsSizeFor(appBaks));
                    writer.WriteBoolean("healthy", health.Healthy);
                    WriteHealthIssues(writer, health.Issues);
                    writer.WriteString("installed_at", app.InstalledAt);
                    writer.WriteString("updated_at", app.UpdatedAt);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }));
            return 0;
        }

        if (apps.Count == 0)
        {
            _stdout.WriteLine("No installed programs tracked.");
            return 0;
        }

        var rows = new List<string[]>();
        foreach (var app in apps)
        {
            var health = HealthChecker.Check(app, DesktopManager);
            var version = app.CurrentVersion is not null ? $"v{app.CurrentVersion}" : "-";
            var sizeStr = ArchiveInspector.FormatBytes(storage.AppSize(app.FolderName) ?? 0UL);
            var launcher = DesktopManager.ExistingDesktopFile(app.FolderName, app.DesktopFilePath) is not null ? "yes" : "no";
            var links = app.Symlinks.Count.ToString(CultureInfo.InvariantCulture);
            var healthStr = health.MissingDirectory
                ? "missing"
                : !health.Healthy
                    ? $"{health.Issues.Count} issue(s)"
                    : "ok";
            rows.Add([app.FolderName, app.DisplayName, version, sizeStr, healthStr, launcher, links, app.TargetPath]);
        }

        PrintTable(["FOLDER", "NAME", "VERSION", "SIZE", "HEALTH", "LAUNCHER", "LINKS", "PATH"], rows);
        var summaryLine = $"Total: {apps.Count} program(s), {ArchiveInspector.FormatBytes(storage.TotalAppsBytes)} installed";
        if (storage.TotalBackupsBytes > 0)
        {
            summaryLine += $", {ArchiveInspector.FormatBytes(storage.TotalBackupsBytes)} in backups";
        }

        _stdout.WriteLine();
        _stdout.WriteLine(summaryLine);
        return 0;
    }

    private int CmdInfo(List<string> args)
    {
        var jsonMode = false;
        string? target = null;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("info");
                case "--json":
                    jsonMode = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for info: {arg}");
                    }

                    if (target is null)
                    {
                        target = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for info: {arg}");
                    }

                    break;
            }
        }

        if (target is null)
        {
            return UsageError("Missing program name for info.");
        }

        var rec = ResolveApp(target);
        var backups = Installer.ListBackups(rec.FolderName);
        var events = Store.EventsFor(rec.FolderName);
        var existingDesktop = DesktopManager.ExistingDesktopFile(rec.FolderName, rec.DesktopFilePath);
        var health = HealthChecker.Check(rec, DesktopManager);
        var exists = !health.MissingDirectory;
        var appSize = DiskUsage.DirectorySizeBytes(rec.TargetPath);
        var backupSizes = backups.ToDictionary(b => b.Path, b => DiskUsage.DirectorySizeBytes(b.Path), StringComparer.Ordinal);
        ulong totalBackupSize = 0;
        foreach (var sz in backupSizes.Values)
        {
            totalBackupSize += sz;
        }

        if (jsonMode)
        {
            _stdout.WriteLine(BuildJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("folder_name", rec.FolderName);
                writer.WriteString("display_name", rec.DisplayName);
                writer.WriteString("target_path", rec.TargetPath);
                writer.WriteBoolean("exists_on_disk", exists);
                writer.WriteNumber("size_bytes", appSize);
                writer.WriteNumber("backup_bytes", totalBackupSize);
                writer.WriteBoolean("healthy", health.Healthy);
                WriteHealthIssues(writer, health.Issues);
                WriteNullableString(writer, "current_version", rec.CurrentVersion);
                writer.WriteString("last_archive", rec.LastArchive);
                writer.WriteBoolean("manual", string.IsNullOrEmpty(rec.LastArchive));
                writer.WriteBoolean("can_delete_manually", Installer.CanDeleteManually(rec.TargetPath));
                WriteNullableString(writer, "desktop_file_path", existingDesktop);
                WriteNullableString(writer, "icon_path", rec.IconPath);
                WriteStringArray(writer, "symlinks", rec.Symlinks);
                writer.WriteString("installed_at", rec.InstalledAt);
                writer.WriteString("updated_at", rec.UpdatedAt);
                writer.WritePropertyName("backups");
                writer.WriteStartArray();
                foreach (var b in backups)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", b.Name);
                    writer.WriteString("path", b.Path);
                    writer.WriteNumber("size_bytes", backupSizes.GetValueOrDefault(b.Path));
                    writer.WriteString("created_at", UnixFs.FormatRfc3339(b.CreatedAt));
                    writer.WriteBoolean("expired", b.Expired);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }));
            return 0;
        }

        _stdout.WriteLine($"{rec.DisplayName} ({rec.FolderName})");
        _stdout.WriteLine($"  Path:         {rec.TargetPath}{(exists ? string.Empty : " (missing on disk)")}");
        _stdout.WriteLine($"  Version:      {(rec.CurrentVersion is not null ? $"v{rec.CurrentVersion}" : "Unknown")}");
        _stdout.WriteLine($"  Disk Usage:   {ArchiveInspector.FormatBytes(appSize)}{(totalBackupSize > 0 ? $" (+ {ArchiveInspector.FormatBytes(totalBackupSize)} in backups)" : string.Empty)}");
        _stdout.WriteLine($"  Health:       {(health.Healthy ? "OK" : $"{health.Issues.Count} issue(s)")}");
        foreach (var issue in health.Issues)
        {
            _stdout.WriteLine($"    ! [{issue.Kind.Code()}] {issue.Detail} ({issue.Target})");
        }

        _stdout.WriteLine($"  Last Archive: {(string.IsNullOrEmpty(rec.LastArchive) ? "Added manually" : rec.LastArchive)}");
        _stdout.WriteLine($"  Installed:    {rec.InstalledAt}");
        _stdout.WriteLine($"  Updated:      {rec.UpdatedAt}");
        _stdout.WriteLine($"  Launcher:     {existingDesktop ?? "Not configured"}");
        _stdout.WriteLine($"  CLI Symlinks: {(rec.Symlinks.Count == 0 ? "None" : string.Join(", ", rec.Symlinks))}");
        _stdout.WriteLine($"  Backups:      {(backups.Count == 0 ? "None" : string.Join(", ", backups.Select(b => $"{b.Name} ({ArchiveInspector.FormatBytes(backupSizes.GetValueOrDefault(b.Path))})")))}");
        if (events.Count > 0)
        {
            _stdout.WriteLine("  Recent Log:");
            foreach (var ev in events.Take(5))
            {
                _stdout.WriteLine($"    - {ev.Timestamp} [{ev.Action}]{(ev.Version is not null ? $" v{ev.Version}" : string.Empty)}");
            }
        }

        return 0;
    }

    private int CmdInspect(List<string> args)
    {
        var jsonMode = false;
        string? archivePath = null;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("inspect");
                case "--json":
                    jsonMode = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for inspect: {arg}");
                    }

                    if (archivePath is null)
                    {
                        archivePath = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for inspect: {arg}");
                    }

                    break;
            }
        }

        if (archivePath is null)
        {
            return UsageError("Missing archive path for inspect.");
        }

        var info = ArchiveInspector.Inspect(Path.GetFullPath(archivePath));
        var src = info.SourceProject;
        var tools = src is not null ? SourceBuilder.CheckTools(src, _toolChecker) : null;

        if (jsonMode)
        {
            _stdout.WriteLine(BuildJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("archive_path", info.ArchivePath);
                writer.WriteString("archive_name", info.ArchiveName);
                writer.WriteString("format", info.FormatLabel);
                if (info.OmittedAppArmorProfile is { } profile)
                {
                    writer.WriteString("omitted_apparmor_profile", profile);
                }
                writer.WriteNumber("compressed_size", info.CompressedSize);
                writer.WriteNumber("uncompressed_size", info.UncompressedSize);
                writer.WriteNumber("file_count", info.FileCount);
                writer.WriteNumber("dir_count", info.DirCount);
                WriteNullableString(writer, "single_root_dir", info.SingleRootDir);
                writer.WriteString("normalized_name", info.NormalizedName);
                writer.WriteString("display_name", info.DisplayName);
                WriteNullableString(writer, "detected_version", info.DetectedVersion);
                WriteStringArray(writer, "desktop_files", info.DesktopFiles);
                WriteStringArray(writer, "executable_candidates", info.ExecutableCandidates);
                WriteStringArray(writer, "icon_candidates", info.IconCandidates);
                if (src is not null)
                {
                    writer.WritePropertyName("source_project");
                    writer.WriteStartObject();
                    writer.WriteString("confidence", src.Confidence.ToString().ToLowerInvariant());
                    writer.WriteBoolean("likely_source", src.IsLikelySource);
                    writer.WriteBoolean("auto_build_supported", src.IsAutoBuildSupported);
                    writer.WriteBoolean("has_git_lfs", src.HasGitLfs);
                    writer.WriteString("build_system", src.BuildSystem.DisplayName());
                    writer.WriteString("build_file", src.BuildFile);
                    writer.WriteNumber("score", src.Score);
                    WriteStringArray(writer, "pro_reasons", src.ProReasons);
                    WriteStringArray(writer, "contra_reasons", src.ContraReasons);
                    WriteStringArray(writer, "readme_files", src.ReadmeFiles);
                    writer.WriteString("default_commands", src.DefaultCommands);
                    if (tools is not null)
                    {
                        writer.WriteBoolean("tools_all_available", tools.AllAvailable);
                        WriteStringArray(writer, "available_tools", tools.Available);
                        WriteStringArray(writer, "missing_tools", tools.Missing);
                        WriteStringArray(writer, "available_commands", tools.AvailableCommands);
                        WriteStringArray(writer, "missing_commands", tools.MissingCommands);
                    }

                    writer.WriteEndObject();
                }
                else
                {
                    writer.WriteNull("source_project");
                }

                writer.WriteEndObject();
            }));
            return 0;
        }

        _stdout.WriteLine($"Archive:      {info.ArchiveName}");
        if (info.OmittedAppArmorProfile is { } omitted)
        {
            _stdout.WriteLine($"Not installed: {omitted} (AppArmor; the application may not start without this profile)");
        }
        _stdout.WriteLine($"Format:       {info.FormatLabel} ({info.FileCount} files, {ArchiveInspector.FormatBytes(info.CompressedSize)} -> {ArchiveInspector.FormatBytes(info.UncompressedSize)})");
        _stdout.WriteLine($"Name:         {info.DisplayName} (folder: {info.NormalizedName})");
        _stdout.WriteLine($"Version:      {info.DetectedVersion ?? "Unknown"}");
        _stdout.WriteLine($"Single root:  {info.SingleRootDir ?? "No (flat archive)"}");
        _stdout.WriteLine($"Executables:  {(info.ExecutableCandidates.Count == 0 ? "None detected" : string.Join(", ", info.ExecutableCandidates))}");
        if (src is not null)
        {
            var recipeNote = src.IsAutoBuildSupported ? string.Empty : " — no automatic build recipe";
            _stdout.WriteLine($"Source Build: {src.BuildSystem.DisplayName()} ({src.Confidence.ToString().ToLowerInvariant()} confidence, {src.BuildFile}{recipeNote})");
            if (src.ProReasons.Count > 0)
            {
                _stdout.WriteLine($"  Pro:        {string.Join(", ", src.ProReasons)}");
            }

            if (src.ContraReasons.Count > 0)
            {
                _stdout.WriteLine($"  Contra:     {string.Join(", ", src.ContraReasons)}");
            }

            if (tools is not null)
            {
                _stdout.WriteLine($"  Tools OK:   {(tools.Available.Count == 0 ? "None" : string.Join(", ", tools.Available))}");
                if (!tools.AllAvailable)
                {
                    _stdout.WriteLine($"  Missing:    {string.Join(", ", tools.Missing)}");
                }
            }

            if (src.ReadmeFiles.Count > 0)
            {
                _stdout.WriteLine($"  Docs:       {string.Join(", ", src.ReadmeFiles)}");
            }

            if (src.IsLikelySource && !src.IsAutoBuildSupported && info.ExecutableCandidates.Count == 0)
            {
                _stdout.WriteLine("Warning:      No ready-to-run Linux executables detected; this looks like a source-code repository.");
            }

            if (src.HasGitLfs)
            {
                _stdout.WriteLine("Warning:      Archive references Git LFS files (.gitattributes filter=lfs), which are usually missing in downloaded repository snapshots.");
            }
        }
        else if (info.ExecutableCandidates.Count == 0)
        {
            _stdout.WriteLine("Warning:      No Linux executables detected in the root folder or bin/.");
        }

        return 0;
    }

    private int CmdDiscover(List<string> args)
    {
        var jsonMode = false;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("discover");
                case "--json":
                    jsonMode = true;
                    break;
                default:
                    return UsageError($"Unknown option for discover: {arg}");
            }
        }

        var unmanaged = Installer.DiscoverUnmanagedFolders(SymlinkManager);
        var launcherMap = DesktopManager.FindExistingLaunchers(
            unmanaged.Select(f => (f.TargetPath, f.FolderName)).ToList());

        if (jsonMode)
        {
            _stdout.WriteLine(BuildJson(writer =>
            {
                writer.WriteStartArray();
                foreach (var f in unmanaged)
                {
                    writer.WriteStartObject();
                    writer.WriteString("folder_name", f.FolderName);
                    writer.WriteString("display_name", f.DisplayName);
                    writer.WriteString("target_path", f.TargetPath);
                    WriteNullableString(writer, "detected_version", f.DetectedVersion);
                    writer.WriteNumber("executable_count", f.ExecutableCount);
                    WriteNullableString(writer, "launcher_path", launcherMap.GetValueOrDefault(f.TargetPath));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }));
            return 0;
        }

        if (unmanaged.Count == 0)
        {
            _stdout.WriteLine($"No unmanaged program folders found in {Installer.OptRoot}.");
            return 0;
        }

        var rows = unmanaged.Select(f => new[]
        {
            f.FolderName,
            f.DisplayName,
            f.ExecutableCount.ToString(CultureInfo.InvariantCulture),
            launcherMap.ContainsKey(f.TargetPath) ? "yes" : "no",
            f.TargetPath,
        }).ToList();
        PrintTable(["FOLDER", "NAME", "EXECS", "LAUNCHER", "PATH"], rows);
        return 0;
    }

    private int CmdInstall(List<string> args)
    {
        string? archivePath = null;
        string? customName = null;
        var wantDesktop = false;
        var replaceDesktop = false;
        var linkAll = false;
        var linkNames = new List<string>();
        var dryRun = false;
        var forceBuild = false;
        var noBuild = false;
        var skipAppArmorProfile = false;
        string? customBuildCmd = null;
        var keepOnFail = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("install");
                case "-n" or "--name":
                    if (++i >= args.Count)
                    {
                        return UsageError($"Missing value for {arg}.");
                    }

                    customName = args[i];
                    break;
                case "--build":
                    forceBuild = true;
                    break;
                case "--no-build":
                    noBuild = true;
                    break;
                case "--skip-apparmor-profile":
                    skipAppArmorProfile = true;
                    break;
                case "--build-cmd":
                    if (++i >= args.Count)
                    {
                        return UsageError("Missing script for --build-cmd.");
                    }

                    customBuildCmd = args[i];
                    forceBuild = true;
                    break;
                case "--build-cmd-file":
                    if (++i >= args.Count)
                    {
                        return UsageError("Missing file path for --build-cmd-file.");
                    }

                    var cmdFile = Path.GetFullPath(args[i]);
                    if (!File.Exists(cmdFile))
                    {
                        throw new ArchiveError($"Build command file does not exist: {args[i]}");
                    }

                    customBuildCmd = File.ReadAllText(cmdFile);
                    forceBuild = true;
                    break;
                case "--keep-on-fail":
                    keepOnFail = true;
                    break;
                case "--desktop":
                    wantDesktop = true;
                    break;
                case "--replace-desktop":
                    wantDesktop = true;
                    replaceDesktop = true;
                    break;
                case "--link-all":
                    linkAll = true;
                    break;
                case "--link":
                    if (++i >= args.Count)
                    {
                        return UsageError("Missing executable name for --link.");
                    }

                    linkNames.Add(args[i]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    if (arg.StartsWith("--name=", StringComparison.Ordinal))
                    {
                        customName = arg["--name=".Length..];
                    }
                    else if (arg.StartsWith("--build-cmd=", StringComparison.Ordinal))
                    {
                        customBuildCmd = arg["--build-cmd=".Length..];
                        forceBuild = true;
                    }
                    else if (arg.StartsWith("--build-cmd-file=", StringComparison.Ordinal))
                    {
                        var pathVal = Path.GetFullPath(arg["--build-cmd-file=".Length..]);
                        if (!File.Exists(pathVal))
                        {
                            throw new ArchiveError($"Build command file does not exist: {pathVal}");
                        }

                        customBuildCmd = File.ReadAllText(pathVal);
                        forceBuild = true;
                    }
                    else if (arg.StartsWith("--link=", StringComparison.Ordinal))
                    {
                        linkNames.Add(arg["--link=".Length..]);
                    }
                    else if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for install: {arg}");
                    }
                    else if (archivePath is null)
                    {
                        archivePath = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for install: {arg}");
                    }

                    break;
            }
        }

        if (forceBuild && noBuild)
        {
            return UsageError("Cannot combine --build and --no-build.");
        }

        if (archivePath is null)
        {
            return UsageError("Missing archive path for install.");
        }

        var info = ArchiveInspector.Inspect(Path.GetFullPath(archivePath));
        var folderName = customName is not null ? customName.Trim() : Store.SuggestedFolderName(info.NormalizedName);
        if (forceBuild && Normalizer.IsDebianPackage(info.ArchivePath))
        {
            return UsageError("Debian packages can only be imported as applications.");
        }
        if (!Normalizer.IsValidFolderName(folderName))
        {
            return UsageError($"Invalid target folder name: {folderName}");
        }

        var src = info.SourceProject;
        var unsupportedSourceRepo = !noBuild && customBuildCmd is null &&
                                    src is not null && src.IsLikelySource && !src.IsAutoBuildSupported;

        var doBuild = noBuild
            ? false
            : forceBuild || (src is not null && src.IsLikelySource && src.IsAutoBuildSupported);

        if (doBuild && customBuildCmd is null && (src is null || !src.IsAutoBuildSupported))
        {
            if (src is not null && !src.IsAutoBuildSupported)
            {
                _stderr.WriteLine($"Error: {src.BuildSystem.DisplayName()} source repositories ({src.BuildFile}) have no automatic /opt build recipe.");
                _stderr.WriteLine("Download a prebuilt Linux release, pass --build-cmd <script> to compile it, or pass --no-build to extract the source files anyway.");
                return 1;
            }

            return UsageError("No supported build system was detected in this archive. Provide --build-cmd <script> to build manually or omit --build.");
        }

        var targetPath = Installer.TargetPathFor(folderName);
        var overwriting = Installer.TargetExists(folderName);
        var toolsCheck = doBuild && src is not null && customBuildCmd is null
            ? SourceBuilder.CheckTools(src, _toolChecker)
            : null;

        if (dryRun)
        {
            if (info.OmittedAppArmorProfile is { } profile)
            {
                _stdout.WriteLine($"Not installed: {profile} (the application may not start; import requires --skip-apparmor-profile)");
            }
            _stdout.WriteLine($"Archive:      {info.ArchiveName}");
            _stdout.WriteLine($"Format:       {info.FormatLabel} ({info.FileCount} files, {info.UncompressedSize} bytes uncompressed)");
            _stdout.WriteLine($"Version:      {info.DetectedVersion ?? "Unknown"}");
            _stdout.WriteLine($"Target:       {targetPath} ({(overwriting ? "overwrite with backup" : "fresh install")})");
            var modeStr = unsupportedSourceRepo && src is not null
                ? $"Source repository ({src.BuildSystem.DisplayName()}) — no automatic build recipe"
                : doBuild
                    ? $"Build from source ({src?.BuildSystem.DisplayName() ?? "Custom"})"
                    : "Extract archive directly";
            _stdout.WriteLine($"Mode:         {modeStr}");
            _stdout.WriteLine($"Single root:  {info.SingleRootDir ?? "No (flat archive)"}");
            _stdout.WriteLine($"Executables:  {(info.ExecutableCandidates.Count == 0 ? "None detected" : string.Join(", ", info.ExecutableCandidates))}");
            if (toolsCheck is not null)
            {
                _stdout.WriteLine($"Build Tools:  Available: {(toolsCheck.Available.Count == 0 ? "None" : string.Join(", ", toolsCheck.Available))}");
                if (!toolsCheck.AllAvailable)
                {
                    _stdout.WriteLine($"Missing Tools: {string.Join(", ", toolsCheck.Missing)}");
                }
            }

            _stdout.WriteLine("Dry run complete; no changes were made.");
            return 0;
        }

        if (unsupportedSourceRepo && src is not null)
        {
            _stderr.WriteLine($"Error: This archive appears to be a {src.BuildSystem.DisplayName()} source-code repository ({src.BuildFile}) with no ready-to-run Linux executables and no automatic build recipe.");
            _stderr.WriteLine($"Download a prebuilt Linux release, pass --build-cmd <script> to compile it, or pass --no-build to extract the source files into {targetPath} anyway.");
            return 1;
        }

        InstallResult result;
        if (doBuild)
        {
            if (toolsCheck is not null && !toolsCheck.AllAvailable)
            {
                _stderr.WriteLine($"Error: Required build tools are missing: {string.Join(", ", toolsCheck.Missing)}.");
                _stderr.WriteLine("Install the missing tools via your system package manager, or pass --no-build to extract as-is.");
                return 1;
            }

            var commands = customBuildCmd ?? src!.DefaultCommands;
            var outcome = SourceBuilder.Build(
                info.ArchivePath,
                info.SingleRootDir,
                folderName,
                targetPath,
                commands,
                chunk =>
                {
                    _stdout.Write(chunk);
                    _stdout.Flush();
                });

            if (!outcome.Succeeded)
            {
                _stderr.WriteLine($"Error: Source build failed (exit code {outcome.ExitStatus}).");
                _stderr.WriteLine("Required build tools, development libraries/headers, or custom flags may be missing.");
                if (outcome.Hints.Count > 0)
                {
                    _stderr.WriteLine("Detected hints:");
                    foreach (var h in outcome.Hints)
                    {
                        _stderr.WriteLine($"  - {h}");
                    }
                }

                if (keepOnFail && !string.IsNullOrEmpty(outcome.SrcDir) && Directory.Exists(outcome.SrcDir))
                {
                    var kept = Installer.InstallBuiltDirectory(info, folderName, outcome.SrcDir);
                    SourceBuilder.CleanupWorkspace(outcome.WorkspaceDir);
                    _stdout.WriteLine($"Kept unpacked source directory in {kept.TargetPath} for manual fixing.");
                }
                else
                {
                    SourceBuilder.CleanupWorkspace(outcome.WorkspaceDir);
                    _stderr.WriteLine($"Temporary build files were cleaned up (pass --keep-on-fail to keep sources in {targetPath}).");
                }

                return 1;
            }

            try
            {
                result = Installer.InstallBuiltDirectory(info, folderName, outcome.InstallSourceDir!);
            }
            finally
            {
                SourceBuilder.CleanupWorkspace(outcome.WorkspaceDir);
            }
        }
        else
        {
            result = Installer.Install(info, folderName, skipAppArmorProfile: skipAppArmorProfile);
        }

        var verb = result.Overwritten ? "Updated" : "Installed";
        _stdout.WriteLine($"{verb} {result.AppRecord.DisplayName} -> {result.TargetPath}");
        if (result.BackupPath is not null)
        {
            _stdout.WriteLine($"Backup created: {result.BackupPath}");
        }

        if (result.CleanedBackups.Count > 0)
        {
            _stdout.WriteLine($"Cleaned {result.CleanedBackups.Count} expired backup(s).");
        }

        ApplyCliIntegration(result.AppRecord, wantDesktop, replaceDesktop, linkAll, linkNames);
        return 0;
    }

    private int CmdAdd(List<string> args)
    {
        string? dirPath = null;
        var wantDesktop = false;
        var replaceDesktop = false;
        var linkAll = false;
        var linkNames = new List<string>();

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("add");
                case "--desktop":
                    wantDesktop = true;
                    break;
                case "--replace-desktop":
                    wantDesktop = true;
                    replaceDesktop = true;
                    break;
                case "--link-all":
                    linkAll = true;
                    break;
                case "--link":
                    if (++i >= args.Count)
                    {
                        return UsageError("Missing executable name for --link.");
                    }

                    linkNames.Add(args[i]);
                    break;
                default:
                    if (arg.StartsWith("--link=", StringComparison.Ordinal))
                    {
                        linkNames.Add(arg["--link=".Length..]);
                    }
                    else if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for add: {arg}");
                    }
                    else if (dirPath is null)
                    {
                        dirPath = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for add: {arg}");
                    }

                    break;
            }
        }

        if (dirPath is null)
        {
            return UsageError("Missing directory path for add.");
        }

        var rec = Installer.AdoptExisting(dirPath, DesktopManager, SymlinkManager);
        _stdout.WriteLine($"Added {rec.DisplayName} ({rec.FolderName}) -> {rec.TargetPath}");
        if (rec.DesktopFilePath is not null)
        {
            _stdout.WriteLine($"Detected launcher: {rec.DesktopFilePath}");
        }

        if (rec.Symlinks.Count > 0)
        {
            _stdout.WriteLine($"Detected CLI symlinks: {string.Join(", ", rec.Symlinks)}");
        }

        ApplyCliIntegration(rec, wantDesktop, replaceDesktop, linkAll, linkNames);
        return 0;
    }

    private int CmdIntegrate(List<string> args)
    {
        string? target = null;
        var wantDesktop = false;
        var replaceDesktop = false;
        var linkAll = false;
        var unlinkAll = false;
        var linkNames = new List<string>();

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("integrate");
                case "--desktop":
                    wantDesktop = true;
                    break;
                case "--replace-desktop":
                    wantDesktop = true;
                    replaceDesktop = true;
                    break;
                case "--link-all":
                    linkAll = true;
                    break;
                case "--unlink-all":
                    unlinkAll = true;
                    break;
                case "--link":
                    if (++i >= args.Count)
                    {
                        return UsageError("Missing executable name for --link.");
                    }

                    linkNames.Add(args[i]);
                    break;
                default:
                    if (arg.StartsWith("--link=", StringComparison.Ordinal))
                    {
                        linkNames.Add(arg["--link=".Length..]);
                    }
                    else if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for integrate: {arg}");
                    }
                    else if (target is null)
                    {
                        target = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for integrate: {arg}");
                    }

                    break;
            }
        }

        if (target is null)
        {
            return UsageError("Missing program name for integrate.");
        }

        if (!wantDesktop && !linkAll && !unlinkAll && linkNames.Count == 0)
        {
            return UsageError("Specify at least one integration option (--desktop, --replace-desktop, --link-all, --link, or --unlink-all).");
        }

        var rec = ResolveApp(target);
        if (unlinkAll)
        {
            var linked = SymlinkManager.Sync([], rec.Symlinks);
            Store.UpdateIntegration(rec.FolderName, symlinks: linked);
            _stdout.WriteLine($"Removed managed CLI symlinks for {rec.DisplayName}.");
            rec = Store.App(rec.FolderName) ?? rec;
        }

        ApplyCliIntegration(rec, wantDesktop, replaceDesktop, linkAll, linkNames);
        return 0;
    }

    private int CmdOpen(List<string> args)
    {
        string? target = null;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("open");
                default:
                    if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for open: {arg}");
                    }

                    if (target is null)
                    {
                        target = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for open: {arg}");
                    }

                    break;
            }
        }

        if (target is null)
        {
            return UsageError("Missing program name for open.");
        }

        var rec = ResolveApp(target);
        if (_appLauncher is not null)
        {
            _appLauncher(rec);
        }
        else
        {
            AppLauncher.Launch(rec, DesktopManager, SymlinkManager);
        }

        _stdout.WriteLine($"Launched {rec.DisplayName}.");
        return 0;
    }

    private int CmdRemove(List<string> args)
    {
        string? target = null;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("remove");
                default:
                    if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for remove: {arg}");
                    }

                    if (target is null)
                    {
                        target = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for remove: {arg}");
                    }

                    break;
            }
        }

        if (target is null)
        {
            return UsageError("Missing program name for remove.");
        }

        var rec = ResolveApp(target);
        Installer.RemoveFromList(rec.FolderName);
        _stdout.WriteLine($"Removed {rec.DisplayName} from Installed Programs (files in {rec.TargetPath} were kept).");
        return 0;
    }

    private int CmdUninstall(List<string> args)
    {
        string? target = null;
        var keepBackups = false;
        var assumeYes = false;
        var allowManual = false;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("uninstall");
                case "--allow-manual":
                    allowManual = true;
                    break;
                case "--keep-backups":
                    keepBackups = true;
                    break;
                case "-y" or "--yes":
                    assumeYes = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for uninstall: {arg}");
                    }

                    if (target is null)
                    {
                        target = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for uninstall: {arg}");
                    }

                    break;
            }
        }

        if (target is null)
        {
            return UsageError("Missing program name for uninstall.");
        }

        var rec = ResolveApp(target);
        var isManual = string.IsNullOrEmpty(rec.LastArchive);

        if (isManual && !allowManual && !Installer.IsManagedInOptRoot(rec.TargetPath))
        {
            _stderr.WriteLine($"Error: {rec.DisplayName} is located outside {Installer.OptRoot} ({rec.TargetPath}) and was added manually.");
            _stderr.WriteLine($"Pass --allow-manual to delete it, or use 'archive-installer remove {rec.FolderName}' to untrack it without deleting files.");
            return 1;
        }

        if (allowManual)
        {
            if (!Installer.CanDeleteManually(rec.TargetPath))
            {
                _stderr.WriteLine($"Error: Refusing to delete protected or unsafe path: {rec.TargetPath}.");
                _stderr.WriteLine($"Use 'archive-installer remove {rec.FolderName}' to remove it from the list without deleting files.");
                return 1;
            }

            if (Installer.PackageManagerOwner(rec.TargetPath) is { } pkgOwner)
            {
                _stderr.WriteLine($"Warning: {rec.TargetPath} appears to be managed by your system package manager ({pkgOwner}).");
            }
        }
        else if (!Installer.IsManagedInOptRoot(rec.TargetPath))
        {
            _stderr.WriteLine($"Error: {rec.DisplayName} is located outside {Installer.OptRoot} ({rec.TargetPath}).");
            _stderr.WriteLine($"Use 'archive-installer remove {rec.FolderName}' to remove it from the list without deleting files.");
            return 1;
        }

        if (!assumeYes)
        {
            if (!IsInteractive)
            {
                return UsageError("Refusing to uninstall without --yes in non-interactive mode.");
            }

            var prompt = allowManual && isManual
                ? $"Delete manually added {rec.DisplayName} ({rec.TargetPath}), tracked symlinks, and user-writable launcher? [y/N] "
                : $"Uninstall {rec.DisplayName} and delete {rec.TargetPath}? [y/N] ";
            _stdout.Write(prompt);
            _stdout.Flush();
            var answer = (_stdin.ReadLine() ?? string.Empty).Trim().ToLowerInvariant();
            if (answer is not ("y" or "yes"))
            {
                _stdout.WriteLine("Cancelled.");
                return 1;
            }
        }

        Installer.Uninstall(
            rec.FolderName,
            removeBackups: !keepBackups,
            removeFiles: true,
            allowManualDelete: allowManual);
        _stdout.WriteLine(allowManual && isManual ? $"Deleted {rec.DisplayName}." : $"Uninstalled {rec.DisplayName}.");
        return 0;
    }

    private int CmdRepair(List<string> args)
    {
        string? target = null;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("repair");
                default:
                    if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for repair: {arg}");
                    }

                    if (target is null)
                    {
                        target = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for repair: {arg}");
                    }

                    break;
            }
        }

        if (target is null)
        {
            return UsageError("Missing program name for repair.");
        }

        var rec = ResolveApp(target);
        var result = HealthChecker.Repair(rec, Store, Installer, DesktopManager);

        if (result.RemovedSymlinks.Count == 0 && !result.ClearedMissingDesktop && result.RemainingIssues.Count == 0)
        {
            _stdout.WriteLine($"{rec.DisplayName} is healthy; no repairs needed.");
            return 0;
        }

        if (result.RemovedSymlinks.Count > 0)
        {
            _stdout.WriteLine($"Removed {result.RemovedSymlinks.Count} broken symlink reference(s): {string.Join(", ", result.RemovedSymlinks)}");
        }

        if (result.ClearedMissingDesktop)
        {
            _stdout.WriteLine("Cleared missing desktop launcher reference.");
        }

        if (result.RemainingIssues.Count > 0)
        {
            _stdout.WriteLine("Remaining manual issue(s):");
            foreach (var issue in result.RemainingIssues)
            {
                _stdout.WriteLine($"  ! [{issue.Kind.Code()}] {issue.Detail} ({issue.Target})");
            }
        }

        return 0;
    }

    private int CmdBackups(List<string> args)
    {
        var jsonMode = false;
        string? target = null;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("backups");
                case "--json":
                    jsonMode = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for backups: {arg}");
                    }

                    if (target is null)
                    {
                        target = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for backups: {arg}");
                    }

                    break;
            }
        }

        var folderFilter = target is not null
            ? (Store.App(target)?.FolderName ?? FindApp(target)?.FolderName ?? target)
            : null;
        var backups = Installer.ListBackups(folderFilter);
        var sizes = backups.ToDictionary(b => b.Path, b => DiskUsage.DirectorySizeBytes(b.Path), StringComparer.Ordinal);
        ulong totalBytes = 0;
        foreach (var sz in sizes.Values)
        {
            totalBytes += sz;
        }

        if (jsonMode)
        {
            _stdout.WriteLine(BuildJson(writer =>
            {
                writer.WriteStartArray();
                foreach (var b in backups)
                {
                    writer.WriteStartObject();
                    writer.WriteString("folder_name", b.FolderName);
                    writer.WriteString("name", b.Name);
                    writer.WriteString("path", b.Path);
                    writer.WriteNumber("size_bytes", sizes.GetValueOrDefault(b.Path));
                    writer.WriteString("created_at", UnixFs.FormatRfc3339(b.CreatedAt));
                    writer.WriteBoolean("expired", b.Expired);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }));
            return 0;
        }

        if (backups.Count == 0)
        {
            _stdout.WriteLine("No backups found.");
            return 0;
        }

        var rows = backups.Select(b => new[]
        {
            b.FolderName,
            b.Name,
            ArchiveInspector.FormatBytes(sizes.GetValueOrDefault(b.Path)),
            b.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            b.Expired ? "expired (>7d)" : "active",
            b.Path,
        }).ToList();
        PrintTable(["PROGRAM", "BACKUP", "SIZE", "CREATED", "STATUS", "PATH"], rows);
        _stdout.WriteLine();
        _stdout.WriteLine($"Total backup size: {ArchiveInspector.FormatBytes(totalBytes)}");
        return 0;
    }

    private int CmdRollback(List<string> args)
    {
        string? target = null;
        string? backupName = null;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("rollback");
                default:
                    if (arg.StartsWith('-'))
                    {
                        return UsageError($"Unknown option for rollback: {arg}");
                    }

                    if (target is null)
                    {
                        target = arg;
                    }
                    else if (backupName is null)
                    {
                        backupName = arg;
                    }
                    else
                    {
                        return UsageError($"Unexpected argument for rollback: {arg}");
                    }

                    break;
            }
        }

        if (target is null)
        {
            return UsageError("Missing program name for rollback.");
        }

        var rec = ResolveApp(target);
        var backups = Installer.ListBackups(rec.FolderName);
        if (backups.Count == 0)
        {
            throw new ArchiveError($"No backups found for {rec.DisplayName}.");
        }

        var chosen = backupName is not null
            ? backups.FirstOrDefault(b => b.Name == backupName || b.Path == backupName)
              ?? throw new ArchiveError($"Backup not found for {rec.DisplayName}: {backupName}")
            : backups[0];

        var stash = Installer.Rollback(rec.FolderName, chosen);
        _stdout.WriteLine($"Restored {chosen.Name} for {rec.DisplayName}.");
        _stdout.WriteLine($"Previous version stashed at: {stash}");
        return 0;
    }

    private int CmdCleanupBackups(List<string> args)
    {
        foreach (var arg in args)
        {
            if (arg is "-h" or "--help")
            {
                return PrintHelp("cleanup-backups");
            }

            return UsageError($"Unknown option for cleanup-backups: {arg}");
        }

        var removed = Installer.CleanupExpiredBackups();
        if (removed.Count == 0)
        {
            _stdout.WriteLine("No backups older than 7 days found.");
        }
        else
        {
            _stdout.WriteLine($"Removed {removed.Count} expired backup(s):");
            foreach (var b in removed)
            {
                _stdout.WriteLine($"  - {b.Path}");
            }
        }

        return 0;
    }

    private int CmdLog(List<string> args)
    {
        var limit = 25;
        string? actionFilter = null;
        var jsonMode = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("log");
                case "--json":
                    jsonMode = true;
                    break;
                case "--limit":
                    if (++i >= args.Count)
                    {
                        return UsageError("Missing value for --limit.");
                    }

                    if (!int.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
                    {
                        return UsageError($"Invalid --limit value: {args[i]}");
                    }

                    limit = parsed;
                    break;
                case "--action":
                    if (++i >= args.Count)
                    {
                        return UsageError("Missing value for --action.");
                    }

                    actionFilter = args[i];
                    break;
                default:
                    if (arg.StartsWith("--limit=", StringComparison.Ordinal))
                    {
                        var raw = arg["--limit=".Length..];
                        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p2) || p2 < 0)
                        {
                            return UsageError($"Invalid --limit value: {raw}");
                        }

                        limit = p2;
                    }
                    else if (arg.StartsWith("--action=", StringComparison.Ordinal))
                    {
                        actionFilter = arg["--action=".Length..];
                    }
                    else
                    {
                        return UsageError($"Unknown option for log: {arg}");
                    }

                    break;
            }
        }

        var events = Store.AllEvents();
        if (actionFilter is not null)
        {
            events = events.Where(e => e.Action == actionFilter).ToList();
        }

        if (limit > 0)
        {
            events = events.Take(limit).ToList();
        }

        if (jsonMode)
        {
            _stdout.WriteLine(JsonSerializer.Serialize(events, ArchiveInstallerJsonContext.Default.ListHistoryEvent));
            return 0;
        }

        if (events.Count == 0)
        {
            _stdout.WriteLine("No log entries found.");
            return 0;
        }

        var rows = events.Select(ev =>
        {
            var ts = UnixFs.TryParseRfc3339(ev.Timestamp, out var parsedTs)
                ? parsedTs.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : ev.Timestamp;
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(ev.ArchiveName))
            {
                parts.Add(ev.ArchiveName);
            }

            if (!string.IsNullOrEmpty(ev.Version))
            {
                parts.Add($"v{ev.Version}");
            }

            if (!string.IsNullOrEmpty(ev.Details) && ev.Details != ev.TargetPath)
            {
                parts.Add(ev.Details);
            }

            return new[] { ts, ev.Action, ev.DisplayName, ev.TargetPath, string.Join(" · ", parts) };
        }).ToList();

        PrintTable(["TIME", "ACTION", "PROGRAM", "PATH", "DETAILS"], rows);
        return 0;
    }

    private void ApplyCliIntegration(
        InstalledAppRecord rec,
        bool wantDesktop,
        bool replaceDesktop,
        bool linkAll,
        IReadOnlyList<string> linkNames)
    {
        var execs = SymlinkManager.DiscoverExecutables(rec.TargetPath);

        if (wantDesktop)
        {
            var existingDesktop = DesktopManager.ExistingDesktopFile(rec.FolderName, rec.DesktopFilePath);
            if (existingDesktop is not null && !replaceDesktop)
            {
                _stdout.WriteLine($"Preserved existing launcher: {existingDesktop} (use --replace-desktop to overwrite)");
            }
            else
            {
                var included = DesktopManager.FindIncludedDesktopFiles(rec.TargetPath).FirstOrDefault();
                var icons = DesktopManager.FindIcons(rec.TargetPath, rec.FolderName);
                var firstExec = execs.FirstOrDefault()?.FullPath;
                var firstIcon = icons.FirstOrDefault();

                string desktopPath;
                if (included is not null)
                {
                    desktopPath = DesktopManager.InstallIncludedDesktop(
                        rec.FolderName,
                        rec.TargetPath,
                        included.SourcePath,
                        fallbackExec: firstExec,
                        fallbackIcon: firstIcon);
                }
                else if (firstExec is not null)
                {
                    var cfg = new DesktopEntryConfig(
                        DisplayName: rec.DisplayName,
                        ExecPath: firstExec,
                        IconPath: firstIcon,
                        Categories: ["Utility"]);
                    desktopPath = DesktopManager.CreateDesktopEntry(rec.FolderName, rec.TargetPath, cfg);
                }
                else
                {
                    throw new ArchiveError($"No executable found in {rec.TargetPath} to create a desktop launcher.");
                }

                Store.UpdateIntegration(
                    rec.FolderName,
                    desktopFilePath: desktopPath,
                    updateDesktop: true,
                    iconPath: firstIcon ?? rec.IconPath,
                    updateIcon: firstIcon is not null);
                _stdout.WriteLine($"Desktop launcher installed: {desktopPath}");
            }
        }

        if (linkAll || linkNames.Count > 0)
        {
            List<ExecutableCandidate> selected;
            if (linkAll)
            {
                selected = execs.Where(e => !e.BlockedByOther).ToList();
            }
            else
            {
                var seenLinks = new HashSet<string>(StringComparer.Ordinal);
                selected = [];
                foreach (var wanted in linkNames)
                {
                    var match = execs.FirstOrDefault(e => e.Name == wanted || e.RelativePath == wanted)
                        ?? throw new ArchiveError($"Executable '{wanted}' not found in {rec.TargetPath}.");
                    if (match.BlockedByOther)
                    {
                        throw new ArchiveError($"Cannot link '{match.Name}': {match.SymlinkPath} is already used by another program.");
                    }

                    if (seenLinks.Add(match.SymlinkPath))
                    {
                        selected.Add(match);
                    }
                }
            }

            var linked = SymlinkManager.Sync(selected, rec.Symlinks);
            Store.UpdateIntegration(rec.FolderName, symlinks: linked);
            _stdout.WriteLine(linked.Count == 0
                ? "No executables linked."
                : $"CLI symlinks linked: {string.Join(", ", linked)}");
        }
    }

    private int CmdCheckUpdate(List<string> args)
    {
        var jsonMode = false;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("check-update");
                case "--json":
                    jsonMode = true;
                    break;
                default:
                    return UsageError($"Unknown option for check-update: {arg}");
            }
        }

        var result = _updateChecker is not null ? _updateChecker() : Updater.CheckForUpdate();
        try
        {
            Store.RecordUpdateCheck();
        }
        catch
        {
        }

        if (jsonMode)
        {
            _stdout.WriteLine(BuildJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("current_version", result.CurrentVersion);
                writer.WriteBoolean("update_available", result.UpdateAvailable);
                writer.WriteString("runtime", result.Runtime.ToString().ToLowerInvariant());
                writer.WriteBoolean("can_self_update", result.CanSelfUpdate);
                WriteNullableString(writer, "appimage_path", result.AppImagePath);
                if (result.Release is { } rel)
                {
                    writer.WriteString("latest_version", rel.Version);
                    writer.WriteString("tag_name", rel.TagName);
                    writer.WriteString("release_url", rel.ReleaseUrl);
                    WriteNullableString(writer, "asset_name", rel.AssetName);
                    WriteNullableString(writer, "asset_url", rel.AssetUrl);
                    WriteNullableString(writer, "sha256_url", rel.Sha256Url);
                    writer.WriteNumber("asset_size", rel.AssetSize);
                    writer.WriteString("notes", rel.Notes);
                }
                else
                {
                    writer.WriteNull("latest_version");
                    writer.WriteNull("release_url");
                }

                writer.WriteEndObject();
            }));
            return 0;
        }

        if (result.UpdateAvailable && result.Release is { } release)
        {
            _stdout.WriteLine($"Update available: {result.CurrentVersion} -> {release.Version}");
            _stdout.WriteLine($"Release: {release.ReleaseUrl}");
            if (result.CanSelfUpdate)
            {
                _stdout.WriteLine("Run 'archive-installer self-update --yes' to install the update.");
            }
            else if (result.Runtime == RuntimeKind.Flatpak)
            {
                _stdout.WriteLine($"Run 'flatpak update {Updater.AppId}' to update your Flatpak installation.");
            }
        }
        else
        {
            _stdout.WriteLine($"{VersionInfo.AppName} is up to date ({result.CurrentVersion}).");
        }

        return 0;
    }

    private int CmdSelfUpdate(List<string> args)
    {
        var assumeYes = false;
        var jsonMode = false;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("self-update");
                case "-y" or "--yes":
                    assumeYes = true;
                    break;
                case "--json":
                    jsonMode = true;
                    break;
                default:
                    return UsageError($"Unknown option for self-update: {arg}");
            }
        }

        var result = _updateChecker is not null ? _updateChecker() : Updater.CheckForUpdate();
        try
        {
            Store.RecordUpdateCheck();
        }
        catch
        {
        }

        if (!result.UpdateAvailable || result.Release is not { } rel)
        {
            if (jsonMode)
            {
                _stdout.WriteLine(BuildJson(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteBoolean("updated", false);
                    writer.WriteString("current_version", result.CurrentVersion);
                    writer.WriteString("latest_version", result.Release?.Version ?? result.CurrentVersion);
                    writer.WriteEndObject();
                }));
            }
            else
            {
                _stdout.WriteLine($"{VersionInfo.AppName} is already up to date ({result.CurrentVersion}).");
            }

            return 0;
        }

        if (result.Runtime != RuntimeKind.AppImage || result.AppImagePath is not { } targetPath)
        {
            var hint = result.Runtime == RuntimeKind.Flatpak
                ? $"Use 'flatpak update {Updater.AppId}' or GNOME Software to update the Flatpak build."
                : $"Self-update is only available for AppImage builds. Download {rel.Version} from {rel.ReleaseUrl}";
            _stderr.WriteLine($"Error: {hint}");
            return 1;
        }

        if (!rel.CanSelfUpdate)
        {
            _stderr.WriteLine($"Error: Release {rel.Version} does not include an AppImage and SHA-256 checksum for {Updater.CurrentArch}.");
            return 1;
        }

        if (!assumeYes)
        {
            if (IsInteractive)
            {
                _stdout.Write($"Update {VersionInfo.AppName} from {result.CurrentVersion} to {rel.Version} at {targetPath}? [y/N] ");
                _stdout.Flush();
                var answer = (_stdin.ReadLine() ?? string.Empty).Trim().ToLowerInvariant();
                if (answer is not ("y" or "yes"))
                {
                    _stdout.WriteLine("Update cancelled.");
                    return 0;
                }
            }
            else
            {
                return UsageError("Non-interactive self-update requires --yes.");
            }
        }

        var lastStage = string.Empty;
        void ProgressCb(UpdateProgress prog)
        {
            if (jsonMode)
            {
                return;
            }

            if (prog.Stage != lastStage)
            {
                lastStage = prog.Stage;
                _stdout.WriteLine($"==> {prog.Detail}");
                _stdout.Flush();
            }
        }

        var updatedPath = _updateInstaller is not null
            ? _updateInstaller(rel, targetPath, ProgressCb)
            : Updater.InstallAppImageUpdate(rel, targetPath, ProgressCb, runner: Installer.Runner);

        if (jsonMode)
        {
            _stdout.WriteLine(BuildJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteBoolean("updated", true);
                writer.WriteString("previous_version", result.CurrentVersion);
                writer.WriteString("version", rel.Version);
                writer.WriteString("appimage_path", updatedPath);
                writer.WriteEndObject();
            }));
        }
        else
        {
            _stdout.WriteLine($"Updated {VersionInfo.AppName} to {rel.Version} at {updatedPath}.");
        }

        return 0;
    }

    private int CmdCliCommand(List<string> args)
    {
        var jsonMode = false;
        var installMode = false;
        var removeMode = false;
        var systemMode = false;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-h" or "--help":
                    return PrintHelp("cli-command");
                case "--json":
                    jsonMode = true;
                    break;
                case "--install":
                    installMode = true;
                    break;
                case "--remove":
                    removeMode = true;
                    break;
                case "--system":
                    systemMode = true;
                    break;
                default:
                    return UsageError($"Unknown option for cli-command: {arg}");
            }
        }

        if (installMode && removeMode)
        {
            return UsageError("Cannot combine --install and --remove.");
        }

        if (systemMode && !installMode)
        {
            return UsageError("--system requires --install.");
        }

        CliCommandActionResult? actionResult = null;
        CliCommandStatus status;
        if (installMode)
        {
            actionResult = systemMode
                ? CliCommandManager.InstallSystem(Store)
                : CliCommandManager.InstallUser(Store);
            status = actionResult.Status;
        }
        else if (removeMode)
        {
            actionResult = CliCommandManager.RemoveAll(Store);
            status = actionResult.Status;
        }
        else
        {
            status = CliCommandManager.InspectStatus(Store);
        }

        if (jsonMode)
        {
            _stdout.WriteLine(BuildJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("command", CliCommandManager.CommandName);
                writer.WriteString("runtime", status.Runtime.ToString().ToLowerInvariant());
                WriteNullableString(writer, "exec_target", status.ExecTarget);
                writer.WriteString("active_scope", status.ActiveScope.ToString().ToLowerInvariant());
                writer.WriteBoolean("installed", status.AnyInstalled);
                writer.WriteBoolean("up_to_date", status.AnyUpToDate);
                writer.WriteString("user_path", status.UserPath);
                writer.WriteBoolean("user_installed", status.UserInstalled);
                writer.WriteBoolean("user_up_to_date", status.UserUpToDate);
                writer.WriteBoolean("user_conflict", status.UserConflict);
                writer.WriteBoolean("user_bin_in_path", status.UserBinInPath);
                writer.WriteString("system_path", status.SystemPath);
                writer.WriteBoolean("system_installed", status.SystemInstalled);
                writer.WriteBoolean("system_up_to_date", status.SystemUpToDate);
                writer.WriteBoolean("system_conflict", status.SystemConflict);
                writer.WriteBoolean("auto_install_disabled", status.AutoInstallDisabled);
                if (actionResult is not null)
                {
                    writer.WriteBoolean("changed", actionResult.Changed);
                    WriteNullableString(writer, "installed_path", actionResult.Path);
                    writer.WriteString("message", actionResult.Message);
                }

                writer.WriteEndObject();
            }));
            return 0;
        }

        if (actionResult is not null)
        {
            _stdout.WriteLine(actionResult.Message);
            if (installMode && !systemMode && !status.UserBinInPath)
            {
                _stdout.WriteLine($"Note: {Path.GetDirectoryName(status.UserPath)} is not currently in your PATH.");
            }

            return 0;
        }

        _stdout.WriteLine($"Command:  {CliCommandManager.CommandName}");
        _stdout.WriteLine($"Runtime:  {status.Runtime}");
        _stdout.WriteLine($"User:     {FormatCliSlot(status.UserPath, status.UserInstalled, status.UserUpToDate, status.UserConflict)}");
        _stdout.WriteLine($"System:   {FormatCliSlot(status.SystemPath, status.SystemInstalled, status.SystemUpToDate, status.SystemConflict)}");
        if (!status.UserBinInPath)
        {
            _stdout.WriteLine($"PATH:     {Path.GetDirectoryName(status.UserPath)} is not in PATH");
        }

        return 0;
    }

    private static string FormatCliSlot(string path, bool installed, bool upToDate, bool conflict)
    {
        if (conflict)
        {
            return $"external file at {path}";
        }

        if (!installed)
        {
            return $"not installed ({path})";
        }

        return upToDate ? $"installed ({path})" : $"outdated ({path})";
    }

    private InstalledAppRecord? FindApp(string query)
    {
        if (Store.App(query) is { } exact)
        {
            return exact;
        }

        if (Store.AppByTargetPath(query) is { } byPath)
        {
            return byPath;
        }

        var lower = query.ToLowerInvariant();
        var matches = Store.Apps()
            .Where(app => app.FolderName.ToLowerInvariant() == lower || app.DisplayName.ToLowerInvariant() == lower)
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private InstalledAppRecord ResolveApp(string query) =>
        FindApp(query) ?? throw new ArchiveError($"Installed program not found: {query}");

    private void PrintTable(string[] headers, List<string[]> rows)
    {
        var widths = headers.Select(h => h.Length).ToArray();
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Length && i < widths.Length; i++)
            {
                if (row[i].Length > widths[i])
                {
                    widths[i] = row[i].Length;
                }
            }
        }

        string FormatRow(IReadOnlyList<string> cols) =>
            string.Join("  ", cols.Select((col, idx) => idx == cols.Count - 1 ? col : col.PadRight(widths[idx])));

        _stdout.WriteLine(FormatRow(headers));
        _stdout.WriteLine(FormatRow(widths.Select(w => new string('-', w)).ToArray()));
        foreach (var row in rows)
        {
            _stdout.WriteLine(FormatRow(row));
        }
    }

    private static string BuildJson(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteStringArray(Utf8JsonWriter writer, string name, IEnumerable<string> values)
    {
        writer.WritePropertyName(name);
        writer.WriteStartArray();
        foreach (var v in values)
        {
            writer.WriteStringValue(v);
        }

        writer.WriteEndArray();
    }

    private static void WriteHealthIssues(Utf8JsonWriter writer, IReadOnlyList<HealthIssue> issues)
    {
        writer.WritePropertyName("health_issues");
        writer.WriteStartArray();
        foreach (var issue in issues)
        {
            writer.WriteStartObject();
            writer.WriteString("code", issue.Kind.Code());
            writer.WriteString("target", issue.Target);
            writer.WriteString("detail", issue.Detail);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}
