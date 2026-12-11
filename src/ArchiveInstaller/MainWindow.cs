using System.Globalization;
using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using static ArchiveInstaller.Core.I18n.I18n;

namespace ArchiveInstaller;

public sealed partial class MainWindow
{
    public Adw.ApplicationWindow Window { get; }
    public bool IsClosed => _closed;

    private readonly Adw.ToastOverlay _toastOverlay = Adw.ToastOverlay.New();
    private readonly Adw.ViewStack _viewStack = Adw.ViewStack.New();
    private readonly Adw.ViewSwitcher _switcher = Adw.ViewSwitcher.New();
    private readonly Adw.ViewSwitcherBar _switcherBar = Adw.ViewSwitcherBar.New();
    private readonly Adw.WindowTitle _windowTitle = Adw.WindowTitle.New(Metadata.AppName, string.Empty);
    private readonly Adw.HeaderBar _header = Adw.HeaderBar.New();
    private readonly Adw.Banner _updateBanner = Adw.Banner.New(string.Empty);

    private readonly Adw.NavigationView _installNav = Adw.NavigationView.New();
    private readonly Gtk.Stack _dropZoneStack = Gtk.Stack.New();
    private readonly Gtk.Spinner _dropLoadingSpinner = Gtk.Spinner.New();
    private readonly Gtk.Label _dropLoadingFileLabel = Gtk.Label.New(string.Empty);
    private readonly Adw.NavigationView _installedNav = Adw.NavigationView.New();
    private readonly Adw.Banner _installedBanner = Adw.Banner.New(string.Empty);
    private readonly Gtk.SearchEntry _installedSearch = Gtk.SearchEntry.New();
    private readonly Adw.Clamp _installedSearchClamp = Adw.Clamp.New();
    private readonly Gtk.Box _installedListBox = Gtk.Box.New(Gtk.Orientation.Vertical, 18);
    private readonly Gtk.Box _logListBox = Gtk.Box.New(Gtk.Orientation.Vertical, 12);
    private readonly Gtk.SearchEntry _logSearch = Gtk.SearchEntry.New();
    private readonly Gtk.DropDown _logFilter = Gtk.DropDown.New(Gtk.StringList.New([]), null);
    private readonly string[] _logFilterKeys = ["all", "installed", "overwritten", "rolled_back", "uninstalled", "backups", "integration"];

    private readonly StateStore _store;
    private readonly Installer _installer;
    private readonly DesktopEntryManager _desktopManager;
    private readonly SymlinkManager _symlinkManager;
    private readonly Action<string> _folderOpener;
    private readonly Action<InstalledAppRecord> _appLauncher;
    private readonly Func<string, bool>? _toolChecker;
    private readonly RuntimeKind _updateRuntime;
    private readonly SoftwareCenterInfo? _softwareCenter;
    private readonly Func<CancellationToken, UpdateCheckResult> _updateChecker;
    private readonly Func<UpdateReleaseInfo, string, CancellationToken, Action<UpdateProgress>, string> _updateInstaller;
    private readonly Func<string, bool> _appRelauncher;
    private readonly Func<SoftwareCenterInfo, bool> _softwareCenterLauncher;
    private readonly bool _autoCheckUpdates;
    private readonly CliCommandManager _cliCommandManager;
    private readonly bool _autoInstallCliCommand;

    private ArchiveInfo? _currentArchive;
    private bool _currentInstallBusy;
    private bool _inspectingArchive;
    private long _inspectGen;
    private CancellationTokenSource? _inspectCts;
    private CancellationTokenSource? _buildCts;
    private CancellationTokenSource? _updateCheckCts;
    private CancellationTokenSource? _updateInstallCts;
    private bool _checkingUpdates;
    private UpdateCheckResult? _pendingUpdate;
    private string? _pendingBuildWorkspace;
    private bool _adoptingExisting;
    private bool _openingIntegrationDialog;
    private bool _busyPrivilegedOp;
    private string? _selectedDetailFolder;
    private Adw.ActionRow? _detailSizeRow;
    private StorageSummary? _storageSummary;
    private long _storageScanGen;
    private bool _closed;

