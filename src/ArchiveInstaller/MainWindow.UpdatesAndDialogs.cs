using ArchiveInstaller.Core;
using static ArchiveInstaller.Core.I18n.I18n;

namespace ArchiveInstaller;

public sealed partial class MainWindow
{
    private void RunPrivilegedBackground(
        string fallbackError,
        Action work,
        Action onSuccess,
        Action? onFailure = null)
    {
        if (_busyPrivilegedOp)
        {
            return;
        }

        _busyPrivilegedOp = true;
        var cancelledMsg = T("Authorization was cancelled.");

        Task.Run(() =>
        {
            string? err = null;
            try
            {
                work();
            }
            catch (PrivilegedError ex)
            {
                err = ex.Cancelled ? cancelledMsg : (string.IsNullOrEmpty(ex.Message) ? fallbackError : ex.Message);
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

                _busyPrivilegedOp = false;
                if (err is not null)
                {
                    onFailure?.Invoke();
                    ShowToast(err);
                }
                else
                {
                    onSuccess();
                }
            });
        });
    }

    private async Task OpenArchiveFileDialogAsync()
    {
        try
        {
            var dialog = Gtk.FileDialog.New();
            dialog.SetTitle(T("Choose Archive to Install"));
            var filter = Gtk.FileFilter.New();
            filter.SetName(T("Supported archives"));
            foreach (var ext in Normalizer.SupportedExtensions)
            {
                filter.AddPattern($"*{ext}");
            }

            dialog.SetDefaultFilter(filter);

            var file = await dialog.OpenAsync(Window);
            var path = file?.GetPath();
            if (!string.IsNullOrEmpty(path))
            {
                OpenArchive(path);
            }
        }
        catch
        {
            // User cancelled file dialog
        }
    }

    private void ShowAboutDialog()
    {
        var about = Adw.AboutDialog.New();
        about.SetApplicationName(Metadata.AppName);
        about.SetApplicationIcon(Metadata.AppId);
        about.SetVersion(Metadata.Version);
        about.SetDeveloperName(Metadata.Author);
        about.SetCopyright($"© 2026 {Metadata.Author}");
        about.SetLicenseType(Gtk.License.MitX11);
        about.SetWebsite(Metadata.Website);
        about.SetIssueUrl(Metadata.IssueUrl);
        about.SetComments(T("Install, update, and manage Linux tar archives cleanly in /opt."));
        about.Present(Window);
    }

    private async Task DefaultOpenFolderAsync(string path)
    {
        try
        {
            var launcher = Gtk.FileLauncher.New(Gio.FileHelper.NewForPath(path));
            await launcher.LaunchAsync(Window);
        }
        catch
        {
            ShowToast(T("Could not open folder %{path}.", ("path", path)));
        }
    }

    private void ScheduleDailyUpdateCheck()
    {
        if (!_autoCheckUpdates || _updateRuntime != RuntimeKind.AppImage)
        {
            return;
        }

        if (!Updater.IsCheckDue(_store.LastUpdateCheckAt))
        {
            return;
        }

        TriggerUpdateCheck(manual: false);
    }

    public void HandleCheckUpdatesAction()
    {
        if (_updateRuntime == RuntimeKind.Flatpak)
        {
            if (_softwareCenter is { } sc && !_softwareCenterLauncher(sc))
            {
                ShowToast(T("Could not open %{app}.", ("app", sc.Name)));
            }

            return;
        }

        TriggerUpdateCheck(manual: true);
    }

    public void TriggerUpdateCheck(bool manual)
    {
        if (_checkingUpdates)
        {
            if (manual)
            {
                ShowToast(T("Checking for updates…"));
            }

            return;
        }

        _checkingUpdates = true;
        _updateCheckCts?.Cancel();
        var cts = new CancellationTokenSource();
        _updateCheckCts = cts;
        if (manual)
        {
            ShowToast(T("Checking for updates…"));
        }

        var checker = _updateChecker;
        Task.Run(() =>
        {
            UpdateCheckResult? result = null;
            Exception? err = null;
            try
            {
                result = checker(cts.Token);
            }
            catch (Exception ex)
            {
                err = ex;
            }

            GtkHelpers.RunOnMainThread(() =>
            {
                if (_closed)
                {
                    return;
                }

                _checkingUpdates = false;
                _updateCheckCts = null;

                if (result is not null)
                {
                    try
                    {
                        _store.RecordUpdateCheck();
                    }
                    catch
                    {
                    }

                    if (result.UpdateAvailable && result.Release is { } rel)
                    {
                        _pendingUpdate = result;
                        _updateBanner.SetTitle(T("Version %{version} is available", ("version", rel.Version)));
                        _updateBanner.SetButtonLabel(T("Update…"));
                        _updateBanner.SetRevealed(true);
                        if (manual)
                        {
                            OpenUpdateDialog(result);
                        }
                    }
                    else
                    {
                        _pendingUpdate = null;
                        _updateBanner.SetRevealed(false);
                        if (manual)
                        {
                            ShowToast(T("Archive Installer is up to date (%{version}).", ("version", result.CurrentVersion)));
                        }
                    }
                }
                else if (manual && !cts.IsCancellationRequested)
                {
                    ShowToast(T("Could not check for updates: %{reason}", ("reason", err?.Message ?? string.Empty)));
                }
            });
        });
    }

    private void OpenUpdateDialog(UpdateCheckResult result)
    {
        if (result.Release is not { } rel)
        {
            return;
        }

        var dialog = Adw.Dialog.New();
        dialog.SetTitle(T("Update Available"));
        dialog.SetContentWidth(500);
        dialog.SetContentHeight(440);

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        toolbar.AddTopBar(header);

        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 14);
        body.SetMarginTop(12);
        body.SetMarginBottom(18);
        body.SetMarginStart(18);
        body.SetMarginEnd(18);

        var infoGroup = Adw.PreferencesGroup.New();
        var verRow = Adw.ActionRow.New();
        verRow.SetUseMarkup(false);
        verRow.SetTitle(T("New Version"));
        verRow.SetSubtitle($"{result.CurrentVersion} → {rel.Version}");
        infoGroup.Add(verRow);

        if (result.CanSelfUpdate && rel.AssetName is { } assetName)
        {
            var pkgRow = Adw.ActionRow.New();
            pkgRow.SetUseMarkup(false);
            pkgRow.SetTitle(T("Package"));
            pkgRow.SetSubtitle(rel.AssetSize > 0
                ? $"{assetName} ({ArchiveInspector.FormatBytes(rel.AssetSize)})"
                : assetName);
            infoGroup.Add(pkgRow);
        }

        body.Append(infoGroup);

        if (!string.IsNullOrEmpty(rel.Notes))
        {
            var notesHeading = Gtk.Label.New(T("What's New"));
            notesHeading.SetHalign(Gtk.Align.Start);
            notesHeading.AddCssClass("heading");
            body.Append(notesHeading);

            var notesScroll = Gtk.ScrolledWindow.New();
            notesScroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
            notesScroll.SetVexpand(true);
            notesScroll.SetMinContentHeight(130);

            var notesView = Gtk.TextView.New();
            notesView.SetEditable(false);
            notesView.SetCursorVisible(false);
            notesView.SetWrapMode(Gtk.WrapMode.WordChar);
            notesView.AddCssClass("build-log-view");
            notesView.GetBuffer().SetText(rel.Notes, -1);
            notesScroll.SetChild(notesView);
            body.Append(notesScroll);
        }

        var progressBox = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        progressBox.SetVisible(false);

        var statusLbl = Gtk.Label.New(string.Empty);
        statusLbl.SetName("update-status-label");
        statusLbl.SetHalign(Gtk.Align.Start);
        statusLbl.SetWrap(true);
        statusLbl.AddCssClass("dim-label");
        progressBox.Append(statusLbl);

        var progressBar = Gtk.ProgressBar.New();
        progressBar.SetName("update-progress-bar");
        progressBar.SetShowText(true);
        progressBox.Append(progressBar);
        body.Append(progressBox);

        var errCard = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        errCard.SetName("update-error-card");
        errCard.AddCssClass("build-error-card");
        errCard.SetVisible(false);
        var errLbl = Gtk.Label.New(string.Empty);
        errLbl.SetHalign(Gtk.Align.Start);
        errLbl.SetWrap(true);
        errLbl.SetSelectable(true);
        errCard.Append(errLbl);
        body.Append(errCard);

        var btnBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        btnBox.SetHalign(Gtk.Align.End);
        btnBox.SetMarginTop(4);

        if (result.CanSelfUpdate && result.AppImagePath is { } resolvedAppImage)
        {
            var updating = false;
            string? updatedPath = null;

            var cancelBtn = Gtk.Button.NewWithLabel(T("Later"));
            cancelBtn.SetName("update-cancel-button");
            cancelBtn.AddCssClass("pill");

            var installBtn = Gtk.Button.NewWithLabel(T("Download & Install"));
            installBtn.SetName("update-install-button");
            installBtn.AddCssClass("suggested-action");
            installBtn.AddCssClass("pill");

            var restartBtn = Gtk.Button.NewWithLabel(T("Restart Now"));
            restartBtn.SetName("update-restart-button");
            restartBtn.AddCssClass("suggested-action");
            restartBtn.AddCssClass("pill");
            restartBtn.SetVisible(false);

            cancelBtn.OnClicked += (_, _) =>
            {
                if (updating)
                {
                    _updateInstallCts?.Cancel();
                    statusLbl.SetText(T("Cancelling update…"));
                    cancelBtn.SetSensitive(false);
                }
                else
                {
                    dialog.Close();
                }
            };

            restartBtn.OnClicked += (_, _) =>
            {
                var pathToLaunch = updatedPath ?? resolvedAppImage;
                dialog.Close();
                _appRelauncher(pathToLaunch);
                Window.Close();
            };

            installBtn.OnClicked += (_, _) =>
            {
                if (updating)
                {
                    return;
                }

                updating = true;
                dialog.SetCanClose(false);
                errCard.SetVisible(false);
                progressBox.SetVisible(true);
                progressBar.SetFraction(0.0);
                progressBar.SetText("0%");
                statusLbl.SetText(T("Downloading update…"));
                installBtn.SetSensitive(false);
                cancelBtn.SetLabel(T("Cancel"));

                var cts = new CancellationTokenSource();
                _updateInstallCts = cts;
                var installerFn = _updateInstaller;

                Task.Run(() =>
                {
                    string? outPath = null;
                    Exception? err = null;
                    try
                    {
                        outPath = installerFn(rel, resolvedAppImage, cts.Token, prog =>
                        {
                            GtkHelpers.RunOnMainThread(() =>
                            {
                                if (_closed)
                                {
                                    return;
                                }

                                var frac = Math.Clamp(prog.Fraction, 0.0, 1.0);
                                progressBar.SetFraction(frac);
                                progressBar.SetText($"{(int)Math.Round(frac * 100.0)}%");
                                statusLbl.SetText(prog.Stage switch
                                {
                                    "downloading" => T("Downloading update…"),
                                    "verifying" => T("Verifying SHA-256 checksum…"),
                                    "installing" => T("Installing update…"),
                                    _ => prog.Detail,
                                });
                            });
                        });
                    }
                    catch (Exception ex)
                    {
                        err = ex;
                    }

                    GtkHelpers.RunOnMainThread(() =>
                    {
                        if (_closed)
                        {
                            return;
                        }

                        updating = false;
                        dialog.SetCanClose(true);
                        _updateInstallCts = null;
                        cancelBtn.SetSensitive(true);
                        cancelBtn.SetLabel(T("Later"));

                        if (outPath is not null)
                        {
                            updatedPath = outPath;
                            _pendingUpdate = null;
                            _updateBanner.SetRevealed(false);
                            progressBar.SetFraction(1.0);
                            progressBar.SetText("100%");
                            statusLbl.SetText(T("Update installed. Restart Archive Installer to use version %{version}.", ("version", rel.Version)));
                            installBtn.SetVisible(false);
                            restartBtn.SetVisible(true);
                        }
                        else if (cts.IsCancellationRequested)
                        {
                            progressBox.SetVisible(false);
                            installBtn.SetSensitive(true);
                        }
                        else
                        {
                            progressBox.SetVisible(false);
                            errLbl.SetText(string.IsNullOrEmpty(err?.Message) ? T("Update failed.") : err.Message);
                            errCard.SetVisible(true);
                            installBtn.SetSensitive(true);
                        }
                    });
                });
            };

            btnBox.Append(cancelBtn);
            btnBox.Append(installBtn);
            btnBox.Append(restartBtn);
        }
        else
        {
            var hintLbl = Gtk.Label.New(T("In-app updates are only available for the AppImage package."));
            hintLbl.SetHalign(Gtk.Align.Start);
            hintLbl.SetWrap(true);
            hintLbl.AddCssClass("dim-label");
            body.Append(hintLbl);

            var closeBtn = Gtk.Button.NewWithLabel(T("Close"));
            closeBtn.AddCssClass("pill");
            closeBtn.OnClicked += (_, _) => dialog.Close();

            var openBtn = Gtk.Button.NewWithLabel(T("Open Release Page"));
            openBtn.SetName("update-open-release-button");
            openBtn.AddCssClass("suggested-action");
            openBtn.AddCssClass("pill");
            openBtn.OnClicked += (_, _) =>
            {
                _ = OpenReleaseUriAsync(rel.ReleaseUrl);
                dialog.Close();
            };

            btnBox.Append(closeBtn);
            btnBox.Append(openBtn);
        }

        body.Append(btnBox);
        toolbar.SetContent(body);
        dialog.SetChild(toolbar);
        dialog.Present(Window);
    }

    private async Task OpenReleaseUriAsync(string url)
    {
        try
        {
            var launcher = Gtk.UriLauncher.New(url);
            await launcher.LaunchAsync(Window);
        }
        catch
        {
            ShowToast(T("Could not open release page."));
        }
    }

    private void ScheduleAutoCliCommandSync()
    {
        if (!_autoInstallCliCommand)
        {
            return;
        }

        var manager = _cliCommandManager;
        var store = _store;
        Task.Run(() => manager.SyncOnStartup(store));
    }

    public void ShowCliCommandDialog()
    {
        var dialog = Adw.Dialog.New();
        dialog.SetTitle(T("CLI Command"));
        dialog.SetContentWidth(500);

        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(Adw.HeaderBar.New());

        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 16);
        body.SetMarginTop(16);
        body.SetMarginBottom(20);
        body.SetMarginStart(20);
        body.SetMarginEnd(20);

        var introLbl = Gtk.Label.New(T("Make the archive-installer command available in your terminal so you can run CLI commands directly without typing flatpak run or the AppImage path."));
        introLbl.SetHalign(Gtk.Align.Start);
        introLbl.SetWrap(true);
        introLbl.SetXalign(0.0f);
        introLbl.AddCssClass("dim-label");
        body.Append(introLbl);

        var group = Adw.PreferencesGroup.New();

        var statusRow = Adw.ActionRow.New();
        statusRow.SetName("cli-command-status-row");
        statusRow.SetUseMarkup(false);
        statusRow.SetTitle(T("Status"));
        group.Add(statusRow);

        var userRow = Adw.ActionRow.New();
        userRow.SetUseMarkup(false);
        userRow.SetTitle(T("Current User"));
        group.Add(userRow);

        var systemRow = Adw.ActionRow.New();
        systemRow.SetUseMarkup(false);
        systemRow.SetTitle(T("System-Wide"));
        group.Add(systemRow);

        body.Append(group);

        var pathHint = Gtk.Label.New(string.Empty);
        pathHint.SetHalign(Gtk.Align.Start);
        pathHint.SetWrap(true);
        pathHint.SetXalign(0.0f);
        pathHint.AddCssClass("caption");
        pathHint.AddCssClass("dim-label");
        pathHint.SetVisible(false);
        body.Append(pathHint);

        var actionBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        actionBox.SetHalign(Gtk.Align.End);
        actionBox.SetMarginTop(4);

        var removeBtn = Gtk.Button.NewWithLabel(T("Remove"));
        removeBtn.SetName("cli-command-remove-button");
        removeBtn.AddCssClass("destructive-action");
        removeBtn.AddCssClass("pill");

        var systemBtn = Gtk.Button.NewWithLabel(T("Install System-Wide"));
        systemBtn.SetName("cli-command-install-system-button");
        systemBtn.AddCssClass("pill");

        var userBtn = Gtk.Button.NewWithLabel(T("Install for User"));
        userBtn.SetName("cli-command-install-user-button");
        userBtn.AddCssClass("suggested-action");
        userBtn.AddCssClass("pill");

        actionBox.Append(removeBtn);
        actionBox.Append(systemBtn);
        actionBox.Append(userBtn);
        body.Append(actionBox);

        var busy = false;

        void RefreshDialogState()
        {
            var st = _cliCommandManager.InspectStatus(_store);
            if (st.SystemInstalled)
            {
                statusRow.SetSubtitle(st.SystemUpToDate
                    ? T("Installed system-wide (%{path})", ("path", st.SystemPath))
                    : T("Installed system-wide, needs update (%{path})", ("path", st.SystemPath)));
            }
            else if (st.UserInstalled)
            {
                statusRow.SetSubtitle(st.UserUpToDate
                    ? T("Installed for current user (%{path})", ("path", st.UserPath))
                    : T("Installed for current user, needs update (%{path})", ("path", st.UserPath)));
            }
            else if (st.UserConflict || st.SystemConflict)
            {
                statusRow.SetSubtitle(T("Managed by another installation"));
            }
            else
            {
                statusRow.SetSubtitle(T("Not installed"));
            }

            userRow.SetSubtitle(st.UserConflict
                ? T("Existing unmanaged file at %{path}", ("path", st.UserPath))
                : st.UserInstalled
                    ? (st.UserUpToDate ? st.UserPath : T("Outdated at %{path}", ("path", st.UserPath)))
                    : T("Not installed (%{path})", ("path", st.UserPath)));

            systemRow.SetSubtitle(st.SystemConflict
                ? T("Existing unmanaged file at %{path}", ("path", st.SystemPath))
                : st.SystemInstalled
                    ? (st.SystemUpToDate ? st.SystemPath : T("Outdated at %{path}", ("path", st.SystemPath)))
                    : T("Not installed (%{path})", ("path", st.SystemPath)));

            if (!st.UserBinInPath && !st.SystemInstalled)
            {
                pathHint.SetText(T("Note: %{dir} is not currently in your PATH. Install system-wide or add it to your shell profile.", ("dir", Path.GetDirectoryName(st.UserPath) ?? "~/.local/bin")));
                pathHint.SetVisible(true);
            }
            else
            {
                pathHint.SetVisible(false);
            }

            userBtn.SetLabel(st.UserInstalled && !st.UserUpToDate ? T("Update for User") : T("Install for User"));
            systemBtn.SetLabel(st.SystemInstalled && !st.SystemUpToDate ? T("Update System-Wide") : T("Install System-Wide"));

            userBtn.SetSensitive(!busy && !st.UserConflict && !(st.UserInstalled && st.UserUpToDate));
            systemBtn.SetSensitive(!busy && !st.SystemConflict && !(st.SystemInstalled && st.SystemUpToDate));
            removeBtn.SetSensitive(!busy && st.AnyInstalled);
        }

        void SetBusy(bool value)
        {
            busy = value;
            dialog.SetCanClose(!value);
            RefreshDialogState();
        }

        userBtn.OnClicked += (_, _) =>
        {
            if (busy)
            {
                return;
            }

            SetBusy(true);
            RunPrivilegedBackground(
                T("Could not install CLI command."),
                () => _cliCommandManager.InstallUser(_store),
                onSuccess: () =>
                {
                    SetBusy(false);
                    ShowToast(T("CLI command installed at %{path}.", ("path", _cliCommandManager.UserCommandPath)));
                },
                onFailure: () => SetBusy(false));
        };

        systemBtn.OnClicked += (_, _) =>
        {
            if (busy)
            {
                return;
            }

            SetBusy(true);
            RunPrivilegedBackground(
                T("Could not install CLI command."),
                () => _cliCommandManager.InstallSystem(_store),
                onSuccess: () =>
                {
                    SetBusy(false);
                    ShowToast(T("CLI command installed at %{path}.", ("path", _cliCommandManager.SystemCommandPath)));
                },
                onFailure: () => SetBusy(false));
        };

        removeBtn.OnClicked += (_, _) =>
        {
            if (busy)
            {
                return;
            }

            SetBusy(true);
            RunPrivilegedBackground(
                T("Could not remove CLI command."),
                () => _cliCommandManager.RemoveAll(_store),
                onSuccess: () =>
                {
                    SetBusy(false);
                    ShowToast(T("CLI command removed."));
                },
                onFailure: () => SetBusy(false));
        };

        RefreshDialogState();

        toolbar.SetContent(body);
        dialog.SetChild(toolbar);
        dialog.Present(Window);
    }
}
