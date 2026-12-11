using System.Text;
using ArchiveInstaller.Core;
using static ArchiveInstaller.Core.I18n.I18n;

namespace ArchiveInstaller;

public sealed partial class MainWindow
{
    public void OpenArchive(string path)
    {
        if (_currentInstallBusy)
        {
            return;
        }

        _viewStack.SetVisibleChildName("install");
        _installNav.PopToTag("drop");

        _inspectCts?.Cancel();
        _inspectGen++;
        var gen = _inspectGen;
        var cts = new CancellationTokenSource();
        _inspectCts = cts;
        _inspectingArchive = true;
        _dropLoadingFileLabel.SetText(Path.GetFileName(path));
        _dropLoadingSpinner.SetSpinning(true);
        _dropZoneStack.SetVisibleChildName("loading");

        Task.Run(() =>
        {
            ArchiveInfo? info = null;
            Exception? err = null;
            try
            {
                info = ArchiveInspector.Inspect(path, cts.Token);
            }
            catch (Exception ex)
            {
                err = ex;
            }

            GtkHelpers.RunOnMainThread(() =>
            {
                if (_closed || gen != _inspectGen)
                {
                    return;
                }

                _inspectingArchive = false;
                _inspectCts = null;
                _dropLoadingSpinner.SetSpinning(false);
                _dropZoneStack.SetVisibleChildName("idle");

                if (info is not null)
                {
                    _currentArchive = info;
                    ShowPreviewPage(info);
                }
                else if (err is not OperationCanceledException)
                {
                    ShowArchiveOpenError(path, err);
                }
            });
        });
    }

    private void ShowArchiveOpenError(string path, Exception? error)
    {
        var message = error is UnsafeArchiveError
            ? T("Unsafe archive rejected: %{reason}", ("reason", error.Message))
            : T("Could not open archive: %{reason}", ("reason", error?.Message ?? string.Empty));

        var details = Gtk.TextView.New();
        details.SetEditable(false);
        details.SetWrapMode(Gtk.WrapMode.WordChar);
        details.SetTopMargin(8);
        details.SetBottomMargin(8);
        details.SetLeftMargin(8);
        details.SetRightMargin(8);
        details.GetBuffer().SetText(message, -1);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetMinContentHeight(130);
        scroll.SetChild(details);

        var dialog = Adw.AlertDialog.New(T("Archive"), Path.GetFileName(path));
        dialog.SetContentWidth(520);
        dialog.SetExtraChild(scroll);
        dialog.AddResponse("close", T("Close"));
        dialog.SetDefaultResponse("close");
        dialog.SetCloseResponse("close");
        dialog.Present(Window);
    }

    private void CancelArchiveInspection()
    {
        if (!_inspectingArchive)
        {
            return;
        }

        _inspectGen++;
        _inspectCts?.Cancel();
        _inspectCts = null;
        _inspectingArchive = false;
        _dropLoadingSpinner.SetSpinning(false);
        _dropZoneStack.SetVisibleChildName("idle");
    }

    private Adw.NavigationPage BuildDropPage()
    {
        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);

        var clamp = Adw.Clamp.New();
        clamp.SetMaximumSize(640);
        clamp.SetMarginStart(24);
        clamp.SetMarginEnd(24);
        clamp.SetVexpand(true);
        clamp.SetValign(Gtk.Align.Fill);

        var outer = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        outer.SetValign(Gtk.Align.Fill);
        outer.SetVexpand(true);

        var logoSlot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        logoSlot.SetVexpand(true);
        logoSlot.SetValign(Gtk.Align.Fill);

        var appLogo = Gtk.Image.NewFromIconName(Metadata.AppId);
        appLogo.SetName("app-logo");
        appLogo.SetPixelSize(84);
        appLogo.SetHalign(Gtk.Align.Center);
        appLogo.SetValign(Gtk.Align.Center);
        appLogo.SetVexpand(true);
        appLogo.SetMarginTop(16);
        appLogo.SetMarginBottom(16);
        appLogo.AddCssClass("icon-dropshadow");
        logoSlot.Append(appLogo);
        outer.Append(logoSlot);

        var dropBox = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        dropBox.SetName("archive-drop-zone");
        dropBox.AddCssClass("drop-zone");
        dropBox.SetHalign(Gtk.Align.Fill);
        dropBox.SetValign(Gtk.Align.Center);
        dropBox.SetVexpand(false);

        _dropZoneStack.SetTransitionType(Gtk.StackTransitionType.Crossfade);
        _dropZoneStack.SetTransitionDuration(150);
        _dropZoneStack.SetVhomogeneous(true);

        var idleBox = Gtk.Box.New(Gtk.Orientation.Vertical, 14);
        idleBox.SetValign(Gtk.Align.Center);

        var icon = Gtk.Image.NewFromIconName("archive-installer-drop-symbolic");
        icon.SetPixelSize(64);
        icon.AddCssClass("dim-label");
        idleBox.Append(icon);

        var titleLbl = Gtk.Label.New(T("Drop a Linux archive here"));
        titleLbl.AddCssClass("title-2");
        titleLbl.SetWrap(true);
        titleLbl.SetJustify(Gtk.Justification.Center);
        idleBox.Append(titleLbl);

        var descLbl = Gtk.Label.New(T("Click anywhere in this area to choose a file, or right-click an archive and select Open With Archive Installer."));
        descLbl.AddCssClass("dim-label");
        descLbl.SetWrap(true);
        descLbl.SetJustify(Gtk.Justification.Center);
        idleBox.Append(descLbl);

        var formatsLbl = Gtk.Label.New(".tar.gz · .tgz · .tar.xz · .tar.zst · .tar.bz2 · .tar · .zip · .deb");
        formatsLbl.AddCssClass("caption");
        formatsLbl.AddCssClass("dim-label");
        idleBox.Append(formatsLbl);

        var chooseBtn = Gtk.Button.NewWithLabel(T("Choose Archive…"));
        chooseBtn.SetName("choose-archive-button");
        chooseBtn.AddCssClass("suggested-action");
        chooseBtn.AddCssClass("pill");
        chooseBtn.SetHalign(Gtk.Align.Center);
        chooseBtn.SetMarginTop(8);
        chooseBtn.OnClicked += (_, _) => _ = OpenArchiveFileDialogAsync();
        idleBox.Append(chooseBtn);

        var loadingBox = Gtk.Box.New(Gtk.Orientation.Vertical, 12);
        loadingBox.SetName("archive-drop-loading");
        loadingBox.SetValign(Gtk.Align.Center);