    public MainWindow(Adw.Application app, MainWindowOptions? options = null)
    {
        options ??= new MainWindowOptions();

        Window = Adw.ApplicationWindow.New(app);
        Window.SetTitle(Metadata.AppName);
        Window.SetDefaultSize(900, 700);
        Window.SetSizeRequest(380, 480);

        _store = options.Store ?? new StateStore();
        _installer = options.Installer ?? new Installer(_store);
        _desktopManager = options.DesktopManager ?? new DesktopEntryManager();
        _symlinkManager = options.SymlinkManager ?? new SymlinkManager(_installer.Runner);
        _folderOpener = options.FolderOpener ?? (path => _ = DefaultOpenFolderAsync(path));
        _appLauncher = options.AppLauncher ?? LaunchInstalledApp;
        _toolChecker = options.ToolChecker;
        _updateRuntime = options.UpdateRuntime ?? Updater.DetectRuntime();
        _softwareCenter = options.SoftwareCenterOverride
            ? options.SoftwareCenter
            : (_updateRuntime == RuntimeKind.Flatpak ? Updater.DetectSoftwareCenter() : null);

        var runtimeForCheck = _updateRuntime;
        var runnerForUpdate = _installer.Runner;
        _updateChecker = options.UpdateChecker ?? (ct => Updater.CheckForUpdate(runtime: runtimeForCheck, cancellationToken: ct));
        _updateInstaller = options.UpdateInstaller ?? ((rel, target, ct, onProg) =>
            Updater.InstallAppImageUpdate(rel, target, onProg, runner: runnerForUpdate, cancellationToken: ct));
        _appRelauncher = options.AppRelauncher ?? Updater.RelaunchAppImage;
        _softwareCenterLauncher = options.SoftwareCenterLauncher ?? Updater.LaunchSoftwareCenter;
        _autoCheckUpdates = options.AutoCheckUpdates;
        _cliCommandManager = options.CliCommandManager ?? new CliCommandManager(_installer.Runner, runtime: _updateRuntime);
        _autoInstallCliCommand = options.AutoInstallCliCommand;

        GtkHelpers.InstallAppCss();
        SetupActions(app);
        BuildLayout();

        Window.OnCloseRequest += (_, _) =>
        {
            _closed = true;
            _inspectCts?.Cancel();
            _buildCts?.Cancel();
            _updateCheckCts?.Cancel();
            _updateInstallCts?.Cancel();
            SourceBuilder.CleanupWorkspace(_pendingBuildWorkspace);
            _pendingBuildWorkspace = null;
            return false;
        };

        RefreshInstalledView();
        RefreshLogView();
        ScheduleStorageScan();
        ScheduleDailyUpdateCheck();
        ScheduleAutoCliCommandSync();
    }

    public void Present() => Window.Present();

    public void SwitchToTab(string name) => _viewStack.SetVisibleChildName(name);

    public void RefreshAll()
    {
        _store.Reload();
        RefreshInstalledView();
        RefreshLogView();
        ScheduleStorageScan();
        if (_selectedDetailFolder is { } folder)
        {
            if (_store.App(folder) is { } appRec)
            {
                ShowAppDetailPage(appRec, replace: true);
            }
            else
            {
                _selectedDetailFolder = null;
                _installedNav.PopToTag("installed-list");
            }
        }
    }

    private void SetupActions(Adw.Application app)
    {
        var refreshAction = Gio.SimpleAction.New("refresh", null);
        refreshAction.OnActivate += (_, _) => RefreshAll();
        Window.AddAction(refreshAction);
        app.SetAccelsForAction("win.refresh", ["<Primary>r"]);

        var cleanupAction = Gio.SimpleAction.New("cleanup-backups", null);
        cleanupAction.OnActivate += (_, _) => RunExpiredBackupCleanup();
        Window.AddAction(cleanupAction);

        var cliCommandAction = Gio.SimpleAction.New("cli-command", null);
        cliCommandAction.OnActivate += (_, _) => ShowCliCommandDialog();
        Window.AddAction(cliCommandAction);

        var checkUpdatesAction = Gio.SimpleAction.New("check-updates", null);
        checkUpdatesAction.OnActivate += (_, _) => HandleCheckUpdatesAction();
        Window.AddAction(checkUpdatesAction);

        var searchAction = Gio.SimpleAction.New("search", null);
        searchAction.OnActivate += (_, _) =>
        {
            switch (_viewStack.GetVisibleChildName())
            {
                case "installed":
                    _installedNav.PopToTag("installed-list");
                    if (_installedSearchClamp.GetVisible())
                    {
                        _installedSearch.GrabFocus();
                    }

                    break;
                case "log":
                    _logSearch.GrabFocus();
                    break;
            }
        };
        Window.AddAction(searchAction);
        app.SetAccelsForAction("win.search", ["<Primary>f"]);

        var aboutAction = Gio.SimpleAction.New("about", null);
        aboutAction.OnActivate += (_, _) => ShowAboutDialog();
        Window.AddAction(aboutAction);
        app.SetAccelsForAction("win.about", ["F1"]);

        var closeAction = Gio.SimpleAction.New("close", null);
        closeAction.OnActivate += (_, _) => Window.Close();
        Window.AddAction(closeAction);
        app.SetAccelsForAction("win.close", ["<Primary>w"]);
    }

