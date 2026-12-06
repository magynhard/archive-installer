using System.Globalization;
using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using static ArchiveInstaller.Core.I18n.I18n;

namespace ArchiveInstaller;

public sealed partial class MainWindow
{
    private sealed record UnmanagedFolderPreview(
        UnmanagedFolderInfo Folder,
        string DisplayName,
        int ExecCount,
        bool HasLauncher,
        string? IconPath,
        string? FallbackIconPath = null);

    private void ScheduleStorageScan()
    {
        _storageScanGen++;
        var gen = _storageScanGen;
        var apps = _store.Apps();
        var backups = _installer.ListBackups();

        if (apps.Count == 0 && backups.Count == 0)
        {
            _storageSummary = new StorageSummary(
                new Dictionary<string, ulong>(StringComparer.Ordinal),
                new Dictionary<string, ulong>(StringComparer.Ordinal),
                0,
                0);
            return;
        }

        Task.Run(() =>
        {
            StorageSummary summary;
            try
            {
                summary = DiskUsage.MeasureAll(apps, backups);
            }
            catch
            {
                summary = new StorageSummary(
                    new Dictionary<string, ulong>(StringComparer.Ordinal),
                    new Dictionary<string, ulong>(StringComparer.Ordinal),
                    0,
                    0);
            }

            GtkHelpers.RunOnMainThread(() =>
            {
                if (_closed || gen != _storageScanGen)
                {
                    return;
                }

                _storageSummary = summary;
                RefreshInstalledView();
                if (_selectedDetailFolder is { } folder && _detailSizeRow is { } row)
                {
                    var appSz = summary.AppSize(folder) ?? 0UL;
                    var bakSz = summary.BackupsSizeFor(_installer.ListBackups(folder));
                    row.SetSubtitle(FormatDiskUsageSubtitle(appSz, bakSz));
                }
            });
        });
    }

    private Adw.NavigationPage BuildInstalledListPage()
    {
        var outer = Gtk.Box.New(Gtk.Orientation.Vertical, 0);

        _installedBanner.SetUseMarkup(false);
        _installedBanner.SetButtonLabel(T("Clean Up"));
        _installedBanner.SetRevealed(false);
        _installedBanner.OnButtonClicked += (_, _) => RunExpiredBackupCleanup();
        outer.Append(_installedBanner);

        var searchBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        searchBox.SetMarginTop(14);
        searchBox.SetMarginBottom(6);
        searchBox.SetMarginStart(20);
        searchBox.SetMarginEnd(20);

        _installedSearch.SetName("installed-search-entry");
        _installedSearch.SetHexpand(true);
        _installedSearch.SetPlaceholderText(T("Search installed programs by name, folder, or version…"));
        _installedSearch.OnChanged += (_, _) => RefreshInstalledView();
        searchBox.Append(_installedSearch);

        var addExistingBtn = Gtk.Button.NewWithLabel(T("Add Existing…"));
        addExistingBtn.SetName("add-existing-button");
        addExistingBtn.SetTooltipText(T("Add an already installed program from disk"));
        addExistingBtn.OnClicked += (_, _) => OpenAddExistingDialog();
        searchBox.Append(addExistingBtn);

        _installedSearchClamp.SetMaximumSize(760);
        _installedSearchClamp.SetChild(searchBox);
        _installedSearchClamp.SetVisible(false);
        outer.Append(_installedSearchClamp);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetVexpand(true);

        var clamp = Adw.Clamp.New();
        clamp.SetMaximumSize(760);
        clamp.SetMarginTop(12);
        clamp.SetMarginBottom(28);
        clamp.SetMarginStart(20);
        clamp.SetMarginEnd(20);

        clamp.SetChild(_installedListBox);
        scroll.SetChild(clamp);
        outer.Append(scroll);

        return Adw.NavigationPage.NewWithTag(outer, T("Installed"), "installed-list");
    }