        _dropLoadingSpinner.SetSizeRequest(48, 48);
        _dropLoadingSpinner.SetHalign(Gtk.Align.Center);
        loadingBox.Append(_dropLoadingSpinner);

        var loadingTitle = Gtk.Label.New(T("Analyzing Archive…"));
        loadingTitle.AddCssClass("title-2");
        loadingTitle.SetWrap(true);
        loadingTitle.SetJustify(Gtk.Justification.Center);
        loadingBox.Append(loadingTitle);

        _dropLoadingFileLabel.AddCssClass("heading");
        _dropLoadingFileLabel.SetEllipsize(Pango.EllipsizeMode.Middle);
        _dropLoadingFileLabel.SetHalign(Gtk.Align.Center);
        loadingBox.Append(_dropLoadingFileLabel);

        var loadingDesc = Gtk.Label.New(T("Reading archive contents and checking safety…"));
        loadingDesc.AddCssClass("dim-label");
        loadingDesc.SetWrap(true);
        loadingDesc.SetJustify(Gtk.Justification.Center);
        loadingBox.Append(loadingDesc);

        var cancelInspectBtn = Gtk.Button.NewWithLabel(T("Cancel"));
        cancelInspectBtn.SetName("cancel-inspect-button");
        cancelInspectBtn.AddCssClass("pill");
        cancelInspectBtn.SetHalign(Gtk.Align.Center);
        cancelInspectBtn.SetMarginTop(4);
        cancelInspectBtn.OnClicked += (_, _) => CancelArchiveInspection();
        loadingBox.Append(cancelInspectBtn);

        _dropZoneStack.AddNamed(idleBox, "idle");
        _dropZoneStack.AddNamed(loadingBox, "loading");
        _dropZoneStack.SetVisibleChildName("idle");
        dropBox.Append(_dropZoneStack);

        var click = Gtk.GestureClick.New();
        click.OnReleased += (_, _) =>
        {
            if (!_inspectingArchive)
            {
                _ = OpenArchiveFileDialogAsync();
            }
        };
        dropBox.AddController(click);
        dropBox.AddController(GtkHelpers.CreateFileDropTarget(dropBox, OpenArchive));

        outer.Append(dropBox);

        var bottomSlot = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        bottomSlot.SetVexpand(true);
        bottomSlot.SetValign(Gtk.Align.Fill);

        var hint = Gtk.Label.New(T("Archives are safely unpacked into %{root} with automatic timestamped backups on overwrite.", ("root", _installer.OptRoot)));
        hint.AddCssClass("dim-label");
        hint.SetWrap(true);
        hint.SetJustify(Gtk.Justification.Center);
        hint.SetValign(Gtk.Align.Start);
        hint.SetMarginTop(18);
        hint.SetMarginBottom(16);
        bottomSlot.Append(hint);
        outer.Append(bottomSlot);

        clamp.SetChild(outer);
        scroll.SetChild(clamp);