    private void BuildLayout()
    {
        _switcher.SetStack(_viewStack);
        _switcher.SetPolicy(Adw.ViewSwitcherPolicy.Wide);
        _switcherBar.SetStack(_viewStack);
        _switcherBar.SetReveal(false);

        _header.SetTitleWidget(_switcher);

        var menuBtn = Gtk.MenuButton.New();
        menuBtn.SetIconName("archive-installer-menu-symbolic");
        menuBtn.SetTooltipText(T("Main menu"));
        menuBtn.SetPrimary(true);

        var menuModel = Gio.Menu.New();
        var maintenanceSection = Gio.Menu.New();
        maintenanceSection.Append(T("Clean Up Expired Backups"), "win.cleanup-backups");
        maintenanceSection.Append(T("CLI Command…"), "win.cli-command");
        menuModel.AppendSection(null, maintenanceSection);

        var appSection = Gio.Menu.New();
        if (_updateRuntime != RuntimeKind.Flatpak || _softwareCenter is not null)
        {
            appSection.Append(T("Check for Updates"), "win.check-updates");
        }

        appSection.Append(T("About Archive Installer"), "win.about");
        appSection.Append(T("Close"), "win.close");
        menuModel.AppendSection(null, appSection);
        menuBtn.SetMenuModel(menuModel);
        _header.PackEnd(menuBtn);

        var refreshBtn = Gtk.Button.NewFromIconName("archive-installer-refresh-symbolic");
        refreshBtn.SetName("header-refresh-button");
        refreshBtn.SetTooltipText(T("Refresh View"));
        refreshBtn.SetActionName("win.refresh");
        _header.PackEnd(refreshBtn);

        var breakpoint = Adw.Breakpoint.New(
            Adw.BreakpointCondition.NewLength(Adw.BreakpointConditionLengthType.MaxWidth, 600.0, Adw.LengthUnit.Sp));
        breakpoint.OnApply += (_, _) =>
        {
            _header.SetTitleWidget(_windowTitle);
            _switcherBar.SetReveal(true);
        };
        breakpoint.OnUnapply += (_, _) =>
        {
            _header.SetTitleWidget(_switcher);
            _switcherBar.SetReveal(false);
        };
        Window.AddBreakpoint(breakpoint);

        // Tab 1: Install
        _installNav.Add(BuildDropPage());
        _viewStack.AddTitledWithIcon(_installNav, "install", T("Install"), "archive-installer-install-symbolic");

        // Tab 2: Installed
        _installedNav.Add(BuildInstalledListPage());
        _installedNav.OnPopped += (_, _) =>
        {
            if (_installedNav.GetVisiblePage()?.GetTag() == "installed-list")
            {
                _selectedDetailFolder = null;
                _detailSizeRow = null;
            }
        };
        _viewStack.AddTitledWithIcon(_installedNav, "installed", T("Installed"), "archive-installer-installed-symbolic");

        // Tab 3: Log
        _viewStack.AddTitledWithIcon(BuildLogPage(), "log", T("Log"), "archive-installer-log-symbolic");

        _updateBanner.SetUseMarkup(false);
        _updateBanner.SetName("update-available-banner");
        _updateBanner.SetRevealed(false);
        _updateBanner.OnButtonClicked += (_, _) =>
        {
            if (_pendingUpdate is { } res)
            {
                OpenUpdateDialog(res);
            }
        };

        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(_header);
        toolbar.AddTopBar(_updateBanner);
        toolbar.SetContent(_viewStack);
        toolbar.AddBottomBar(_switcherBar);

        _toastOverlay.SetChild(toolbar);
        Window.SetContent(_toastOverlay);
    }