    private void RefreshInstalledView()
    {
        GtkHelpers.ClearBox(_installedListBox);
        var installer = _installer;

        var expired = installer.ExpiredBackups();
        if (expired.Count == 0)
        {
            _installedBanner.SetRevealed(false);
        }
        else
        {
            _installedBanner.SetTitle(T("%{count} backup(s) are older than 7 days and can be removed to free disk space.", ("count", expired.Count)));
            _installedBanner.SetRevealed(true);
        }

        var apps = _store.Apps();
        _installedSearchClamp.SetVisible(apps.Count > 0);

        if (apps.Count == 0)
        {
            var empty = Adw.StatusPage.New();
            empty.SetIconName("archive-installer-installed-symbolic");
            empty.SetTitle(T("No Installed Programs Yet"));
            empty.SetDescription(T("Programs you install with Archive Installer will appear here with their history and backups."));

            var btnBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
            btnBox.SetHalign(Gtk.Align.Center);

            var goBtn = Gtk.Button.NewWithLabel(T("Install an Archive"));
            goBtn.AddCssClass("suggested-action");
            goBtn.AddCssClass("pill");
            goBtn.OnClicked += (_, _) => SwitchToTab("install");
            btnBox.Append(goBtn);

            var addBtn = Gtk.Button.NewWithLabel(T("Add Existing…"));
            addBtn.SetName("empty-add-existing-button");
            addBtn.AddCssClass("pill");
            addBtn.OnClicked += (_, _) => OpenAddExistingDialog();
            btnBox.Append(addBtn);

            empty.SetChild(btnBox);
            _installedListBox.Append(empty);
            return;
        }

        var query = _installedSearch.GetText().Trim().ToLowerInvariant();
        var filtered = string.IsNullOrEmpty(query)
            ? apps
            : apps.Where(rec =>
            {
                var haystack = string.Join(' ', new[]
                {
                    rec.DisplayName, rec.FolderName, rec.NormalizedName, rec.TargetPath,
                    rec.CurrentVersion, rec.LastArchive, string.Join(' ', rec.Symlinks),
                }.Where(s => !string.IsNullOrEmpty(s))).ToLowerInvariant();
                return haystack.Contains(query, StringComparison.Ordinal);
            }).ToList();

        if (filtered.Count == 0)
        {
            var noMatch = Adw.StatusPage.New();
            noMatch.SetIconName("archive-installer-installed-symbolic");
            noMatch.SetTitle(T("No Matching Programs"));
            noMatch.SetDescription(T("No installed programs match “%{query}”.", ("query", _installedSearch.GetText().Trim())));
            var clearBtn = Gtk.Button.NewWithLabel(T("Clear Search"));
            clearBtn.AddCssClass("pill");
            clearBtn.SetHalign(Gtk.Align.Center);
            clearBtn.OnClicked += (_, _) => _installedSearch.SetText(string.Empty);
            noMatch.SetChild(clearBtn);
            _installedListBox.Append(noMatch);
            return;
        }

        var group = Adw.PreferencesGroup.New();
        group.SetTitle(T("Installed Programs"));
        if (_storageSummary is { } summary)
        {
            group.SetDescription(summary.TotalBackupsBytes > 0
                ? T("%{count} program(s) · %{apps_size} installed · %{backups_size} in backups",
                    ("count", apps.Count),
                    ("apps_size", ArchiveInspector.FormatBytes(summary.TotalAppsBytes)),
                    ("backups_size", ArchiveInspector.FormatBytes(summary.TotalBackupsBytes)))
                : T("%{count} program(s) · %{apps_size} installed",
                    ("count", apps.Count),
                    ("apps_size", ArchiveInspector.FormatBytes(summary.TotalAppsBytes))));
        }
        else
        {
            group.SetDescription(T("Click a program to view its history, manage backups, or configure launchers and symlinks."));
        }

        foreach (var rec in filtered)
        {
            var health = HealthChecker.Check(rec, _desktopManager);
            var backups = installer.ListBackups(rec.FolderName);

            var row = Adw.ActionRow.New();
            row.SetUseMarkup(false);
            row.SetName($"installed-app-{rec.FolderName}");
            row.SetTitle(rec.DisplayName);
            row.SetActivatable(true);

            var subtitleParts = new List<string> { rec.TargetPath };
            if (!string.IsNullOrEmpty(rec.CurrentVersion))
            {
                subtitleParts.Add($"v{rec.CurrentVersion}");
            }

            if (_storageSummary?.AppSize(rec.FolderName) is { } sz and > 0)
            {
                subtitleParts.Add(ArchiveInspector.FormatBytes(sz));
            }

            subtitleParts.Add(FormatTimestamp(rec.UpdatedAt));
            row.SetSubtitle(string.Join(" · ", subtitleParts));
            row.AddPrefix(BuildAppIconWidget(rec, 32));

            if (string.IsNullOrEmpty(rec.LastArchive))
            {
                var manualBadge = Gtk.Label.New(T("Manual"));
                manualBadge.SetName($"installed-badge-manual-{rec.FolderName}");
                manualBadge.SetValign(Gtk.Align.Center);
                manualBadge.AddCssClass("status-pill");
                manualBadge.AddCssClass("manual");
                row.AddSuffix(manualBadge);
            }

            if (health.MissingDirectory)
            {
                var badge = Gtk.Label.New(T("Missing"));
                badge.SetValign(Gtk.Align.Center);
                badge.AddCssClass("status-pill");
                badge.AddCssClass("missing");
                row.AddSuffix(badge);
            }
            else if (!health.Healthy)
            {
                var badge = Gtk.Label.New(T("%{count} issue(s)", ("count", health.Issues.Count)));
                badge.SetValign(Gtk.Align.Center);
                badge.AddCssClass("status-pill");
                badge.AddCssClass("warn");
                row.AddSuffix(badge);
            }
            else if (backups.Count > 0)
            {
                var badge = Gtk.Label.New(T("%{count} backup(s)", ("count", backups.Count)));
                badge.SetValign(Gtk.Align.Center);
                badge.AddCssClass("status-pill");
                badge.AddCssClass("warn");
                row.AddSuffix(badge);
            }

            var chevron = Gtk.Image.NewFromIconName("go-next-symbolic");
            chevron.SetValign(Gtk.Align.Center);
            row.AddSuffix(chevron);

            var capturedRec = rec;
            row.OnActivated += (_, _) => ShowAppDetailPage(capturedRec);
            group.Add(row);
        }

        _installedListBox.Append(group);
    }

