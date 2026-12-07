using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using static ArchiveInstaller.Core.I18n.I18n;

namespace ArchiveInstaller;

public sealed record PostInstallScanData(
    string? ExistingDesktop,
    IReadOnlyList<ParsedDesktopFile> IncludedDesktops,
    IReadOnlyList<string> DiscoveredIcons,
    IReadOnlyList<ExecutableCandidate> Executables)
{
    public static PostInstallScanData Scan(
        InstalledAppRecord record,
        DesktopEntryManager desktopManager,
        SymlinkManager symlinkManager)
    {
        return new PostInstallScanData(
            ExistingDesktop: desktopManager.ExistingDesktopFile(record.FolderName, record.DesktopFilePath),
            IncludedDesktops: desktopManager.FindIncludedDesktopFiles(record.TargetPath),
            DiscoveredIcons: desktopManager.FindIcons(record.TargetPath, record.FolderName),
            Executables: symlinkManager.DiscoverExecutables(record.TargetPath));
    }
}

public sealed class PostInstallDialog
{
    public Adw.Dialog Dialog { get; }

    private readonly DesktopEntryManager _desktopManager;
    private readonly SymlinkManager _symlinkManager;
    private readonly StateStore _store;
    private readonly InstalledAppRecord _record;
    private readonly bool _isUpdate;
    private readonly Action<string> _onSaved;
    private readonly Action<string> _onError;

    private readonly string? _existingDesktop;
    private readonly IReadOnlyList<ParsedDesktopFile> _includedDesktops;
    private readonly IReadOnlyList<string> _discoveredIcons;
    private readonly IReadOnlyList<ExecutableCandidate> _executables;

    private Gtk.Button? _skipBtn;
    private Gtk.Button? _applyBtn;
    private bool _applying;
    private bool _dialogClosed;

    private Adw.SwitchRow? _desktopEnabledSwitch;
    private Gtk.CheckButton? _modeIncludedCheck;
    private Gtk.CheckButton? _modeCustomCheck;
    private Adw.ComboRow? _includedCombo;
    private Adw.EntryRow? _nameEntry;
    private Adw.ComboRow? _execCombo;
    private Adw.EntryRow? _execManualEntry;
    private Adw.EntryRow? _commentEntry;
    private Adw.EntryRow? _wmClassEntry;
    private bool _wmClassEdited;
    private Adw.SwitchRow? _terminalSwitch;
    private readonly Dictionary<string, Gtk.ToggleButton> _categoryButtons = new(StringComparer.Ordinal);
    private string? _selectedIconPath;
    private Gtk.Image? _iconPreviewImage;
    private Gtk.Label? _iconPathLabel;
    private readonly Dictionary<string, Gtk.ToggleButton> _iconTiles = new(StringComparer.Ordinal);

    private Gtk.CheckButton? _selectAllCheck;
    private readonly List<(ExecutableCandidate Candidate, Gtk.CheckButton Check)> _symlinkChecks = [];
    private bool _syncingChecks;

    public PostInstallDialog(
        InstalledAppRecord record,
        DesktopEntryManager desktopManager,
        SymlinkManager symlinkManager,
        StateStore store,
        bool isUpdate,
        Action<string> onSaved,
        Action<string> onError,
        PostInstallScanData? preloaded = null)
    {
        _record = record;
        _desktopManager = desktopManager;
        _symlinkManager = symlinkManager;
        _store = store;
        _isUpdate = isUpdate;
        _onSaved = onSaved;
        _onError = onError;

        Dialog = Adw.Dialog.New();
        Dialog.SetTitle(T("Desktop & CLI Integration"));
        Dialog.SetContentWidth(620);
        Dialog.SetContentHeight(680);

        var scan = preloaded ?? PostInstallScanData.Scan(_record, _desktopManager, _symlinkManager);
        _existingDesktop = scan.ExistingDesktop;
        _includedDesktops = scan.IncludedDesktops;
        _discoveredIcons = scan.DiscoveredIcons;
        _executables = scan.Executables;

        if (!string.IsNullOrEmpty(_record.IconPath))
        {
            _selectedIconPath = _record.IconPath;
        }
        else if (_existingDesktop is not null &&
                 _desktopManager.ParseDesktopFile(_existingDesktop) is { } parsed &&
                 !string.IsNullOrEmpty(parsed.Icon))
        {
            _selectedIconPath = _desktopManager.ResolveDesktopIcon(parsed.Icon, _record.TargetPath)
                ?? _discoveredIcons.FirstOrDefault();
        }
        else
        {
            _selectedIconPath = _discoveredIcons.FirstOrDefault();
        }

        Dialog.OnClosed += (_, _) => _dialogClosed = true;
        BuildUi();
    }