    // --- Tab 3: Chronological Log ---

    private Gtk.Widget BuildLogPage()
    {
        var outer = Gtk.Box.New(Gtk.Orientation.Vertical, 0);

        var controls = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        controls.SetMarginTop(14);
        controls.SetMarginBottom(8);
        controls.SetMarginStart(20);
        controls.SetMarginEnd(20);

        _logSearch.SetHexpand(true);
        _logSearch.SetPlaceholderText(T("Filter log by program, archive, or path…"));
        _logSearch.OnChanged += (_, _) => RefreshLogView();
        controls.Append(_logSearch);

        string[] filterLabels =
        [
            T("All Events"),
            T("Installed"),
            T("Overwritten"),
            T("Rolled Back"),
            T("Uninstalled"),
            T("Backups"),
            T("Integration"),
        ];
        _logFilter.SetModel(Gtk.StringList.New(filterLabels));
        _logFilter.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "selected")
            {
                RefreshLogView();
            }
        };
        controls.Append(_logFilter);

        var controlsClamp = Adw.Clamp.New();
        controlsClamp.SetMaximumSize(760);
        controlsClamp.SetChild(controls);
        outer.Append(controlsClamp);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetVexpand(true);

        var clamp = Adw.Clamp.New();
        clamp.SetMaximumSize(760);
        clamp.SetMarginTop(8);
        clamp.SetMarginBottom(28);
        clamp.SetMarginStart(20);
        clamp.SetMarginEnd(20);

        clamp.SetChild(_logListBox);
        scroll.SetChild(clamp);
        outer.Append(scroll);
        return outer;
    }

    private void RefreshLogView()
    {
        GtkHelpers.ClearBox(_logListBox);

        var query = _logSearch.GetText().Trim().ToLowerInvariant();
        var selectedIdx = (int)_logFilter.GetSelected();
        var selectedKey = selectedIdx >= 0 && selectedIdx < _logFilterKeys.Length ? _logFilterKeys[selectedIdx] : "all";

        var events = _store.AllEvents().Where(ev =>
        {
            var matchesFilter = selectedKey switch
            {
                "all" => true,
                "installed" => ev.Action is "installed" or "added",
                "uninstalled" => ev.Action is "uninstalled" or "removed",
                "backups" => ev.Action is "backup_deleted" or "backups_cleaned",
                "integration" => ev.Action is "desktop_updated" or "symlinks_updated",
                _ => ev.Action == selectedKey,
            };
            if (!matchesFilter)
            {
                return false;
            }

            if (string.IsNullOrEmpty(query))
            {
                return true;
            }

            var haystack = string.Join(' ', new[]
            {
                ev.DisplayName, ev.FolderName, ev.TargetPath, ev.ArchiveName, ev.Version, ev.Details, ev.BackupPath,
            }.Where(s => !string.IsNullOrEmpty(s))).ToLowerInvariant();
            return haystack.Contains(query, StringComparison.Ordinal);
        }).ToList();

        if (events.Count == 0)
        {
            var empty = Adw.StatusPage.New();
            empty.SetIconName("archive-installer-log-symbolic");
            empty.SetTitle(T("No Log Entries"));
            empty.SetDescription(string.IsNullOrEmpty(query)
                ? T("All installations, updates, rollbacks, and removals will be logged here.")
                : T("No log entries match your filter."));
            _logListBox.Append(empty);
            return;
        }

        var group = Adw.PreferencesGroup.New();
        group.SetTitle(T("Activity Log"));
        foreach (var ev in events)
        {
            group.Add(BuildEventRow(ev, showAppName: true));
        }

        _logListBox.Append(group);
    }

    // --- Shared UI Helpers ---

    private Adw.ActionRow BuildEventRow(HistoryEvent ev, bool showAppName)
    {
        var row = Adw.ActionRow.New();
        row.SetUseMarkup(false);
        var actionLabel = LocalizedAction(ev.Action);
        row.SetTitle(showAppName ? $"{ev.DisplayName} — {actionLabel}" : actionLabel);

        var parts = new List<string> { FormatTimestamp(ev.Timestamp), ev.TargetPath };
        if (!string.IsNullOrEmpty(ev.ArchiveName))
        {
            parts.Add(ev.ArchiveName);
        }

        if (!string.IsNullOrEmpty(ev.Version))
        {
            parts.Add($"v{ev.Version}");
        }

        if (!string.IsNullOrEmpty(ev.BackupPath))
        {
            parts.Add(T("Backup: %{name}", ("name", Path.GetFileName(ev.BackupPath))));
        }

        if (!string.IsNullOrEmpty(ev.Details) && ev.Details != ev.TargetPath)
        {
            parts.Add(ev.Details);
        }

        row.SetSubtitle(string.Join(" · ", parts));
        row.AddPrefix(Gtk.Image.NewFromIconName(IconForAction(ev.Action)));
        return row;
    }

    private static string LocalizedAction(string action) => action switch
    {
        "installed" => T("Installed"),
        "added" => T("Added Existing"),
        "overwritten" => T("Overwritten"),
        "rolled_back" => T("Rolled Back"),
        "uninstalled" => T("Uninstalled"),
        "removed" => T("Removed from List"),
        "backup_deleted" => T("Backup Deleted"),
        "backups_cleaned" => T("Expired Backups Cleaned"),
        "desktop_updated" => T("Launcher Updated"),
        "symlinks_updated" => T("Symlinks Updated"),
        _ => action,
    };

    private static string IconForAction(string action) => action switch
    {
        "installed" or "overwritten" => "archive-installer-install-symbolic",
        "added" => "archive-installer-folder-symbolic",
        "rolled_back" => "archive-installer-rollback-symbolic",
        "uninstalled" or "backup_deleted" or "backups_cleaned" => "archive-installer-delete-symbolic",
        "removed" => "archive-installer-unlink-symbolic",
        "desktop_updated" => "archive-installer-launcher-symbolic",
        "symlinks_updated" => "archive-installer-symlink-symbolic",
        _ => "archive-installer-log-symbolic",
    };

    private static Gtk.Image BuildAppIconWidget(InstalledAppRecord rec, int size) =>
        CreateIconWidget(rec.IconPath, "archive-installer-archive-symbolic", size);

    private static Gtk.Image CreateIconWidget(string? iconPath, string fallbackIcon, int size, string? secondaryIconPath = null)
    {
        var img = ResolveImageWidget(iconPath)
            ?? ResolveImageWidget(secondaryIconPath)
            ?? Gtk.Image.NewFromIconName(fallbackIcon);
        img.SetPixelSize(size);
        return img;
    }

    private static Gtk.Image? ResolveImageWidget(string? iconPath)
    {
        if (string.IsNullOrEmpty(iconPath))
        {
            return null;
        }

        if (UnixFs.SafeFileExists(iconPath) && UnixFs.IsReadable(iconPath))
        {
            return Gtk.Image.NewFromFile(iconPath);
        }

        if (!iconPath.Contains('/'))
        {
            var display = Gdk.Display.GetDefault();
            if (display is not null && Gtk.IconTheme.GetForDisplay(display).HasIcon(iconPath))
            {
                return Gtk.Image.NewFromIconName(iconPath);
            }
        }

        return null;
    }

    private static string FormatTimestamp(string iso) =>
        UnixFs.TryParseRfc3339(iso, out var ts)
            ? ts.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : iso;

    private static string FormatDiskUsageSubtitle(ulong appBytes, ulong backupBytes) =>
        backupBytes > 0
            ? T("%{app_size} (plus %{backup_size} in backups)",
                ("app_size", ArchiveInspector.FormatBytes(appBytes)),
                ("backup_size", ArchiveInspector.FormatBytes(backupBytes)))
            : ArchiveInspector.FormatBytes(appBytes);

    private void ShowToast(string message)
    {
        var toast = Adw.Toast.New(message);
        toast.SetUseMarkup(false);
        toast.SetTimeout(4);
        _toastOverlay.AddToast(toast);
    }
}