    private void ShowAppDetailPage(InstalledAppRecord rec, bool replace = false)
    {
        _selectedDetailFolder = rec.FolderName;
        var installer = _installer;
        var health = HealthChecker.Check(rec, _desktopManager);
        var exists = !health.MissingDirectory;
        var backups = installer.ListBackups(rec.FolderName);
        var events = _store.EventsFor(rec.FolderName);
        var cachedAppBytes = _storageSummary?.AppSize(rec.FolderName);
        var backupSizes = new Dictionary<string, ulong>(StringComparer.Ordinal);
        ulong totalBakBytes = 0;
        foreach (var bak in backups)
        {
            if (_storageSummary?.BackupSize(bak.Path) is { } sz)
            {
                backupSizes[bak.Path] = sz;
                totalBakBytes += sz;
            }
        }

        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);

        var clamp = Adw.Clamp.New();
        clamp.SetMaximumSize(760);
        clamp.SetMarginTop(20);
        clamp.SetMarginBottom(28);
        clamp.SetMarginStart(20);
        clamp.SetMarginEnd(20);

        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 20);

        // Health Check section when issues are detected
        if (!health.Healthy)
        {
            var healthGroup = Adw.PreferencesGroup.New();
            healthGroup.SetName("detail-health-group");
            healthGroup.SetTitle(T("Health Check"));
            healthGroup.SetDescription(T("Issues were detected with this installation."));

            if (health.AutoRepairable)
            {
                var repairBtn = Gtk.Button.NewWithLabel(T("Repair Issues"));
                repairBtn.SetName("detail-repair-health-button");
                repairBtn.SetValign(Gtk.Align.Center);
                repairBtn.AddCssClass("suggested-action");
                repairBtn.AddCssClass("pill");
                repairBtn.OnClicked += (_, _) => RepairAppHealth(rec);
                healthGroup.SetHeaderSuffix(repairBtn);
            }
            else if (health.BrokenDesktopExec && exists)
            {
                var fixBtn = Gtk.Button.NewWithLabel(T("Fix Launcher"));
                fixBtn.SetName("detail-fix-launcher-button");
                fixBtn.SetValign(Gtk.Align.Center);
                fixBtn.AddCssClass("suggested-action");
                fixBtn.AddCssClass("pill");
                fixBtn.OnClicked += (_, _) => OpenPostInstallDialog(rec, isUpdate: true);
                healthGroup.SetHeaderSuffix(fixBtn);
            }

            foreach (var issue in health.Issues)
            {
                var issueRow = Adw.ActionRow.New();
                issueRow.SetUseMarkup(false);
                issueRow.SetTitle(LocalizedHealthIssue(issue.Kind));
                issueRow.SetSubtitle(issue.Target);
                var warnIcon = Gtk.Image.NewFromIconName("archive-installer-warning-symbolic");
                warnIcon.AddCssClass(issue.Kind == HealthIssueKind.MissingDirectory ? "error" : "warning");
                issueRow.AddPrefix(warnIcon);
                healthGroup.Add(issueRow);
            }

            body.Append(healthGroup);
        }

        // Overview card
        var summaryGroup = Adw.PreferencesGroup.New();
        summaryGroup.SetTitle(T("Overview"));

        var pathRow = Adw.ActionRow.New();
        pathRow.SetUseMarkup(false);
        pathRow.SetTitle(T("Installation Folder"));
        pathRow.SetSubtitle(exists ? rec.TargetPath : T("%{path} (removed externally)", ("path", rec.TargetPath)));
        pathRow.AddPrefix(BuildAppIconWidget(rec, 32));
        if (exists)
        {
            var openBtn = Gtk.Button.NewFromIconName("archive-installer-folder-symbolic");
            openBtn.SetTooltipText(T("Open folder"));
            openBtn.SetValign(Gtk.Align.Center);
            openBtn.AddCssClass("flat");
            openBtn.OnClicked += (_, _) => _folderOpener(rec.TargetPath);
            pathRow.AddSuffix(openBtn);
        }

        summaryGroup.Add(pathRow);

        if (!string.IsNullOrEmpty(rec.CurrentVersion))
        {
            var verRow = Adw.ActionRow.New();
            verRow.SetUseMarkup(false);
            verRow.SetTitle(T("Current Version"));
            verRow.SetSubtitle(rec.CurrentVersion);
            summaryGroup.Add(verRow);
        }

        var archiveRow = Adw.ActionRow.New();
        archiveRow.SetUseMarkup(false);
        archiveRow.SetTitle(T("Last Installed Archive"));
        archiveRow.SetSubtitle(string.IsNullOrEmpty(rec.LastArchive) ? T("Added manually") : rec.LastArchive);
        summaryGroup.Add(archiveRow);

        var datesRow = Adw.ActionRow.New();
        datesRow.SetUseMarkup(false);
        datesRow.SetTitle(T("Installed / Updated"));
        datesRow.SetSubtitle($"{FormatTimestamp(rec.InstalledAt)} · {FormatTimestamp(rec.UpdatedAt)}");
        summaryGroup.Add(datesRow);

        var sizeRow = Adw.ActionRow.New();
        sizeRow.SetUseMarkup(false);
        sizeRow.SetName("detail-disk-usage-row");
        sizeRow.SetTitle(T("Disk Usage"));
        sizeRow.SetSubtitle(cachedAppBytes is { } appSz
            ? FormatDiskUsageSubtitle(appSz, totalBakBytes)
            : T("Calculating…"));
        _detailSizeRow = sizeRow;
        summaryGroup.Add(sizeRow);

        var desktopRow = Adw.ActionRow.New();
        desktopRow.SetUseMarkup(false);
        desktopRow.SetTitle(T("Application Launcher"));
        var existingDesktop = _desktopManager.ExistingDesktopFile(rec.FolderName, rec.DesktopFilePath);
        desktopRow.SetSubtitle(existingDesktop ?? T("Not configured"));
        summaryGroup.Add(desktopRow);

        var symlinkRow = Adw.ActionRow.New();
        symlinkRow.SetUseMarkup(false);
        symlinkRow.SetTitle(T("CLI Symlinks"));
        symlinkRow.SetSubtitle(rec.Symlinks.Count == 0 ? T("None") : string.Join(", ", rec.Symlinks));
        summaryGroup.Add(symlinkRow);

        body.Append(summaryGroup);

        var inOpt = installer.IsManagedInOptRoot(rec.TargetPath);

        if (exists)
        {
            var actionsGroup = Adw.PreferencesGroup.New();
            actionsGroup.SetTitle(T("Actions"));

            var configRow = Adw.ActionRow.New();
            configRow.SetUseMarkup(false);
            configRow.SetName("detail-configure-integration");
            configRow.SetTitle(T("Configure Launcher & Symlinks"));
            configRow.SetSubtitle(T("Edit the desktop shortcut or toggle command-line symlinks."));
            configRow.SetActivatable(true);
            configRow.AddPrefix(Gtk.Image.NewFromIconName("archive-installer-launcher-symbolic"));
            configRow.AddSuffix(Gtk.Image.NewFromIconName("go-next-symbolic"));
            configRow.OnActivated += (_, _) => OpenPostInstallDialog(rec, isUpdate: true);
            actionsGroup.Add(configRow);

            body.Append(actionsGroup);
        }

        if (inOpt || backups.Count > 0)
        {
            var backupsGroup = Adw.PreferencesGroup.New();
            backupsGroup.SetTitle(T("Backups"));
            backupsGroup.SetDescription(totalBakBytes > 0
                ? T("Total backup size: %{size}. Backups older than 7 days are cleaned up automatically during installations.",
                    ("size", ArchiveInspector.FormatBytes(totalBakBytes)))
                : T("Backups older than 7 days are cleaned up automatically during installations."));

            if (backups.Count == 0)
            {
                var noBak = Adw.ActionRow.New();
                noBak.SetUseMarkup(false);
                noBak.SetTitle(T("No backups stored"));
                noBak.SetSubtitle(T("A timestamped backup will be created automatically the next time this program is overwritten."));
                backupsGroup.Add(noBak);
            }
            else
            {
                foreach (var bak in backups)
                {
                    var bRow = Adw.ActionRow.New();
                    bRow.SetUseMarkup(false);
                    bRow.SetTitle(bak.Name);
                    var statusTxt = bak.Expired
                        ? T("Older than 7 days")
                        : T("Created %{date}", ("date", bak.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
                    bRow.SetSubtitle(backupSizes.TryGetValue(bak.Path, out var bSize)
                        ? $"{bak.Path} · {ArchiveInspector.FormatBytes(bSize)} · {statusTxt}"
                        : $"{bak.Path} · {statusTxt}");

                    var capturedBak = bak;
                    var rollbackBtn = Gtk.Button.NewFromIconName("archive-installer-rollback-symbolic");
                    rollbackBtn.SetName($"rollback-backup-{bak.Name}");
                    rollbackBtn.SetTooltipText(T("Restore this backup (Rollback)"));
                    rollbackBtn.SetValign(Gtk.Align.Center);
                    rollbackBtn.AddCssClass("flat");
                    rollbackBtn.OnClicked += (_, _) => ConfirmRollback(rec, capturedBak);
                    bRow.AddSuffix(rollbackBtn);

                    var delBtn = Gtk.Button.NewFromIconName("archive-installer-delete-symbolic");
                    delBtn.SetTooltipText(T("Delete backup"));
                    delBtn.SetValign(Gtk.Align.Center);
                    delBtn.AddCssClass("flat");
                    delBtn.OnClicked += (_, _) => DeleteSingleBackup(rec, capturedBak);
                    bRow.AddSuffix(delBtn);

                    backupsGroup.Add(bRow);
                }
            }

            body.Append(backupsGroup);
        }

        // Per-App History group
        var historyGroup = Adw.PreferencesGroup.New();
        historyGroup.SetTitle(T("Program History"));
        if (events.Count == 0)
        {
            var emptyEv = Adw.ActionRow.New();
            emptyEv.SetUseMarkup(false);
            emptyEv.SetTitle(T("No history entries"));
            historyGroup.Add(emptyEv);
        }
        else
        {
            foreach (var ev in events)
            {
                historyGroup.Add(BuildEventRow(ev, showAppName: false));
            }
        }

        body.Append(historyGroup);

        clamp.SetChild(body);
        scroll.SetChild(clamp);

        var pageToolbar = Adw.ToolbarView.New();
        var pageHeader = Adw.HeaderBar.New();
        pageHeader.SetShowEndTitleButtons(false);
        pageHeader.SetShowStartTitleButtons(false);

        var headerActions = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        headerActions.SetValign(Gtk.Align.Center);

        var removeContent = Adw.ButtonContent.New();
        removeContent.SetIconName("archive-installer-unlink-symbolic");
        removeContent.SetLabel(T("Remove"));
        var removeBtn = Gtk.Button.New();
        removeBtn.SetName("detail-remove-from-list-button");
        removeBtn.SetChild(removeContent);
        removeBtn.SetTooltipText(T("Stop tracking in Archive Installer without deleting program files, launcher, or symlinks."));
        removeBtn.AddCssClass("raised");
        removeBtn.OnClicked += (_, _) => ConfirmRemoveFromList(rec);
        headerActions.Append(removeBtn);

        var isManual = string.IsNullOrEmpty(rec.LastArchive);
        if (!isManual && inOpt)
        {
            var uninstallContent = Adw.ButtonContent.New();
            uninstallContent.SetIconName("archive-installer-delete-symbolic");
            uninstallContent.SetLabel(T("Uninstall"));
            var uninstallBtn = Gtk.Button.New();
            uninstallBtn.SetName("detail-uninstall-button");
            uninstallBtn.SetChild(uninstallContent);
            uninstallBtn.SetTooltipText(T("Remove installation folder, backups, desktop launcher, and symlinks."));
            uninstallBtn.AddCssClass("destructive-action");
            uninstallBtn.OnClicked += (_, _) => ConfirmUninstall(rec);
            headerActions.Append(uninstallBtn);
        }
        else if (isManual && installer.CanDeleteManually(rec.TargetPath))
        {
            var deleteContent = Adw.ButtonContent.New();
            deleteContent.SetIconName("archive-installer-delete-symbolic");
            deleteContent.SetLabel(T("Delete App"));
            var deleteBtn = Gtk.Button.New();
            deleteBtn.SetName("detail-delete-app-button");
            deleteBtn.SetChild(deleteContent);
            deleteBtn.SetTooltipText(T("Delete this manually added program folder, detected launcher, and tracked symlinks."));
            deleteBtn.AddCssClass("destructive-action");
            deleteBtn.OnClicked += (_, _) => ConfirmManualDelete(rec);
            headerActions.Append(deleteBtn);
        }

        if (exists && AppLauncher.ResolveLaunchCommand(rec, _desktopManager, _symlinkManager) is not null)
        {
            var openContent = Adw.ButtonContent.New();
            openContent.SetIconName("archive-installer-open-symbolic");
            openContent.SetLabel(T("Open"));
            var openAppBtn = Gtk.Button.New();
            openAppBtn.SetName("detail-open-button");
            openAppBtn.SetChild(openContent);
            openAppBtn.SetTooltipText(T("Launch %{name}", ("name", rec.DisplayName)));
            openAppBtn.AddCssClass("suggested-action");
            openAppBtn.OnClicked += (_, _) => _appLauncher(rec);
            headerActions.Append(openAppBtn);
        }

        pageHeader.PackEnd(headerActions);
        pageToolbar.AddTopBar(pageHeader);
        pageToolbar.SetContent(scroll);

        var page = Adw.NavigationPage.New(pageToolbar, rec.DisplayName);
        if (_installedNav.GetVisiblePage()?.GetTag() != "installed-list")
        {
            _installedNav.PopToTag("installed-list");
        }

        _installedNav.Push(page);
    }

    private void ConfirmRollback(InstalledAppRecord rec, BackupInfo bak)
    {
        var dialog = Adw.AlertDialog.New(
            T("Restore Backup?"),
            T("Restore %{bak} to %{target}? The current version will be kept as a new backup.", ("bak", bak.Name), ("target", rec.TargetPath)));
        dialog.AddResponse("cancel", T("Cancel"));
        dialog.AddResponse("rollback", T("Restore Backup"));
        dialog.SetResponseAppearance("rollback", Adw.ResponseAppearance.Suggested);
        dialog.SetDefaultResponse("cancel");
        dialog.SetCloseResponse("cancel");
        dialog.OnResponse += (_, args) =>
        {
            if (args.Response != "rollback")
            {
                return;
            }

            RunPrivilegedBackground(
                T("Rollback failed."),
                () => _installer.Rollback(rec.FolderName, bak),
                onSuccess: () =>
                {
                    RefreshAll();
                    ShowToast(T("Restored backup %{bak} for %{name}.", ("bak", bak.Name), ("name", rec.DisplayName)));
                });
        };
        dialog.Present(Window);
    }

    private void DeleteSingleBackup(InstalledAppRecord rec, BackupInfo bak)
    {
        RunPrivilegedBackground(
            T("Could not delete backup."),
            () => _installer.DeleteBackups([bak], rec.FolderName),
            onSuccess: () =>
            {
                RefreshAll();
                ShowToast(T("Deleted backup %{bak}.", ("bak", bak.Name)));
            });
    }

    private void RunExpiredBackupCleanup()
    {
        var expired = _installer.ExpiredBackups();
        if (expired.Count == 0)
        {
            ShowToast(T("No backups older than 7 days found."));
            return;
        }

        var removedCount = 0;
        RunPrivilegedBackground(
            T("Cleanup failed."),
            () => removedCount = _installer.CleanupExpiredBackups().Count,
            onSuccess: () =>
            {
                RefreshAll();
                ShowToast(T("Removed %{count} expired backup(s).", ("count", removedCount)));
            });
    }

    private void ConfirmUninstall(InstalledAppRecord rec)
    {
        var dialog = Adw.AlertDialog.New(
            T("Uninstall %{name}?", ("name", rec.DisplayName)),
            T("This removes %{path}, all associated backups, desktop launcher, and managed symlinks.", ("path", rec.TargetPath)));
        dialog.AddResponse("cancel", T("Cancel"));
        dialog.AddResponse("uninstall", T("Uninstall"));
        dialog.SetResponseAppearance("uninstall", Adw.ResponseAppearance.Destructive);
        dialog.SetDefaultResponse("cancel");
        dialog.SetCloseResponse("cancel");
        dialog.OnResponse += (_, args) =>
        {
            if (args.Response != "uninstall")
            {
                return;
            }

            RunPrivilegedBackground(
                T("Uninstall failed."),
                () => _installer.Uninstall(rec.FolderName, removeBackups: true),
                onSuccess: () =>
                {
                    _selectedDetailFolder = null;
                    _installedNav.PopToTag("installed-list");
                    RefreshAll();
                    ShowToast(T("Uninstalled %{name}.", ("name", rec.DisplayName)));
                });
        };
        dialog.Present(Window);
    }

    private void ConfirmManualDelete(InstalledAppRecord rec)
    {
        if (_busyPrivilegedOp)
        {
            return;
        }

        _busyPrivilegedOp = true;
        var installer = _installer;
        Task.Run(() =>
        {
            string? owner = null;
            try
            {
                owner = installer.PackageManagerOwner(rec.TargetPath);
            }
            catch
            {
            }

            GtkHelpers.RunOnMainThread(() =>
            {
                if (_closed)
                {
                    return;
                }

                _busyPrivilegedOp = false;
                PresentManualDeleteDialog(rec, owner);
            });
        });
    }

    private void PresentManualDeleteDialog(InstalledAppRecord rec, string? pkgOwner)
    {
        var baseBody = T(
            "This program was added manually. Deleting it removes %{path}, tracked CLI symlinks, and user-writable desktop launchers. Files stored elsewhere (such as configuration, cache, or system files) may remain on disk.",
            ("path", rec.TargetPath));
        var body = pkgOwner is not null
            ? T("Warning: This folder appears to be managed by your system package manager (%{pkg}). Removing it via your package manager is recommended instead.", ("pkg", pkgOwner)) + "\n\n" + baseBody
            : baseBody;

        var dialog = Adw.AlertDialog.New(T("Delete %{name} Manually?", ("name", rec.DisplayName)), body);
        dialog.AddResponse("cancel", T("Cancel"));
        dialog.AddResponse("delete", T("Delete App"));
        dialog.SetResponseAppearance("delete", Adw.ResponseAppearance.Destructive);
        dialog.SetDefaultResponse("cancel");
        dialog.SetCloseResponse("cancel");
        dialog.OnResponse += (_, args) =>
        {
            if (args.Response != "delete")
            {
                return;
            }

            RunPrivilegedBackground(
                T("Uninstall failed."),
                () => _installer.Uninstall(rec.FolderName, removeBackups: true, removeFiles: true, allowManualDelete: true),
                onSuccess: () =>
                {
                    _selectedDetailFolder = null;
                    _installedNav.PopToTag("installed-list");
                    RefreshAll();
                    ShowToast(T("Deleted %{name}.", ("name", rec.DisplayName)));
                });
        };
        dialog.Present(Window);
    }

    private void ConfirmRemoveFromList(InstalledAppRecord rec)
    {
        var dialog = Adw.AlertDialog.New(
            T("Remove %{name} from List?", ("name", rec.DisplayName)),
            T("This removes %{name} from Archive Installer only. Program files in %{path}, desktop launchers, and CLI symlinks will not be deleted.", ("name", rec.DisplayName), ("path", rec.TargetPath)));
        dialog.AddResponse("cancel", T("Cancel"));
        dialog.AddResponse("remove", T("Remove"));
        dialog.SetDefaultResponse("cancel");
        dialog.SetCloseResponse("cancel");
        dialog.OnResponse += (_, args) =>
        {
            if (args.Response != "remove")
            {
                return;
            }

            try
            {
                _installer.RemoveFromList(rec.FolderName);
                _selectedDetailFolder = null;
                _installedNav.PopToTag("installed-list");
                RefreshAll();
                ShowToast(T("Removed %{name} from Installed Programs.", ("name", rec.DisplayName)));
            }
            catch (Exception ex)
            {
                ShowToast(string.IsNullOrEmpty(ex.Message) ? T("Could not remove program.") : ex.Message);
            }
        };
        dialog.Present(Window);
    }

    private void OpenAddExistingDialog()
    {
        var installer = _installer;
        var symlinkMgr = _symlinkManager;
        var desktopMgr = _desktopManager;

        var dialog = Adw.Dialog.New();
        dialog.SetTitle(T("Add Existing Program"));
        dialog.SetContentWidth(560);
        dialog.SetContentHeight(520);
        var dialogClosed = false;
        dialog.OnClosed += (_, _) => dialogClosed = true;

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        header.SetShowStartTitleButtons(false);
        header.SetShowEndTitleButtons(false);

        var cancelBtn = Gtk.Button.NewWithLabel(T("Cancel"));
        cancelBtn.OnClicked += (_, _) => dialog.Close();
        header.PackStart(cancelBtn);

        var browseBtn = Gtk.Button.NewWithLabel(T("Browse Folder…"));
        browseBtn.SetName("add-existing-browse-button");
        browseBtn.AddCssClass("suggested-action");
        browseBtn.OnClicked += (_, _) => _ = OpenExistingFolderDialogAsync(dialog);
        header.PackEnd(browseBtn);

        toolbar.AddTopBar(header);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetVexpand(true);

        var clamp = Adw.Clamp.New();
        clamp.SetMaximumSize(540);
        clamp.SetMarginTop(18);
        clamp.SetMarginBottom(24);
        clamp.SetMarginStart(16);
        clamp.SetMarginEnd(16);

        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 20);

        var foundGroup = Adw.PreferencesGroup.New();
        foundGroup.SetTitle(T("Found in %{root}", ("root", installer.OptRoot)));
        foundGroup.SetDescription(T("Select a previously installed program to add it to Archive Installer, link executables, or create a desktop launcher."));

        var loadingRow = Adw.ActionRow.New();
        loadingRow.SetUseMarkup(false);
        loadingRow.SetTitle(T("Scanning %{root}…", ("root", installer.OptRoot)));
        var loadingSpinner = Gtk.Spinner.New();
        loadingSpinner.SetSpinning(true);
        loadingSpinner.SetValign(Gtk.Align.Center);
        loadingRow.AddPrefix(loadingSpinner);
        foundGroup.Add(loadingRow);
        body.Append(foundGroup);

        var otherGroup = Adw.PreferencesGroup.New();
        otherGroup.SetTitle(T("Other Location"));

        var browseRow = Adw.ActionRow.New();
        browseRow.SetUseMarkup(false);
        browseRow.SetName("browse-existing-folder-row");
        browseRow.SetTitle(T("Choose Another Folder…"));
        browseRow.SetSubtitle(T("Pick any existing program directory to track, link CLI binaries, or create a desktop launcher."));
        browseRow.SetActivatable(true);
        browseRow.AddPrefix(Gtk.Image.NewFromIconName("archive-installer-folder-symbolic"));
        browseRow.AddSuffix(Gtk.Image.NewFromIconName("go-next-symbolic"));
        browseRow.OnActivated += (_, _) => _ = OpenExistingFolderDialogAsync(dialog);
        otherGroup.Add(browseRow);
        body.Append(otherGroup);

        clamp.SetChild(body);
        scroll.SetChild(clamp);
        toolbar.SetContent(scroll);
        dialog.SetChild(toolbar);
        dialog.Present(Window);

        Task.Run(() =>
        {
            var previews = new List<UnmanagedFolderPreview>();
            try
            {
                var unmanaged = installer.DiscoverUnmanagedFolders(symlinkMgr);
                var launcherMap = desktopMgr.FindExistingLaunchers(
                    unmanaged.Select(f => (f.TargetPath, f.FolderName)).ToList());
                foreach (var folder in unmanaged)
                {
                    var launcherPath = launcherMap.GetValueOrDefault(folder.TargetPath);
                    var parsedLauncher = launcherPath is not null ? desktopMgr.ParseDesktopFile(launcherPath) : null;
                    var displayName = parsedLauncher is not null && !string.IsNullOrWhiteSpace(parsedLauncher.Name)
                        ? parsedLauncher.Name.Trim()
                        : folder.DisplayName;
                    var launcherIcon = parsedLauncher is not null && !string.IsNullOrEmpty(parsedLauncher.Icon)
                        ? desktopMgr.ResolveDesktopIcon(parsedLauncher.Icon, folder.TargetPath)
                        : null;
                    var discoveredIcon = launcherIcon is not null && launcherIcon.StartsWith('/')
                        ? null
                        : desktopMgr.FindIcons(folder.TargetPath, folder.FolderName, maxDepth: 3, maxEntries: 400).FirstOrDefault();

                    previews.Add(new UnmanagedFolderPreview(
                        Folder: folder,
                        DisplayName: displayName,
                        ExecCount: folder.ExecutableCount,
                        HasLauncher: launcherPath is not null,
                        IconPath: launcherIcon ?? discoveredIcon,
                        FallbackIconPath: launcherIcon is not null ? discoveredIcon : null));
                }
            }
            catch
            {
            }

            GtkHelpers.RunOnMainThread(() =>
            {
                if (_closed || dialogClosed)
                {
                    return;
                }

                loadingSpinner.SetSpinning(false);
                foundGroup.Remove(loadingRow);

                if (previews.Count == 0)
                {
                    var emptyRow = Adw.ActionRow.New();
                    emptyRow.SetUseMarkup(false);
                    emptyRow.SetTitle(T("No unmanaged folders found in %{root}", ("root", installer.OptRoot)));
                    emptyRow.SetSubtitle(T("Use Browse Folder to add a program from another directory."));
                    foundGroup.Add(emptyRow);
                }
                else
                {
                    foreach (var item in previews)
                    {
                        var folder = item.Folder;
                        var row = Adw.ActionRow.New();
                        row.SetUseMarkup(false);
                        row.SetName($"unmanaged-folder-{folder.FolderName}");
                        row.SetTitle(item.DisplayName);
                        row.SetActivatable(true);

                        var parts = new List<string> { folder.TargetPath };
                        if (item.ExecCount > 0)
                        {
                            parts.Add(T("%{count} executable(s)", ("count", item.ExecCount)));
                        }

                        if (item.HasLauncher)
                        {
                            parts.Add(T("Launcher found"));
                        }

                        row.SetSubtitle(string.Join(" · ", parts));
                        row.AddPrefix(CreateIconWidget(item.IconPath, "archive-installer-folder-symbolic", 32, item.FallbackIconPath));

                        var addBtn = Gtk.Button.NewWithLabel(T("Add"));
                        addBtn.SetName($"adopt-folder-{folder.FolderName}");
                        addBtn.SetValign(Gtk.Align.Center);
                        addBtn.AddCssClass("pill");
                        addBtn.OnClicked += (_, _) => AdoptExistingFolder(folder.TargetPath, dialog);
                        row.AddSuffix(addBtn);

                        row.OnActivated += (_, _) => AdoptExistingFolder(folder.TargetPath, dialog);
                        foundGroup.Add(row);
                    }
                }
            });
        });
    }

    private async Task OpenExistingFolderDialogAsync(Adw.Dialog parentDialog)
    {
        try
        {
            var fileDialog = Gtk.FileDialog.New();
            fileDialog.SetTitle(T("Choose Installed Program Folder"));
            if (UnixFs.SafeDirectoryExists(_installer.OptRoot))
            {
                fileDialog.SetInitialFolder(Gio.FileHelper.NewForPath(_installer.OptRoot));
            }

            var folder = await fileDialog.SelectFolderAsync(Window);
            var path = folder?.GetPath();
            if (!string.IsNullOrEmpty(path))
            {
                AdoptExistingFolder(path, parentDialog);
            }
        }
        catch
        {
            // User cancelled folder chooser
        }
    }

    private void AdoptExistingFolder(string path, Adw.Dialog? parentDialog = null)
    {
        if (_adoptingExisting)
        {
            return;
        }

        _adoptingExisting = true;
        parentDialog?.Close();

        var installer = _installer;
        var desktopMgr = _desktopManager;
        var symlinkMgr = _symlinkManager;
        var fallbackError = T("Could not add folder.");

        Task.Run(() =>
        {
            InstalledAppRecord? record = null;
            PostInstallScanData? scanData = null;
            string? err = null;
            try
            {
                var resolvedPath = PrivilegedRunner.ResolvePortalHostPath(path) ?? path;
                record = installer.AdoptExisting(resolvedPath, desktopMgr, symlinkMgr);
                scanData = PostInstallScanData.Scan(record, desktopMgr, symlinkMgr);
            }
            catch (Exception ex)
            {
                err = string.IsNullOrEmpty(ex.Message) ? fallbackError : ex.Message;
            }

            GtkHelpers.RunOnMainThread(() =>
            {
                if (_closed)
                {
                    return;
                }

                _adoptingExisting = false;
                if (err is not null)
                {
                    ShowToast(err);
                }
                else if (record is not null && scanData is not null)
                {
                    RefreshAll();
                    ShowToast(T("Added %{name} to Installed Programs.", ("name", record.DisplayName)));
                    OpenPostInstallDialog(record, isUpdate: true, preloaded: scanData);
                }
            });
        });
    }

    private void LaunchInstalledApp(InstalledAppRecord rec)
    {
        try
        {
            AppLauncher.Launch(rec, _desktopManager, _symlinkManager);
            ShowToast(T("Launched %{name}.", ("name", rec.DisplayName)));
        }
        catch (ArchiveError)
        {
            ShowToast(T("No executable or launcher found for %{name}.", ("name", rec.DisplayName)));
        }
        catch (Exception ex)
        {
            ShowToast(T("Could not launch %{name}: %{reason}", ("name", rec.DisplayName), ("reason", ex.Message)));
        }
    }

    private void RepairAppHealth(InstalledAppRecord rec)
    {
        RepairResult? repairResult = null;
        RunPrivilegedBackground(
            T("Could not repair issues."),
            () => repairResult = HealthChecker.Repair(rec, _store, _installer, _desktopManager),
            onSuccess: () =>
            {
                RefreshAll();
                if (repairResult is not null && (repairResult.RemovedSymlinks.Count > 0 || repairResult.ClearedMissingDesktop))
                {
                    ShowToast(T("Repaired issues for %{name}.", ("name", rec.DisplayName)));
                }
                else
                {
                    ShowToast(T("No automatically repairable issues found."));
                }
            });
    }

    private static string LocalizedHealthIssue(HealthIssueKind kind) => kind switch
    {
        HealthIssueKind.MissingDirectory => T("Installation folder is missing"),
        HealthIssueKind.BrokenSymlink => T("Broken CLI symlink"),
        HealthIssueKind.MissingDesktopFile => T("Desktop launcher file is missing"),
        HealthIssueKind.BrokenDesktopExec => T("Desktop launcher target is missing"),
        _ => T("Installation issue"),
    };
}