        return Adw.NavigationPage.NewWithTag(scroll, T("Install"), "drop");
    }

    private void ShowPreviewPage(ArchiveInfo info)
    {
        _installNav.PopToTag("drop");

        var installer = _installer;
        var suggestedFolder = _store.SuggestedFolderName(info.NormalizedName);
        var usedMapping = suggestedFolder != info.NormalizedName;

        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);

        var clamp = Adw.Clamp.New();
        clamp.SetMaximumSize(680);
        clamp.SetMarginTop(20);
        clamp.SetMarginBottom(28);
        clamp.SetMarginStart(20);
        clamp.SetMarginEnd(20);

        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 20);

        var conflictBanner = Adw.Banner.New(string.Empty);
        conflictBanner.SetUseMarkup(false);
        conflictBanner.SetRevealed(false);
        body.Append(conflictBanner);

        var infoGroup = Adw.PreferencesGroup.New();
        infoGroup.SetTitle(T("Archive Information"));

        var fileRow = Adw.ActionRow.New();
        fileRow.SetUseMarkup(false);
        fileRow.SetTitle(T("Archive"));
        fileRow.SetSubtitle(info.ArchiveName);
        fileRow.AddPrefix(Gtk.Image.NewFromIconName("archive-installer-archive-symbolic"));
        infoGroup.Add(fileRow);

        var formatRow = Adw.ActionRow.New();
        formatRow.SetUseMarkup(false);
        formatRow.SetTitle(T("Format & Size"));
        var sizeDetail = $"{info.FormatLabel} · {ArchiveInspector.FormatBytes(info.CompressedSize)} → {ArchiveInspector.FormatBytes(info.UncompressedSize)}";
        if (installer.FreeSpaceBytes() is { } freeBytes)
        {
            sizeDetail += " · " + T("%{free} free", ("free", ArchiveInspector.FormatBytes(freeBytes)));
        }

        formatRow.SetSubtitle(sizeDetail);
        infoGroup.Add(formatRow);

        if (info.DetectedVersion is { } ver)
        {
            var verRow = Adw.ActionRow.New();
            verRow.SetUseMarkup(false);
            verRow.SetTitle(T("Detected Version"));
            verRow.SetSubtitle(ver);
            infoGroup.Add(verRow);
        }

        var structRow = Adw.ActionRow.New();
        structRow.SetUseMarkup(false);
        structRow.SetTitle(T("Archive Structure"));
        structRow.SetSubtitle(info.SingleRootDir is { } rootDir
            ? T("Single top-level folder (%{dir}) — contents will be extracted cleanly into target", ("dir", rootDir))
            : T("Flat archive (%{count} files) — target directory will be created", ("count", info.FileCount)));
        infoGroup.Add(structRow);

        body.Append(infoGroup);

        Adw.SwitchRow? buildSwitch = null;
        Gtk.TextView? buildCommandsView = null;
        var toolsChecked = true;
        IReadOnlyList<string> missingBuildTools = [];
        Action? runToolCheck = null;
        Action? updateTargetStateRef = null;

        if (info.SourceProject is { IsBuildable: true } src)
        {
            toolsChecked = false;
            if (src.IsLikelySource && !src.IsAutoBuildSupported)
            {
                var warnCard = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
                warnCard.SetName("source-no-auto-build-warning");
                warnCard.AddCssClass("build-hints-card");

                var warnTitle = Gtk.Label.New(T("Source Code Archive Without Automatic Build"));
                warnTitle.SetHalign(Gtk.Align.Start);
                warnTitle.AddCssClass("heading");
                warnCard.Append(warnTitle);

                var warnLbl = Gtk.Label.New(T(
                    "This archive appears to be a %{system} source-code repository with no ready-to-run Linux executables. Look for a prebuilt Linux release on the project's download page, or review the build instructions and enter custom build commands below.",
                    ("system", src.BuildSystem.DisplayName())));
                warnLbl.SetHalign(Gtk.Align.Start);
                warnLbl.SetWrap(true);
                warnLbl.SetSelectable(true);
                warnCard.Append(warnLbl);
                body.Append(warnCard);
            }

            if (src.HasGitLfs)
            {
                var lfsCard = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
                lfsCard.SetName("git-lfs-warning");
                lfsCard.AddCssClass("build-hints-card");

                var lfsTitle = Gtk.Label.New(T("Incomplete Git LFS Repository Snapshot"));
                lfsTitle.SetHalign(Gtk.Align.Start);
                lfsTitle.AddCssClass("heading");
                lfsCard.Append(lfsTitle);

                var lfsLbl = Gtk.Label.New(T(
                    "This archive references Git LFS files that are usually missing from downloaded repository archives. Building from source may fail — download an official release archive instead."));
                lfsLbl.SetHalign(Gtk.Align.Start);
                lfsLbl.SetWrap(true);
                lfsLbl.SetSelectable(true);
                lfsCard.Append(lfsLbl);
                body.Append(lfsCard);
            }

            var buildGroup = Adw.PreferencesGroup.New();
            buildGroup.SetTitle(T("Source Code Build"));
            buildGroup.SetDescription(
                src.IsLikelySource && src.IsAutoBuildSupported
                    ? T("This archive appears to contain source code (%{system}) rather than prebuilt binaries.", ("system", src.BuildSystem.DisplayName()))
                    : src.IsLikelySource
                        ? T("Source code (%{system}) was detected, but this project type has no automatic /opt build recipe.", ("system", src.BuildSystem.DisplayName()))
                        : T("Build files (%{system}) were detected alongside existing executables. You can extract as-is or build from source.", ("system", src.BuildSystem.DisplayName())));

            var sw = Adw.SwitchRow.New();
            sw.SetUseMarkup(false);
            sw.SetName("build-from-source-switch");
            sw.SetTitle(T("Build from source before installing"));
            var signalParts = src.ProReasons.ToList();
            if (src.ContraReasons.Count > 0)
            {
                signalParts.Add(string.Join(", ", src.ContraReasons));
            }

            sw.SetSubtitle($"{src.BuildSystem.DisplayName()} · {string.Join(" · ", signalParts)}");
            sw.SetActive(src.IsLikelySource && src.IsAutoBuildSupported);
            buildSwitch = sw;
            buildGroup.Add(sw);

            var toolsRow = Adw.ActionRow.New();
            toolsRow.SetUseMarkup(false);
            toolsRow.SetName("build-tools-row");
            toolsRow.SetTitle(T("Build Tools"));
            toolsRow.SetSubtitle(T("Checking installed build tools…"));
            toolsRow.SetVisible(sw.GetActive());

            var toolsWarnIcon = Gtk.Image.NewFromIconName("archive-installer-warning-symbolic");
            toolsWarnIcon.SetVisible(false);
            toolsRow.AddPrefix(toolsWarnIcon);

            var recheckBtn = Gtk.Button.NewFromIconName("archive-installer-refresh-symbolic");
            recheckBtn.SetName("recheck-build-tools-button");
            recheckBtn.SetTooltipText(T("Re-check build tools"));
            recheckBtn.SetValign(Gtk.Align.Center);
            recheckBtn.AddCssClass("flat");
            toolsRow.AddSuffix(recheckBtn);
            buildGroup.Add(toolsRow);

            var errCard = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
            errCard.SetName("missing-build-tools-error");
            errCard.AddCssClass("build-error-card");
            errCard.SetVisible(false);

            var errTitle = Gtk.Label.New(T("Required Build Tools Missing"));
            errTitle.SetHalign(Gtk.Align.Start);
            errTitle.AddCssClass("heading");
            errCard.Append(errTitle);

            var errLbl = Gtk.Label.New(string.Empty);
            errLbl.SetHalign(Gtk.Align.Start);
            errLbl.SetWrap(true);
            errLbl.SetSelectable(true);
            errCard.Append(errLbl);

            var srcInfo = src;
            var checker = _toolChecker;
            long checkGen = 0;

            void DoToolCheck()
            {
                checkGen++;
                var myGen = checkGen;
                toolsChecked = false;
                missingBuildTools = [];
                toolsWarnIcon.SetVisible(false);
                errCard.SetVisible(false);
                toolsRow.SetSubtitle(T("Checking installed build tools…"));
                recheckBtn.SetSensitive(false);
                updateTargetStateRef?.Invoke();

                Task.Run(() =>
                {
                    ToolCheckResult res;
                    try
                    {
                        res = SourceBuilder.CheckTools(srcInfo, checker);
                    }
                    catch
                    {
                        res = new ToolCheckResult([], [], [], []);
                    }

                    GtkHelpers.RunOnMainThread(() =>
                    {
                        if (_closed || myGen != checkGen)
                        {
                            return;
                        }

                        toolsChecked = true;
                        missingBuildTools = res.Missing;
                        recheckBtn.SetSensitive(true);
                        if (res.AllAvailable)
                        {
                            toolsWarnIcon.SetVisible(false);
                            errCard.SetVisible(false);
                            toolsRow.SetSubtitle(T("Available: %{tools}", ("tools", string.Join(", ", res.Available))));
                        }
                        else
                        {
                            toolsWarnIcon.SetVisible(true);
                            toolsRow.SetSubtitle(T("Missing required tools: %{tools}", ("tools", string.Join(", ", res.Missing))));
                            errLbl.SetText(T(
                                "Install %{tools} using your system package manager and click Re-check, or disable source building to extract the archive as-is.",
                                ("tools", string.Join(", ", res.Missing))));
                            errCard.SetVisible(sw.GetActive());
                        }

                        updateTargetStateRef?.Invoke();
                    });
                });
            }

            runToolCheck = DoToolCheck;
            recheckBtn.OnClicked += (_, _) => DoToolCheck();

            if (src.ReadmeFiles.Count > 0)
            {
                var readmeRow = Adw.ActionRow.New();
                readmeRow.SetUseMarkup(false);
                readmeRow.SetName("view-source-readme-row");
                readmeRow.SetTitle(T("View Build Instructions"));
                readmeRow.SetSubtitle(string.Join(" · ", src.ReadmeFiles.Take(2)));
                readmeRow.SetActivatable(true);
                readmeRow.AddSuffix(Gtk.Image.NewFromIconName("go-next-symbolic"));
                var readmes = src.ReadmeFiles;
                readmeRow.OnActivated += (_, _) => OpenSourceDocDialog(info, readmes);
                buildGroup.Add(readmeRow);
            }

            var cmdExpander = Adw.ExpanderRow.New();
            cmdExpander.SetUseMarkup(false);
            cmdExpander.SetName("build-commands-expander");
            cmdExpander.SetTitle(T("Customize Build Commands"));
            cmdExpander.SetSubtitle(T("Runs unprivileged with $PREFIX set to target folder and $STAGE for staging"));
            cmdExpander.SetVisible(sw.GetActive());

            var cmdBox = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
            cmdBox.SetMarginTop(10);
            cmdBox.SetMarginBottom(10);
            cmdBox.SetMarginStart(12);
            cmdBox.SetMarginEnd(12);

            var cmdScroll = Gtk.ScrolledWindow.New();
            cmdScroll.SetSizeRequest(-1, 110);

            var cmdView = Gtk.TextView.New();
            cmdView.SetName("build-commands-view");
            cmdView.SetEditable(true);
            cmdView.SetMonospace(true);
            cmdView.SetWrapMode(Gtk.WrapMode.None);
            cmdView.AddCssClass("build-log-view");
            cmdView.GetBuffer().SetText(src.DefaultCommands, -1);
            buildCommandsView = cmdView;

            cmdScroll.SetChild(cmdView);
            cmdBox.Append(cmdScroll);

            var cmdRow = Adw.PreferencesRow.New();
            cmdRow.SetActivatable(false);
            cmdRow.SetChild(cmdBox);
            cmdExpander.AddRow(cmdRow);
            buildGroup.Add(cmdExpander);

            sw.OnNotify += (_, args) =>
            {
                if (args.Pspec.GetName() != "active")
                {
                    return;
                }

                var active = sw.GetActive();
                toolsRow.SetVisible(active);
                cmdExpander.SetVisible(active);
                errCard.SetVisible(active && toolsChecked && missingBuildTools.Count > 0);
            };

            body.Append(buildGroup);
            body.Append(errCard);
        }
        else if (info.ExecutableCandidates.Count == 0)
        {
            var noExecCard = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
            noExecCard.SetName("no-executables-warning");
            noExecCard.AddCssClass("build-hints-card");

            var noExecTitle = Gtk.Label.New(T("No Linux Executables Detected"));
            noExecTitle.SetHalign(Gtk.Align.Start);
            noExecTitle.AddCssClass("heading");
            noExecCard.Append(noExecTitle);

            var noExecLbl = Gtk.Label.New(T(
                "No runnable Linux binaries were found in the root folder or bin/. This archive may contain source code, data files, or binaries for another operating system."));
            noExecLbl.SetHalign(Gtk.Align.Start);
            noExecLbl.SetWrap(true);
            noExecLbl.SetSelectable(true);
            noExecCard.Append(noExecLbl);
            body.Append(noExecCard);
        }

        // Target installation group
        var targetGroup = Adw.PreferencesGroup.New();
        targetGroup.SetTitle(T("Installation Target"));
        if (usedMapping)
        {
            targetGroup.SetDescription(T("Restored your previously customized folder name for %{norm}.", ("norm", info.NormalizedName)));
        }

        var folderEntry = Adw.EntryRow.New();
        folderEntry.SetUseMarkup(false);
        folderEntry.SetName("target-folder-entry");
        folderEntry.SetTitle(T("Folder Name"));
        folderEntry.SetText(suggestedFolder);
        targetGroup.Add(folderEntry);

        var pathRow = Adw.ActionRow.New();
        pathRow.SetUseMarkup(false);
        pathRow.SetName("target-path-row");
        pathRow.SetTitle(T("Target Directory"));
        pathRow.AddPrefix(Gtk.Image.NewFromIconName("archive-installer-folder-symbolic"));
        targetGroup.Add(pathRow);

        var statusRow = Adw.ActionRow.New();
        statusRow.SetUseMarkup(false);
        statusRow.SetName("target-status-row");
        statusRow.SetTitle(T("Action"));
        targetGroup.Add(statusRow);

        body.Append(targetGroup);

        // Expandable contents preview
        var contentsGroup = Adw.PreferencesGroup.New();
        var expander = Adw.ExpanderRow.New();
        expander.SetUseMarkup(false);
        expander.SetTitle(T("Archive Contents"));
        expander.SetSubtitle(T("%{files} files in %{dirs} folders", ("files", info.FileCount), ("dirs", info.DirCount)));

        if (info.DesktopFiles.Count > 0)
        {
            var dRow = Adw.ActionRow.New();
            dRow.SetUseMarkup(false);
            dRow.SetTitle(T("Included .desktop files"));
            dRow.SetSubtitle(string.Join(", ", info.DesktopFiles));
            expander.AddRow(dRow);
        }

        if (info.ExecutableCandidates.Count > 0)
        {
            var eRow = Adw.ActionRow.New();
            eRow.SetUseMarkup(false);
            eRow.SetTitle(T("Detected executables"));
            eRow.SetSubtitle(string.Join(", ", info.ExecutableCandidates.Take(10)));
            expander.AddRow(eRow);
        }

        foreach (var entry in info.TopLevelEntries.Take(15))
        {
            var itemRow = Adw.ActionRow.New();
            itemRow.SetUseMarkup(false);
            itemRow.SetTitle(entry);
            expander.AddRow(itemRow);
        }

        if (info.TopLevelEntries.Count > 15)
        {
            var moreRow = Adw.ActionRow.New();
            moreRow.SetUseMarkup(false);
            moreRow.SetTitle(T("… and %{more} more entries", ("more", info.TopLevelEntries.Count - 15)));
            expander.AddRow(moreRow);
        }

        contentsGroup.Add(expander);
        body.Append(contentsGroup);

        Adw.SwitchRow? skipProfile = null;
        if (info.OmittedAppArmorProfile is { } profile)
        {
            var consentGroup = Adw.PreferencesGroup.New();
            skipProfile = Adw.SwitchRow.New();
            skipProfile.SetUseMarkup(false);
            skipProfile.SetTitle(T("Import without AppArmor profile (the app may not start)"));
            skipProfile.SetSubtitle(T("The profile %{profile} will not be installed. Installation is only possible when this switch is on.", ("profile", profile)));
            var warning = Gtk.Image.NewFromIconName("archive-installer-warning-symbolic");
            warning.AddCssClass("warning");
            skipProfile.AddPrefix(warning);
            consentGroup.Add(skipProfile);
            body.Append(consentGroup);
        }

        // Action buttons
        var actionsBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        actionsBox.SetHalign(Gtk.Align.End);

        var cancelBtn = Gtk.Button.NewWithLabel(T("Back"));
        cancelBtn.OnClicked += (_, _) => _installNav.PopToTag("drop");
        actionsBox.Append(cancelBtn);

        var installBtn = Gtk.Button.NewWithLabel(T("Install"));
        installBtn.SetName("confirm-install-button");
        installBtn.AddCssClass("suggested-action");
        installBtn.AddCssClass("pill");
        actionsBox.Append(installBtn);

        body.Append(actionsBox);

        void UpdateTargetState()
        {
            var rawName = folderEntry.GetText().Trim();
            var valid = Normalizer.IsValidFolderName(rawName);
            var buildMode = buildSwitch?.GetActive() == true;
            var toolsBlocked = buildMode && (!toolsChecked || missingBuildTools.Count > 0);
            var sourceExtractOnly = !buildMode && info.ExecutableCandidates.Count == 0 && info.SourceProject?.IsLikelySource == true;

            if (sourceExtractOnly)
            {
                installBtn.RemoveCssClass("suggested-action");
            }
            else
            {
                installBtn.AddCssClass("suggested-action");
            }

            if (!valid)
            {
                pathRow.SetSubtitle(T("Invalid folder name"));
                statusRow.SetSubtitle(T("Use letters, numbers, hyphens, underscores, or dots (not starting with a dot)."));
                conflictBanner.SetRevealed(false);
                installBtn.SetSensitive(false);
                installBtn.SetTooltipText(null);
                installBtn.SetLabel(buildMode ? T("Build & Install") : (sourceExtractOnly ? T("Extract Anyway") : T("Install")));
            }
            else
            {
                var targetPath = installer.TargetPathFor(rawName);
                pathRow.SetSubtitle(targetPath);
                var exists = installer.TargetExists(rawName);
                installBtn.SetSensitive(!_currentInstallBusy && !toolsBlocked && skipProfile?.GetActive() != false);
                installBtn.SetTooltipText(buildMode && toolsChecked && missingBuildTools.Count > 0
                    ? T("Install the missing build tools before building from source.")
                    : null);

                if (exists)
                {
                    var bakName = Path.GetFileName(installer.BackupPathFor(rawName));
                    statusRow.SetSubtitle(T("Overwrite existing installation (previous version backed up to %{bak})", ("bak", bakName)));
                    conflictBanner.SetTitle(T("%{path} already exists — will be moved to %{bak}", ("path", targetPath), ("bak", bakName)));
                    conflictBanner.SetRevealed(true);
                    installBtn.SetLabel(buildMode ? T("Build & Overwrite") : T("Overwrite"));
                }
                else
                {
                    statusRow.SetSubtitle(T("Fresh installation into %{path}", ("path", targetPath)));
                    conflictBanner.SetRevealed(false);
                    installBtn.SetLabel(buildMode ? T("Build & Install") : (sourceExtractOnly ? T("Extract Anyway") : T("Install")));
                }
            }
        }

        updateTargetStateRef = UpdateTargetState;
        if (skipProfile is not null)
        {
            skipProfile.OnNotify += (_, args) =>
            {
                if (args.Pspec.GetName() == "active")
                {
                    UpdateTargetState();
                }
            };
        }
        folderEntry.OnChanged += (_, _) => UpdateTargetState();
        if (buildSwitch is not null)
        {
            buildSwitch.OnNotify += (_, args) =>
            {
                if (args.Pspec.GetName() == "active")
                {
                    UpdateTargetState();
                }
            };
        }

        UpdateTargetState();
        runToolCheck?.Invoke();

        installBtn.OnClicked += (_, _) =>
        {
            var chosen = folderEntry.GetText().Trim();
            if (!Normalizer.IsValidFolderName(chosen))
            {
                return;
            }

            if (buildSwitch?.GetActive() == true)
            {
                if (!toolsChecked || missingBuildTools.Count > 0)
                {
                    return;
                }

                var commandsText = (buildCommandsView?.GetBuffer().Text ?? string.Empty).Trim();
                StartSourceBuild(info, chosen, commandsText);
            }
            else
            {
                StartInstallation(info, chosen, skipProfile?.GetActive() == true);
            }
        };

        clamp.SetChild(body);
        scroll.SetChild(clamp);

        var pageToolbar = Adw.ToolbarView.New();
        var pageHeader = Adw.HeaderBar.New();
        pageHeader.SetShowEndTitleButtons(false);
        pageHeader.SetShowStartTitleButtons(false);
        pageToolbar.AddTopBar(pageHeader);
        pageToolbar.SetContent(scroll);

        var page = Adw.NavigationPage.NewWithTag(pageToolbar, info.DisplayName, "preview");
        _installNav.Push(page);
    }

    private void OpenSourceDocDialog(ArchiveInfo info, IReadOnlyList<string> readmeFiles)
    {
        var dialog = Adw.Dialog.New();
        dialog.SetTitle(T("Build Instructions"));
        dialog.SetContentWidth(640);
        dialog.SetContentHeight(540);
        var dialogClosed = false;
        dialog.OnClosed += (_, _) => dialogClosed = true;

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        header.SetShowStartTitleButtons(false);
        header.SetShowEndTitleButtons(false);

        var closeBtn = Gtk.Button.NewWithLabel(T("Close"));
        closeBtn.OnClicked += (_, _) => dialog.Close();
        header.PackEnd(closeBtn);
        toolbar.AddTopBar(header);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetVexpand(true);

        var textView = Gtk.TextView.New();
        textView.SetEditable(false);
        textView.SetCursorVisible(false);
        textView.SetMonospace(true);
        textView.SetWrapMode(Gtk.WrapMode.WordChar);
        textView.SetMarginTop(14);
        textView.SetMarginBottom(14);
        textView.SetMarginStart(16);
        textView.SetMarginEnd(16);
        textView.GetBuffer().SetText(T("Loading documentation…"), -1);

        scroll.SetChild(textView);
        toolbar.SetContent(scroll);
        dialog.SetChild(toolbar);
        dialog.Present(Window);

        var archivePath = info.ArchivePath;
        var singleRoot = info.SingleRootDir;
        var files = readmeFiles.Take(2).ToList();

        Task.Run(() =>
        {
            var sections = new List<string>();
            foreach (var rel in files)
            {
                var content = SourceBuilder.ExtractDocFile(archivePath, singleRoot, rel);
                if (content is not null)
                {
                    sections.Add($"=== {rel} ===\n\n{content.Trim()}");
                }
            }

            var joined = string.Join("\n\n", sections);
            GtkHelpers.RunOnMainThread(() =>
            {
                if (_closed || dialogClosed)
                {
                    return;
                }

                textView.GetBuffer().SetText(
                    string.IsNullOrEmpty(joined) ? T("Could not read documentation files from archive.") : joined,
                    -1);
            });
        });
    }

    private void StartSourceBuild(ArchiveInfo info, string folderName, string commands, bool replacePage = false)
    {
        if (_currentInstallBusy)
        {
            return;
        }

        _currentInstallBusy = true;
        SourceBuilder.CleanupWorkspace(_pendingBuildWorkspace);
        _pendingBuildWorkspace = null;

        var installer = _installer;
        var targetPath = installer.TargetPathFor(folderName);
        var cts = new CancellationTokenSource();
        _buildCts = cts;

        var outer = Gtk.Box.New(Gtk.Orientation.Vertical, 14);
        outer.SetMarginTop(18);
        outer.SetMarginBottom(22);
        outer.SetMarginStart(20);
        outer.SetMarginEnd(20);
        outer.SetVexpand(true);

        var headerBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 14);
        headerBox.SetValign(Gtk.Align.Center);

        var spinner = Gtk.Spinner.New();
        spinner.SetSpinning(true);
        spinner.SetSizeRequest(36, 36);
        spinner.SetValign(Gtk.Align.Center);
        headerBox.Append(spinner);

        var warnIcon = Gtk.Image.NewFromIconName("archive-installer-warning-symbolic");
        warnIcon.SetPixelSize(36);
        warnIcon.SetValign(Gtk.Align.Center);
        warnIcon.SetVisible(false);
        headerBox.Append(warnIcon);

        var titleBox = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        titleBox.SetHexpand(true);

        var statusTitle = Gtk.Label.New(T("Building %{name}…", ("name", folderName)));
        statusTitle.SetHalign(Gtk.Align.Start);
        statusTitle.AddCssClass("title-2");
        titleBox.Append(statusTitle);

        var statusSubtitle = Gtk.Label.New(T("Extracting source archive and compiling unprivileged…"));
        statusSubtitle.SetHalign(Gtk.Align.Start);
        statusSubtitle.SetWrap(true);
        statusSubtitle.AddCssClass("dim-label");
        titleBox.Append(statusSubtitle);

        headerBox.Append(titleBox);
        outer.Append(headerBox);

        var hintsBox = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        hintsBox.SetName("build-failure-hints");
        hintsBox.AddCssClass("build-hints-card");
        hintsBox.SetVisible(false);

        var failureSummaryLbl = Gtk.Label.New(T(
            "The build failed. Required build tools, development libraries/headers, or custom flags may be missing — inspect the build log below for details."));
        failureSummaryLbl.SetHalign(Gtk.Align.Start);
        failureSummaryLbl.SetWrap(true);
        failureSummaryLbl.SetSelectable(true);
        hintsBox.Append(failureSummaryLbl);

        var hintsDetailLbl = Gtk.Label.New(string.Empty);
        hintsDetailLbl.SetName("build-failure-hints-detail");
        hintsDetailLbl.SetHalign(Gtk.Align.Start);
        hintsDetailLbl.SetWrap(true);
        hintsDetailLbl.SetSelectable(true);
        hintsDetailLbl.AddCssClass("caption");
        hintsDetailLbl.SetVisible(false);
        hintsBox.Append(hintsDetailLbl);
        outer.Append(hintsBox);

        var logScroll = Gtk.ScrolledWindow.New();
        logScroll.SetVexpand(true);
        logScroll.SetSizeRequest(-1, 260);

        var logView = Gtk.TextView.New();
        logView.SetName("build-output-view");
        logView.SetEditable(false);
        logView.SetCursorVisible(false);
        logView.SetMonospace(true);
        logView.SetWrapMode(Gtk.WrapMode.WordChar);
        logView.AddCssClass("build-log-view");
        var logBuffer = logView.GetBuffer();
        logBuffer.GetEndIter(out var initEnd);
        var endMark = logBuffer.CreateMark("end", initEnd, false);

        logScroll.SetChild(logView);
        outer.Append(logScroll);

        var actionsBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        actionsBox.SetHalign(Gtk.Align.End);

        var copyLogBtn = Gtk.Button.NewWithLabel(T("Copy Log"));
        copyLogBtn.SetName("build-copy-log-button");
        copyLogBtn.AddCssClass("pill");
        copyLogBtn.OnClicked += (_, _) =>
        {
            var display = Gdk.Display.GetDefault();
            if (display is not null)
            {
                display.GetClipboard().SetText(logBuffer.Text ?? string.Empty);
                ShowToast(T("Build log copied to clipboard."));
            }
        };
        actionsBox.Append(copyLogBtn);

        var cancelBtn = Gtk.Button.NewWithLabel(T("Cancel"));
        cancelBtn.SetName("cancel-build-button");
        cancelBtn.AddCssClass("destructive-action");
        cancelBtn.AddCssClass("pill");
        cancelBtn.OnClicked += (_, _) =>
        {
            cancelBtn.SetSensitive(false);
            statusSubtitle.SetText(T("Cancelling build…"));
            cts.Cancel();
        };
        actionsBox.Append(cancelBtn);

        outer.Append(actionsBox);

        var clamp = Adw.Clamp.New();
        clamp.SetMaximumSize(780);
        clamp.SetChild(outer);

        var pageToolbar = Adw.ToolbarView.New();
        var pageHeader = Adw.HeaderBar.New();
        pageHeader.SetShowEndTitleButtons(false);
        pageHeader.SetShowStartTitleButtons(false);
        pageToolbar.AddTopBar(pageHeader);
        pageToolbar.SetContent(clamp);

        if (replacePage)
        {
            _installNav.Pop();
        }

        var progressPage = Adw.NavigationPage.New(pageToolbar, T("Building"));
        progressPage.SetCanPop(false);
        _installNav.Push(progressPage);

        var chunkQueue = new System.Collections.Concurrent.ConcurrentQueue<string>();

        void DrainChunks()
        {
            var sb = new StringBuilder();
            while (chunkQueue.TryDequeue(out var chunk))
            {
                sb.Append(chunk);
            }

            var text = SourceBuilder.StripAnsi(sb.ToString());
            if (!string.IsNullOrEmpty(text))
            {
                logBuffer.GetEndIter(out var iter);
                logBuffer.Insert(iter, text, Encoding.UTF8.GetByteCount(text));
                logView.ScrollToMark(endMark, 0.0, false, 0.0, 1.0);
            }
        }

        Task.Run(() =>
        {
            var buildOutcome = SourceBuilder.Build(
                info.ArchivePath,
                info.SingleRootDir,
                folderName,
                targetPath,
                commands,
                chunk =>
                {
                    chunkQueue.Enqueue(chunk);
                    GtkHelpers.RunOnMainThread(() =>
                    {
                        if (!_closed)
                        {
                            DrainChunks();
                        }
                    });
                },
                cts.Token);

            InstallResult? installRes = null;
            Exception? installErr = null;

            if (buildOutcome.Succeeded && buildOutcome.InstallSourceDir is { } srcToInstall)
            {
                chunkQueue.Enqueue($"\n==> Installing into {targetPath}...\n");
                GtkHelpers.RunOnMainThread(() =>
                {
                    if (!_closed)
                    {
                        DrainChunks();
                    }
                });
                try
                {
                    installRes = installer.InstallBuiltDirectory(info, folderName, srcToInstall);
                    SourceBuilder.CleanupWorkspace(buildOutcome.WorkspaceDir);
                }
                catch (Exception ex)
                {
                    installErr = ex;
                    chunkQueue.Enqueue($"\n==> Installation error: {ex.Message}\n");
                }
            }

            GtkHelpers.RunOnMainThread(() =>
            {
                if (_closed)
                {
                    cts.Cancel();
                    return;
                }

                DrainChunks();
                _currentInstallBusy = false;
                _buildCts = null;
                progressPage.SetCanPop(true);
                spinner.SetSpinning(false);
                spinner.SetVisible(false);

                if (installRes is not null)
                {
                    RefreshAll();
                    var completePage = Adw.StatusPage.New();
                    pageToolbar.SetContent(completePage);
                    ShowInstallCompletePage(completePage, installRes);
                    OpenPostInstallDialog(installRes.AppRecord, isUpdate: installRes.Overwritten);
                }
                else
                {
                    if (!string.IsNullOrEmpty(buildOutcome.WorkspaceDir))
                    {
                        _pendingBuildWorkspace = buildOutcome.WorkspaceDir;
                    }

                    warnIcon.SetVisible(true);
                    cancelBtn.SetVisible(false);

                    if (buildOutcome.Cancelled)
                    {
                        statusTitle.SetText(T("Build Cancelled"));
                        statusSubtitle.SetText(T("The source build was cancelled before completion."));
                    }
                    else if (installErr is not null)
                    {
                        var wasAuthCancel = installErr is PrivilegedError { Cancelled: true };
                        statusTitle.SetText(wasAuthCancel ? T("Installation Cancelled") : T("Installation Failed"));
                        statusSubtitle.SetText(string.IsNullOrEmpty(installErr.Message) ? T("Installation failed.") : installErr.Message);
                    }
                    else
                    {
                        statusTitle.SetText(T("Build Failed"));
                        statusSubtitle.SetText(T("Build exited with status %{code}.", ("code", buildOutcome.ExitStatus)));
                        hintsBox.SetVisible(true);
                        if (buildOutcome.Hints.Count > 0)
                        {
                            hintsDetailLbl.SetText(string.Join('\n', buildOutcome.Hints.Select(h => $"• {h}")));
                            hintsDetailLbl.SetVisible(true);
                        }
                    }

                    var retryBtn = Gtk.Button.NewWithLabel(T("Retry Build"));
                    retryBtn.SetName("build-retry-button");
                    retryBtn.AddCssClass("pill");
                    retryBtn.OnClicked += (_, _) => StartSourceBuild(info, folderName, commands, replacePage: true);
                    actionsBox.Append(retryBtn);

                    var cleanupBtn = Gtk.Button.NewWithLabel(T("Clean Up"));
                    cleanupBtn.SetName("build-cleanup-button");
                    cleanupBtn.AddCssClass("pill");
                    cleanupBtn.OnClicked += (_, _) =>
                    {
                        SourceBuilder.CleanupWorkspace(_pendingBuildWorkspace);
                        _pendingBuildWorkspace = null;
                        _installNav.Pop();
                        ShowToast(T("Temporary build files cleaned up."));
                    };
                    actionsBox.Append(cleanupBtn);

                    var keepSrc = buildOutcome.InstallSourceDir ?? buildOutcome.SrcDir;
                    if (!string.IsNullOrEmpty(keepSrc) && Directory.Exists(keepSrc))
                    {
                        var rootDisplay = installer.OptRoot.Length <= 16 ? installer.OptRoot : "/" + Path.GetFileName(installer.OptRoot);
                        var keepBtn = Gtk.Button.NewWithLabel(T("Keep in %{root}", ("root", rootDisplay)));
                        keepBtn.SetName("build-keep-in-opt-button");
                        keepBtn.AddCssClass("suggested-action");
                        keepBtn.AddCssClass("pill");
                        keepBtn.SetTooltipText(T("Copy the unpacked source directory into %{path} so you can fix and finish building manually.", ("path", targetPath)));
                        keepBtn.OnClicked += (_, _) =>
                        {
                            keepBtn.SetSensitive(false);
                            cleanupBtn.SetSensitive(false);
                            retryBtn.SetSensitive(false);
                            var wsToClean = _pendingBuildWorkspace;
                            InstallResult? keptRes = null;

                            RunPrivilegedBackground(
                                T("Could not copy build directory."),
                                () => keptRes = installer.InstallBuiltDirectory(info, folderName, keepSrc),
                                onSuccess: () =>
                                {
                                    SourceBuilder.CleanupWorkspace(wsToClean);
                                    _pendingBuildWorkspace = null;
                                    RefreshAll();
                                    if (keptRes is not null)
                                    {
                                        ShowKeptSourcePage(pageToolbar, keptRes);
                                    }

                                    ShowToast(T("Saved source folder to %{path}.", ("path", targetPath)));
                                },
                                onFailure: () =>
                                {
                                    keepBtn.SetSensitive(true);
                                    cleanupBtn.SetSensitive(true);
                                    retryBtn.SetSensitive(true);
                                });
                        };
                        actionsBox.Append(keepBtn);
                    }
                }
            });
        });
    }

    private void ShowKeptSourcePage(Adw.ToolbarView pageToolbar, InstallResult res)
    {
        var keptPage = Adw.StatusPage.New();
        keptPage.SetIconName("archive-installer-folder-symbolic");
        keptPage.SetTitle(T("Kept in %{path}", ("path", res.TargetPath)));
        keptPage.SetDescription(T("The source files were placed in %{path} so you can inspect dependencies and finish building manually.", ("path", res.TargetPath)));

        var keptBtns = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        keptBtns.SetHalign(Gtk.Align.Center);

        var openBtn = Gtk.Button.NewWithLabel(T("Open Folder"));
        openBtn.AddCssClass("suggested-action");
        openBtn.AddCssClass("pill");
        openBtn.OnClicked += (_, _) => _folderOpener(res.TargetPath);
        keptBtns.Append(openBtn);

        var doneBtn = Gtk.Button.NewWithLabel(T("Done"));
        doneBtn.AddCssClass("pill");
        doneBtn.OnClicked += (_, _) => _installNav.PopToTag("drop");
        keptBtns.Append(doneBtn);

        keptPage.SetChild(keptBtns);
        pageToolbar.SetContent(keptPage);
    }

    private void StartInstallation(ArchiveInfo info, string folderName, bool skipAppArmorProfile)
    {
        if (_currentInstallBusy)
        {
            return;
        }

        _currentInstallBusy = true;

        var statusPage = Adw.StatusPage.New();
        statusPage.SetTitle(T("Installing %{name}…", ("name", folderName)));
        statusPage.SetDescription(T("Extracting archive safely and preparing target directory."));
        var spinner = Gtk.Spinner.New();
        spinner.SetSpinning(true);
        spinner.SetSizeRequest(36, 36);
        spinner.SetHalign(Gtk.Align.Center);
        statusPage.SetChild(spinner);

        var pageToolbar = Adw.ToolbarView.New();
        var pageHeader = Adw.HeaderBar.New();
        pageHeader.SetShowEndTitleButtons(false);
        pageHeader.SetShowStartTitleButtons(false);
        pageToolbar.AddTopBar(pageHeader);
        pageToolbar.SetContent(statusPage);

        var progressPage = Adw.NavigationPage.NewWithTag(pageToolbar, T("Installing"), "progress");
        progressPage.SetCanPop(false);
        _installNav.Push(progressPage);

        var installer = _installer;
        Task.Run(() =>
        {
            InstallResult? res = null;
            Exception? err = null;
            try
            {
                res = installer.Install(info, folderName, skipAppArmorProfile: skipAppArmorProfile);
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

                _currentInstallBusy = false;
                progressPage.SetCanPop(true);

                if (res is not null)
                {
                    RefreshInstalledView();
                    RefreshLogView();
                    ScheduleStorageScan();
                    ShowInstallCompletePage(statusPage, res);
                    OpenPostInstallDialog(res.AppRecord, isUpdate: res.Overwritten);
                }
                else
                {
                    var wasCancelled = err is PrivilegedError { Cancelled: true };
                    var errorMsg = string.IsNullOrEmpty(err?.Message) ? T("Installation failed.") : err.Message;
                    statusPage.SetIconName("archive-installer-warning-symbolic");
                    statusPage.SetTitle(wasCancelled ? T("Installation Cancelled") : T("Installation Failed"));
                    statusPage.SetDescription(errorMsg);
                    var backBtn = Gtk.Button.NewWithLabel(T("Back to Archive Details"));
                    backBtn.AddCssClass("pill");
                    backBtn.SetHalign(Gtk.Align.Center);
                    backBtn.OnClicked += (_, _) => _installNav.Pop();
                    statusPage.SetChild(backBtn);
                }
            });
        });
    }

    private void ShowInstallCompletePage(Adw.StatusPage statusPage, InstallResult res)
    {
        statusPage.SetIconName("archive-installer-installed-symbolic");
        statusPage.SetTitle(res.Overwritten
            ? T("Updated %{name}", ("name", res.AppRecord.DisplayName))
            : T("Installed %{name}", ("name", res.AppRecord.DisplayName)));

        var details = new List<string> { T("Installed to %{path}", ("path", res.TargetPath)) };
        if (res.BackupPath is not null)
        {
            details.Add(T("Previous version backed up to %{bak}", ("bak", res.BackupPath)));
        }

        if (res.CleanedBackups.Count > 0)
        {
            details.Add(T("Cleaned up %{count} expired backup(s) older than 7 days.", ("count", res.CleanedBackups.Count)));
        }

        statusPage.SetDescription(string.Join('\n', details));

        var btnBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        btnBox.SetHalign(Gtk.Align.Center);

        var openBtn = Gtk.Button.NewWithLabel(T("Open Folder"));
        openBtn.AddCssClass("pill");
        openBtn.OnClicked += (_, _) => _folderOpener(res.TargetPath);
        btnBox.Append(openBtn);

        var integrateBtn = Gtk.Button.NewWithLabel(T("Launcher & Symlinks"));
        integrateBtn.SetName("reopen-integration-button");
        integrateBtn.AddCssClass("pill");
        integrateBtn.OnClicked += (_, _) =>
        {
            var latest = _store.App(res.FolderName) ?? res.AppRecord;
            OpenPostInstallDialog(latest, isUpdate: res.Overwritten);
        };
        btnBox.Append(integrateBtn);

        var anotherBtn = Gtk.Button.NewWithLabel(T("Install Another"));
        anotherBtn.SetName("install-another-button");
        anotherBtn.AddCssClass("suggested-action");
        anotherBtn.AddCssClass("pill");
        anotherBtn.OnClicked += (_, _) => _installNav.PopToTag("drop");
        btnBox.Append(anotherBtn);

        statusPage.SetChild(btnBox);
    }

    private void OpenPostInstallDialog(InstalledAppRecord record, bool isUpdate, PostInstallScanData? preloaded = null)
    {
        if (preloaded is not null)
        {
            PresentPostInstallDialog(record, isUpdate, preloaded);
            return;
        }

        if (_openingIntegrationDialog)
        {
            return;
        }

        _openingIntegrationDialog = true;
        var desktopMgr = _desktopManager;
        var symlinkMgr = _symlinkManager;

        Task.Run(() =>
        {
            PostInstallScanData? data = null;
            try
            {
                data = PostInstallScanData.Scan(record, desktopMgr, symlinkMgr);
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

                _openingIntegrationDialog = false;
                if (data is not null)
                {
                    PresentPostInstallDialog(record, isUpdate, data);
                }
                else
                {
                    ShowToast(T("Could not apply integration settings."));
                }
            });
        });
    }

    private void PresentPostInstallDialog(InstalledAppRecord record, bool isUpdate, PostInstallScanData scanData)
    {
        var dialog = new PostInstallDialog(
            record,
            _desktopManager,
            _symlinkManager,
            _store,
            isUpdate,
            onSaved: msg =>
            {
                RefreshAll();
                ShowToast(msg);
            },
            onError: ShowToast,
            preloaded: scanData);
        dialog.Present(Window);
    }
}