    public void Present(Gtk.Widget parent) => Dialog.Present(parent);

    private void BuildUi()
    {
        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        header.SetShowStartTitleButtons(false);
        header.SetShowEndTitleButtons(false);

        var skipBtn = Gtk.Button.NewWithLabel(T("Skip"));
        skipBtn.SetName("post-install-skip");
        skipBtn.OnClicked += (_, _) => Dialog.Close();
        _skipBtn = skipBtn;
        header.PackStart(skipBtn);

        var applyBtn = Gtk.Button.NewWithLabel(T("Apply"));
        applyBtn.SetName("post-install-apply");
        applyBtn.AddCssClass("suggested-action");
        applyBtn.OnClicked += (_, _) => ApplyChanges();
        _applyBtn = applyBtn;
        header.PackEnd(applyBtn);

        toolbar.AddTopBar(header);

        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetVexpand(true);

        var clamp = Adw.Clamp.New();
        clamp.SetMaximumSize(640);
        clamp.SetMarginTop(18);
        clamp.SetMarginBottom(24);
        clamp.SetMarginStart(16);
        clamp.SetMarginEnd(16);

        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 20);
        body.Append(BuildDesktopSection());
        body.Append(BuildSymlinkSection());

        clamp.SetChild(body);
        scroll.SetChild(clamp);
        toolbar.SetContent(scroll);
        Dialog.SetChild(toolbar);
    }

    private Gtk.Box BuildDesktopSection()
    {
        var container = Gtk.Box.New(Gtk.Orientation.Vertical, 12);

        var group = Adw.PreferencesGroup.New();
        group.SetTitle(T("Application Launcher"));
        group.SetDescription(T("Make %{name} available in your application menu.", ("name", _record.DisplayName)));

        var desktopSwitch = Adw.SwitchRow.New();
        desktopSwitch.SetUseMarkup(false);
        desktopSwitch.SetName("desktop-enable-switch");
        if (_isUpdate && _existingDesktop is not null)
        {
            desktopSwitch.SetTitle(T("Replace existing application launcher"));
            desktopSwitch.SetSubtitle(T("An existing launcher was found and will be kept unchanged unless enabled."));
            desktopSwitch.SetActive(false);
        }
        else if (_includedDesktops.Count > 0)
        {
            desktopSwitch.SetTitle(T("Install application launcher"));
            desktopSwitch.SetSubtitle(T("This archive includes a .desktop launcher file."));
            desktopSwitch.SetActive(true);
        }
        else
        {
            desktopSwitch.SetTitle(T("Create application launcher"));
            desktopSwitch.SetSubtitle(T("Generate a .desktop entry in your user applications folder."));
            desktopSwitch.SetActive(_executables.Count > 0);
        }

        _desktopEnabledSwitch = desktopSwitch;
        group.Add(desktopSwitch);

        var modeBox = Gtk.Box.New(Gtk.Orientation.Vertical, 12);
        if (_includedDesktops.Count > 0)
        {
            var includedCheck = Gtk.CheckButton.New();
            includedCheck.SetActive(true);
            var customCheck = Gtk.CheckButton.New();
            customCheck.SetGroup(includedCheck);
            _modeIncludedCheck = includedCheck;
            _modeCustomCheck = customCheck;

            var includedRow = Adw.ActionRow.New();
            includedRow.SetUseMarkup(false);
            includedRow.SetTitle(T("Use included .desktop file"));
            includedRow.SetSubtitle(Path.GetFileName(_includedDesktops[0].SourcePath));
            includedRow.AddPrefix(includedCheck);
            includedRow.SetActivatableWidget(includedCheck);
            group.Add(includedRow);

            if (_includedDesktops.Count > 1)
            {
                var incCombo = Adw.ComboRow.New();
                incCombo.SetUseMarkup(false);
                incCombo.SetTitle(T("Included launcher file"));
                incCombo.SetModel(Gtk.StringList.New(_includedDesktops.Select(d => Path.GetFileName(d.SourcePath)).ToArray()));
                _includedCombo = incCombo;
                group.Add(incCombo);
            }

            var customRow = Adw.ActionRow.New();
            customRow.SetUseMarkup(false);
            customRow.SetTitle(T("Create custom launcher instead"));
            customRow.SetSubtitle(T("Customize display name, executable, categories, and icon."));
            customRow.AddPrefix(customCheck);
            customRow.SetActivatableWidget(customCheck);
            group.Add(customRow);
        }

        container.Append(group);

        var customGroup = BuildCustomDesktopForm();
        modeBox.Append(customGroup);
        container.Append(modeBox);

        void UpdateVisibility()
        {
            var enabled = desktopSwitch.GetActive();
            var useCustom = _modeCustomCheck is null || _modeCustomCheck.GetActive();
            _includedCombo?.SetVisible(enabled && !useCustom);
            _modeIncludedCheck?.SetSensitive(enabled);
            _modeCustomCheck?.SetSensitive(enabled);
            customGroup.SetVisible(enabled && useCustom);
        }

        desktopSwitch.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "active")
            {
                UpdateVisibility();
            }
        };
        if (_modeIncludedCheck is not null)
        {
            _modeIncludedCheck.OnToggled += (_, _) => UpdateVisibility();
        }

        if (_modeCustomCheck is not null)
        {
            _modeCustomCheck.OnToggled += (_, _) => UpdateVisibility();
        }

        UpdateVisibility();
        return container;
    }

    private Adw.PreferencesGroup BuildCustomDesktopForm()
    {
        var form = Adw.PreferencesGroup.New();
        form.SetTitle(T("Launcher Details"));

        var existingParsed = (_existingDesktop is not null ? _desktopManager.ParseDesktopFile(_existingDesktop) : null)
            ?? _includedDesktops.FirstOrDefault();

        var nameEntry = Adw.EntryRow.New();
        nameEntry.SetUseMarkup(false);
        nameEntry.SetName("desktop-name-entry");
        nameEntry.SetTitle(T("Display Name"));
        nameEntry.SetText(existingParsed is not null && !string.IsNullOrEmpty(existingParsed.Name)
            ? existingParsed.Name
            : _record.DisplayName);
        _nameEntry = nameEntry;
        form.Add(nameEntry);

        var detectedWm = _desktopManager.DetectStartupWmClass(
            _record.TargetPath,
            null,
            _record.FolderName,
            existingParsed,
            _includedDesktops);

        if (_executables.Count > 0)
        {
            var execCombo = Adw.ComboRow.New();
            execCombo.SetUseMarkup(false);
            execCombo.SetTitle(T("Executable"));
            execCombo.SetModel(Gtk.StringList.New(_executables.Select(e => e.RelativePath).ToArray()));

            string? existingExecBase = null;
            if (existingParsed is not null && !string.IsNullOrWhiteSpace(existingParsed.ExecLine))
            {
                var first = existingParsed.ExecLine.Trim().Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries)[0].Trim('"', '\'');
                if (!string.IsNullOrEmpty(first))
                {
                    existingExecBase = Path.GetFileName(first).ToLowerInvariant();
                }
            }

            var folderLc = _record.FolderName.ToLowerInvariant();
            var wmLc = detectedWm?.ToLowerInvariant();

            var preferredIdx = FindExecIndex(e => existingExecBase is not null && e.Name.ToLowerInvariant() == existingExecBase)
                ?? FindExecIndex(e => e.Name.ToLowerInvariant() == folderLc)
                ?? FindExecIndex(e => wmLc is not null && e.Name.ToLowerInvariant() == wmLc)
                ?? FindExecIndex(e => e.Name.ToLowerInvariant().StartsWith(folderLc, StringComparison.Ordinal) ||
                                      folderLc.StartsWith(e.Name.ToLowerInvariant(), StringComparison.Ordinal))
                ?? FindExecIndex(e => e.Name.ToLowerInvariant().Contains(folderLc, StringComparison.Ordinal))
                ?? 0;

            execCombo.SetSelected((uint)preferredIdx);
            _execCombo = execCombo;
            form.Add(execCombo);
        }
        else
        {
            var manual = Adw.EntryRow.New();
            manual.SetUseMarkup(false);
            manual.SetTitle(T("Executable Path"));
            manual.SetText(Path.Combine(_record.TargetPath, _record.FolderName));
            _execManualEntry = manual;
            form.Add(manual);
        }

        var initialExec = _execCombo is not null
            ? GetSelectedExecutable(_execCombo).FullPath
            : _execManualEntry?.GetText();
        var initialWm = _desktopManager.DetectStartupWmClass(
            _record.TargetPath,
            initialExec,
            _record.FolderName,
            existingParsed,
            _includedDesktops) ?? string.Empty;

        var wmClassEntry = Adw.EntryRow.New();
        wmClassEntry.SetUseMarkup(false);
        wmClassEntry.SetName("desktop-wm-class-entry");
        wmClassEntry.SetTitle(T("Window Class (StartupWMClass)"));
        wmClassEntry.SetTooltipText(T("Matches running windows to this launcher icon in the taskbar and dock."));
        wmClassEntry.SetText(initialWm);
        _wmClassEntry = wmClassEntry;
        wmClassEntry.OnChanged += (_, _) => _wmClassEdited = true;

        if (_execCombo is not null)
        {
            _execCombo.OnNotify += (_, args) =>
            {
                if (args.Pspec.GetName() != "selected" || _wmClassEdited)
                {
                    return;
                }

                var selectedExec = GetSelectedExecutable(_execCombo).FullPath;
                var updatedWm = _desktopManager.DetectStartupWmClass(
                    _record.TargetPath,
                    selectedExec,
                    _record.FolderName,
                    existingParsed,
                    _includedDesktops) ?? string.Empty;
                wmClassEntry.SetText(updatedWm);
                _wmClassEdited = false;
            };
        }

        form.Add(wmClassEntry);

        var commentEntry = Adw.EntryRow.New();
        commentEntry.SetUseMarkup(false);
        commentEntry.SetTitle(T("Description (optional)"));
        commentEntry.SetText(existingParsed?.Comment ?? string.Empty);
        _commentEntry = commentEntry;
        form.Add(commentEntry);

        var terminalSwitch = Adw.SwitchRow.New();
        terminalSwitch.SetUseMarkup(false);
        terminalSwitch.SetTitle(T("Run in Terminal"));
        terminalSwitch.SetActive(existingParsed?.Terminal == true);
        _terminalSwitch = terminalSwitch;
        form.Add(terminalSwitch);

        // Categories selector row
        var catBox = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        catBox.SetMarginTop(10);
        catBox.SetMarginBottom(10);
        catBox.SetMarginStart(12);
        catBox.SetMarginEnd(12);

        var catLabel = Gtk.Label.New(T("Categories"));
        catLabel.SetHalign(Gtk.Align.Start);
        catLabel.AddCssClass("heading");
        catBox.Append(catLabel);

        var catFlow = Gtk.FlowBox.New();
        catFlow.SetSelectionMode(Gtk.SelectionMode.None);
        catFlow.SetRowSpacing(6);
        catFlow.SetColumnSpacing(6);
        catFlow.SetHomogeneous(false);

        var initialCats = existingParsed is not null && existingParsed.Categories.Count > 0
            ? existingParsed.Categories.ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal) { "Utility" };

        foreach (var cat in DesktopEntryManager.StandardCategories)
        {
            var btn = Gtk.ToggleButton.NewWithLabel(LocalizedCategory(cat));
            btn.AddCssClass("pill");
            btn.SetActive(initialCats.Contains(cat));
            _categoryButtons[cat] = btn;
            catFlow.Insert(btn, -1);
        }

        catBox.Append(catFlow);
        var catRow = Adw.PreferencesRow.New();
        catRow.SetActivatable(false);
        catRow.SetChild(catBox);
        form.Add(catRow);

        form.Add(BuildIconPickerRow());
        return form;
    }

    private int? FindExecIndex(Func<ExecutableCandidate, bool> predicate)
    {
        for (var i = 0; i < _executables.Count; i++)
        {
            if (predicate(_executables[i]))
            {
                return i;
            }
        }

        return null;
    }

    private ExecutableCandidate GetSelectedExecutable(Adw.ComboRow combo)
    {
        var idx = (int)combo.GetSelected();
        return idx >= 0 && idx < _executables.Count ? _executables[idx] : _executables[0];
    }

    private Adw.PreferencesRow BuildIconPickerRow()
    {
        var iconContainer = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        iconContainer.SetMarginTop(12);
        iconContainer.SetMarginBottom(12);
        iconContainer.SetMarginStart(12);
        iconContainer.SetMarginEnd(12);

        var headerBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        var previewFrame = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        previewFrame.AddCssClass("icon-drop-zone");
        previewFrame.SetMarginEnd(4);

        var previewImg = Gtk.Image.New();
        previewImg.SetPixelSize(48);
        _iconPreviewImage = previewImg;
        previewFrame.Append(previewImg);

        previewFrame.AddController(GtkHelpers.CreateFileDropTarget(previewFrame, SelectIcon));

        var infoBox = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        infoBox.SetHexpand(true);
        infoBox.SetValign(Gtk.Align.Center);

        var titleLbl = Gtk.Label.New(T("Icon"));
        titleLbl.SetHalign(Gtk.Align.Start);
        titleLbl.AddCssClass("heading");
        infoBox.Append(titleLbl);

        var pathLbl = Gtk.Label.New(string.Empty);
        pathLbl.SetHalign(Gtk.Align.Start);
        pathLbl.SetEllipsize(Pango.EllipsizeMode.Start);
        pathLbl.AddCssClass("dim-label");
        pathLbl.AddCssClass("caption");
        _iconPathLabel = pathLbl;
        infoBox.Append(pathLbl);

        var dropHint = Gtk.Label.New(T("Choose a detected icon below, browse, or drag & drop an image onto the preview."));
        dropHint.SetHalign(Gtk.Align.Start);
        dropHint.SetWrap(true);
        dropHint.AddCssClass("dim-label");
        dropHint.AddCssClass("caption");
        infoBox.Append(dropHint);

        var btnBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        btnBox.SetValign(Gtk.Align.Center);

        var browseBtn = Gtk.Button.NewWithLabel(T("Browse…"));
        browseBtn.OnClicked += (_, _) => _ = OpenIconFileDialogAsync();
        btnBox.Append(browseBtn);

        var clearBtn = Gtk.Button.NewFromIconName("archive-installer-delete-symbolic");
        clearBtn.SetTooltipText(T("Clear icon"));
        clearBtn.AddCssClass("flat");
        clearBtn.OnClicked += (_, _) => SelectIcon(null);
        btnBox.Append(clearBtn);

        headerBox.Append(previewFrame);
        headerBox.Append(infoBox);
        headerBox.Append(btnBox);
        iconContainer.Append(headerBox);

        if (_discoveredIcons.Count > 0)
        {
            var flow = Gtk.FlowBox.New();
            flow.SetSelectionMode(Gtk.SelectionMode.None);
            flow.SetRowSpacing(6);
            flow.SetColumnSpacing(6);
            flow.SetMaxChildrenPerLine(6);

            var targetPrefix = _record.TargetPath.TrimEnd('/') + "/";
            foreach (var iconFile in _discoveredIcons)
            {
                var tile = Gtk.ToggleButton.New();
                tile.AddCssClass("flat");
                tile.AddCssClass("icon-tile");
                tile.SetTooltipText(iconFile.StartsWith(targetPrefix, StringComparison.Ordinal)
                    ? iconFile[targetPrefix.Length..]
                    : iconFile);
                var img = Gtk.Image.NewFromFile(iconFile);
                img.SetPixelSize(36);
                tile.SetChild(img);
                _iconTiles[iconFile] = tile;

                var capturedIcon = iconFile;
                tile.OnToggled += (_, _) =>
                {
                    if (tile.GetActive() && _selectedIconPath != capturedIcon)
                    {
                        SelectIcon(capturedIcon);
                    }
                };
                flow.Insert(tile, -1);
            }

            iconContainer.Append(flow);
        }

        UpdateIconPreview();

        var row = Adw.PreferencesRow.New();
        row.SetActivatable(false);
        row.SetChild(iconContainer);
        return row;
    }

    private Adw.PreferencesGroup BuildSymlinkSection()
    {
        var group = Adw.PreferencesGroup.New();
        group.SetTitle(T("Command-Line Symlinks"));
        group.SetDescription(T("Create symlinks in %{dir} for executables in the main folder or bin/.", ("dir", _symlinkManager.BinDir)));

        if (_executables.Count == 0)
        {
            var emptyRow = Adw.ActionRow.New();
            emptyRow.SetUseMarkup(false);
            emptyRow.SetTitle(T("No executables detected"));
            emptyRow.SetSubtitle(T("No executable files were found directly in the install directory or bin/."));
            group.Add(emptyRow);
            return group;
        }

        var selectAll = Gtk.CheckButton.New();
        selectAll.SetName("symlink-select-all");
        _selectAllCheck = selectAll;

        var allRow = Adw.ActionRow.New();
        allRow.SetUseMarkup(false);
        allRow.SetTitle(T("Select all executables"));
        allRow.SetSubtitle(T("Toggle all available command-line binaries at once."));
        allRow.AddPrefix(selectAll);
        allRow.SetActivatableWidget(selectAll);
        group.Add(allRow);

        foreach (var candidate in _executables)
        {
            var check = Gtk.CheckButton.New();
            check.SetName($"symlink-check-{candidate.Name}");
            check.SetActive(candidate.AlreadyLinked || _record.Symlinks.Contains(candidate.SymlinkPath, StringComparer.Ordinal));
            check.SetSensitive(!candidate.BlockedByOther);

            var row = Adw.ActionRow.New();
            row.SetUseMarkup(false);
            row.SetTitle(candidate.Name);
            if (candidate.BlockedByOther)
            {
                row.SetSubtitle(T("%{rel} — blocked by an existing file at %{link}", ("rel", candidate.RelativePath), ("link", candidate.SymlinkPath)));
                row.SetSensitive(false);
            }
            else
            {
                row.SetSubtitle($"{candidate.RelativePath} → {candidate.SymlinkPath}");
                row.SetActivatableWidget(check);
            }

            row.AddPrefix(check);
            group.Add(row);

            _symlinkChecks.Add((candidate, check));
            check.OnToggled += (_, _) => RefreshSelectAllState();
        }

        selectAll.OnToggled += (_, _) =>
        {
            if (_syncingChecks)
            {
                return;
            }

            _syncingChecks = true;
            var targetState = selectAll.GetActive();
            selectAll.SetInconsistent(false);
            foreach (var (cand, check) in _symlinkChecks)
            {
                if (!cand.BlockedByOther)
                {
                    check.SetActive(targetState);
                }
            }

            _syncingChecks = false;
        };

        RefreshSelectAllState();
        return group;
    }

    private void RefreshSelectAllState()
    {
        if (_syncingChecks || _selectAllCheck is null)
        {
            return;
        }

        var selectable = _symlinkChecks.Where(x => !x.Candidate.BlockedByOther).ToList();
        if (selectable.Count == 0)
        {
            return;
        }

        var checkedCount = selectable.Count(x => x.Check.GetActive());
        _syncingChecks = true;
        if (checkedCount == 0)
        {
            _selectAllCheck.SetInconsistent(false);
            _selectAllCheck.SetActive(false);
        }
        else if (checkedCount == selectable.Count)
        {
            _selectAllCheck.SetInconsistent(false);
            _selectAllCheck.SetActive(true);
        }
        else
        {
            _selectAllCheck.SetInconsistent(true);
        }

        _syncingChecks = false;
    }

    private void SelectIcon(string? path)
    {
        _selectedIconPath = string.IsNullOrEmpty(path) ? path : PrivilegedRunner.ResolveReadableFilePath(path);
        UpdateIconPreview();
    }

    private void UpdateIconPreview()
    {
        if (_iconPreviewImage is not null)
        {
            if (!string.IsNullOrEmpty(_selectedIconPath))
            {
                if (UnixFs.SafeFileExists(_selectedIconPath))
                {
                    _iconPreviewImage.SetFromFile(_selectedIconPath);
                }
                else if (!_selectedIconPath.Contains('/'))
                {
                    _iconPreviewImage.SetFromIconName(_selectedIconPath);
                }
                else
                {
                    _iconPreviewImage.SetFromIconName("archive-installer-launcher-symbolic");
                }
            }
            else
            {
                _iconPreviewImage.SetFromIconName("archive-installer-launcher-symbolic");
            }
        }

        if (_iconPathLabel is not null)
        {
            _iconPathLabel.SetText(!string.IsNullOrEmpty(_selectedIconPath)
                ? _selectedIconPath
                : T("No icon selected"));
        }

        foreach (var (tilePath, tile) in _iconTiles)
        {
            var desired = tilePath == _selectedIconPath;
            if (tile.GetActive() != desired)
            {
                tile.SetActive(desired);
            }
        }
    }

    private async Task OpenIconFileDialogAsync()
    {
        try
        {
            var fileDialog = Gtk.FileDialog.New();
            fileDialog.SetTitle(T("Choose Icon Image"));
            var filter = Gtk.FileFilter.New();
            filter.SetName(T("Image files"));
            filter.AddSuffix("svg");
            filter.AddSuffix("png");
            filter.AddSuffix("ico");
            filter.AddSuffix("xpm");
            fileDialog.SetDefaultFilter(filter);

            var parentWin = Dialog.GetRoot() as Gtk.Window;
            var file = await fileDialog.OpenAsync(parentWin!);
            var path = file?.GetPath();
            if (!string.IsNullOrEmpty(path))
            {
                SelectIcon(path);
            }
        }
        catch
        {
            // User cancelled file dialog
        }
    }

    private void ApplyChanges()
    {
        if (_applying)
        {
            return;
        }

        _applying = true;
        _applyBtn?.SetSensitive(false);
        _skipBtn?.SetSensitive(false);
        Dialog.SetCanClose(false);

        var record = _record;
        var desktopMgr = _desktopManager;
        var symlinkMgr = _symlinkManager;
        var store = _store;

        var desktopEnabled = _desktopEnabledSwitch?.GetActive() == true;
        var useIncluded = _includedDesktops.Count > 0 && _modeIncludedCheck?.GetActive() == true;
        ParsedDesktopFile? chosenIncluded = null;
        if (useIncluded)
        {
            var idx = _includedCombo is not null ? (int)_includedCombo.GetSelected() : 0;
            chosenIncluded = idx >= 0 && idx < _includedDesktops.Count ? _includedDesktops[idx] : _includedDesktops[0];
        }

        var fallbackExec = _executables.FirstOrDefault()?.FullPath;
        var fallbackIcon = _discoveredIcons.FirstOrDefault();

        DesktopEntryConfig? customConfig = null;
        string? customDisplay = null;
        var selectedIconPath = _selectedIconPath;
        if (desktopEnabled && !useIncluded)
        {
            var display = (_nameEntry?.GetText() ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(display))
            {
                display = record.DisplayName;
            }

            var execPath = _execCombo is not null
                ? GetSelectedExecutable(_execCombo).FullPath
                : (_execManualEntry?.GetText().Trim() ?? Path.Combine(record.TargetPath, record.FolderName));
            var comment = (_commentEntry?.GetText() ?? string.Empty).Trim();
            var wmClass = (_wmClassEntry?.GetText() ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(wmClass))
            {
                wmClass = null;
            }

            var terminal = _terminalSwitch?.GetActive() == true;
            var cats = _categoryButtons.Where(kvp => kvp.Value.GetActive()).Select(kvp => kvp.Key).ToList();
            if (cats.Count == 0)
            {
                cats.Add("Utility");
            }

            customDisplay = display;
            customConfig = new DesktopEntryConfig(
                DisplayName: display,
                ExecPath: execPath,
                IconPath: selectedIconPath,
                Categories: cats,
                Comment: comment,
                Terminal: terminal,
                StartupWmClass: wmClass);
        }

        var selectedCandidates = _symlinkChecks
            .Where(x => !x.Candidate.BlockedByOther && x.Check.GetActive())
            .Select(x => x.Candidate)
            .ToList();
        var desiredPaths = selectedCandidates.Select(c => c.SymlinkPath).OrderBy(s => s, StringComparer.Ordinal).ToList();
        var existingSorted = record.Symlinks.OrderBy(s => s, StringComparer.Ordinal).ToList();
        var symlinksChanged = !desiredPaths.SequenceEqual(existingSorted, StringComparer.Ordinal);
        var needsSymlinkSync = symlinksChanged || selectedCandidates.Any(c => !c.AlreadyLinked);

        var cancelledMsg = T("Authorization was cancelled.");
        var fallbackErr = T("Could not apply integration settings.");

        Task.Run(() =>
        {
            string? savedName = null;
            string? errMsg = null;

            try
            {
                var desktopPath = record.DesktopFilePath;
                var desktopChanged = false;
                var finalIcon = record.IconPath;
                var iconChanged = false;
                string? finalDisplayName = null;

                if (desktopEnabled)
                {
                    if (chosenIncluded is not null)
                    {
                        desktopPath = desktopMgr.InstallIncludedDesktop(
                            record.FolderName,
                            record.TargetPath,
                            chosenIncluded.SourcePath,
                            fallbackExec,
                            fallbackIcon);
                        var parsedNew = desktopMgr.ParseDesktopFile(desktopPath);
                        if (parsedNew is not null)
                        {
                            if (!string.IsNullOrEmpty(parsedNew.Name))
                            {
                                finalDisplayName = parsedNew.Name;
                            }

                            if (!string.IsNullOrEmpty(parsedNew.Icon) &&
                                desktopMgr.ResolveDesktopIcon(parsedNew.Icon, record.TargetPath) is { } resolved)
                            {
                                finalIcon = resolved;
                                iconChanged = true;
                            }
                        }

                        desktopChanged = true;
                    }
                    else if (customConfig is not null)
                    {
                        desktopPath = desktopMgr.CreateDesktopEntry(record.FolderName, record.TargetPath, customConfig);
                        var parsedNew = desktopMgr.ParseDesktopFile(desktopPath);
                        if (parsedNew is not null && !string.IsNullOrEmpty(parsedNew.Icon))
                        {
                            if (desktopMgr.ResolveDesktopIcon(parsedNew.Icon, record.TargetPath) is { } resolved)
                            {
                                finalIcon = resolved;
                                iconChanged = true;
                            }
                        }
                        else if (selectedIconPath is null)
                        {
                            finalIcon = null;
                            iconChanged = true;
                        }

                        finalDisplayName = customDisplay;
                        desktopChanged = true;
                    }
                }

                List<string>? newSymlinks = null;
                if (needsSymlinkSync)
                {
                    newSymlinks = symlinkMgr.Sync(selectedCandidates, record.Symlinks);
                }

                if (desktopChanged || iconChanged || newSymlinks is not null)
                {
                    store.UpdateIntegration(
                        folderName: record.FolderName,
                        desktopFilePath: desktopPath,
                        updateDesktop: desktopChanged,
                        iconPath: finalIcon,
                        updateIcon: iconChanged,
                        displayName: finalDisplayName,
                        symlinks: newSymlinks);
                }

                savedName = finalDisplayName ?? record.DisplayName;
            }
            catch (PrivilegedError ex)
            {
                errMsg = ex.Cancelled ? cancelledMsg : (string.IsNullOrEmpty(ex.Message) ? fallbackErr : ex.Message);
            }
            catch (Exception ex)
            {
                errMsg = string.IsNullOrEmpty(ex.Message) ? fallbackErr : ex.Message;
            }

            GtkHelpers.RunOnMainThread(() =>
            {
                _applying = false;
                Dialog.SetCanClose(true);
                if (errMsg is not null)
                {
                    _applyBtn?.SetSensitive(true);
                    _skipBtn?.SetSensitive(true);
                    _onError(errMsg);
                }
                else
                {
                    if (!_dialogClosed)
                    {
                        Dialog.Close();
                    }

                    _onSaved(T("Integration settings applied for %{name}.", ("name", savedName ?? record.DisplayName)));
                }
            });
        });
    }

    private static string LocalizedCategory(string cat) => cat switch
    {
        "Utility" => T("Utility"),
        "Development" => T("Development"),
        "Graphics" => T("Graphics"),
        "Network" => T("Network"),
        "AudioVideo" => T("Audio & Video"),
        "Office" => T("Office"),
        "System" => T("System"),
        "Game" => T("Games"),
        "Education" => T("Education"),
        "Science" => T("Science"),
        _ => cat,
    };
}
