using System.Runtime.InteropServices;
using ArchiveInstaller.Core;
using ArchiveInstaller.Core.I18n;
using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;

namespace ArchiveInstaller.SmokeTests;

public static partial class Program
{
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_signal_emit_by_name", StringMarshalling = StringMarshalling.Utf8)]
    private static partial void EmitSignal(nint instance, string detailedSignal);

    private static void Click(Gtk.Button button) => EmitSignal(button.Handle.DangerousGetHandle(), "clicked");

    private static void ClickBanner(Adw.Banner banner) => EmitSignal(banner.Handle.DangerousGetHandle(), "button-clicked");

    private static List<Gtk.Widget> Descendants(Gtk.Widget widget)
    {
        var result = new List<Gtk.Widget> { widget };
        var child = widget.GetFirstChild();
        while (child is not null)
        {
            result.AddRange(Descendants(child));
            child = child.GetNextSibling();
        }

        return result;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }

        Console.WriteLine($"PASS: {message}");
    }

    private static void Screenshot(Gtk.Window window, string name)
    {
        var w = window.GetWidth();
        var h = window.GetHeight();
        if (w <= 0 || h <= 0)
        {
            return;
        }

        using var snapshot = Gtk.Snapshot.New();
        using var paintable = Gtk.WidgetPaintable.New(window);
        paintable.Snapshot(snapshot, w, h);
        var node = snapshot.ToNode();
        var renderer = window.GetRenderer();
        if (node is null || renderer is null)
        {
            return;
        }

        var texture = renderer.RenderTexture(node, null);
        Directory.CreateDirectory("build");
        Check(texture.SaveToPng(Path.Combine("build", $"{name}.png")), $"screenshot {name}");
    }

    private static string CreateSampleArchive(string archivePath, string version)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"archive-ui-src-{Guid.NewGuid():N}");
        var root = Path.Combine(tmp, $"sampleapp-{version}-linux-x86_64");
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        Directory.CreateDirectory(Path.Combine(root, "share", "icons"));

        var exe = Path.Combine(root, "bin", "sampleapp");
        File.WriteAllText(exe, $"#!/bin/sh\necho {version}\n");
        UnixFs.SetFileMode(exe, (UnixFileMode)0x1ED);

        var cli = Path.Combine(root, "sample-cli");
        File.WriteAllText(cli, $"#!/bin/sh\necho cli-{version}\n");
        UnixFs.SetFileMode(cli, (UnixFileMode)0x1ED);

        var icon = Path.Combine(root, "share", "icons", "sampleapp.svg");
        File.WriteAllText(icon, """<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"><rect width="64" height="64" rx="12" fill="#3584e4"/></svg>""");

        var tar = UnixFs.FindExecutable("tar") ?? "/usr/bin/tar";
        SubprocessOutput.Run([tar, "-czf", archivePath, "-C", tmp, "."]);
        UnixFs.DeleteRecursively(tmp);
        return archivePath;
    }

    public static int Main()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"archive-installer-ui-smoke-{Environment.ProcessId}-{Guid.NewGuid():N}");
        var optRoot = Path.Combine(tempRoot, "opt");
        var binDir = Path.Combine(tempRoot, "bin");
        var dataDir = Path.Combine(tempRoot, "data");
        var appsDir = Path.Combine(tempRoot, "applications");
        var iconsDir = Path.Combine(tempRoot, "icons");
        foreach (var d in new[] { optRoot, binDir, dataDir, appsDir, iconsDir })
        {
            Directory.CreateDirectory(d);
        }

        // Pre-create a manually installed unmanaged app in opt_root
        var manualDir = Path.Combine(optRoot, "manual-tool");
        Directory.CreateDirectory(Path.Combine(manualDir, "bin"));
        var manualExe = Path.Combine(manualDir, "bin", "manual-tool");
        File.WriteAllText(manualExe, "#!/bin/sh\necho manual\n");
        UnixFs.SetFileMode(manualExe, (UnixFileMode)0x1ED);
        File.WriteAllText(Path.Combine(manualDir, "manual-tool.svg"),
            """<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"><rect width="64" height="64" rx="12" fill="#2ec27e"/></svg>""");

        // Pre-create a vendor container (/opt/jetbrains/pycharm + non-app subdir)
        var vendorAppDir = Path.Combine(optRoot, "jetbrains", "pycharm");
        Directory.CreateDirectory(Path.Combine(vendorAppDir, "bin"));
        var pycharmExe = Path.Combine(vendorAppDir, "bin", "pycharm.sh");
        File.WriteAllText(pycharmExe, "#!/bin/sh\necho pycharm\n");
        UnixFs.SetFileMode(pycharmExe, (UnixFileMode)0x1ED);
        Directory.CreateDirectory(Path.Combine(optRoot, "jetbrains", "docs-only"));
        File.WriteAllText(Path.Combine(optRoot, "jetbrains", "docs-only", "readme.txt"), "docs\n");

        // Simulate root-restricted system dirs in /opt
        var restrictedParent = Path.Combine(optRoot, "containerd");
        var restrictedBin = Path.Combine(restrictedParent, "bin");
        var lockedTop = Path.Combine(optRoot, "locked-system-dir");
        Directory.CreateDirectory(restrictedBin);
        Directory.CreateDirectory(lockedTop);
        UnixFs.SetFileMode(restrictedBin, 0);
        UnixFs.SetFileMode(lockedTop, 0);

        var failed = false;
        try
        {
            var arcV1 = CreateSampleArchive(Path.Combine(tempRoot, "sampleapp-1.0.0-linux-x86_64.tar.gz"), "1.0.0");
            var arcV2 = CreateSampleArchive(Path.Combine(tempRoot, "sampleapp-2.0.0-linux-x86_64.tar.gz"), "2.0.0");

            // Create working source archive (Makefile + DESTDIR install) and failing source archive
            var srcOkStage = Path.Combine(tempRoot, "src_ok_stage", "srcdemo-1.0");
            Directory.CreateDirectory(Path.Combine(srcOkStage, "src"));
            File.WriteAllText(Path.Combine(srcOkStage, "src", "main.c"), "int main(void) { return 0; }\n");
            File.WriteAllText(Path.Combine(srcOkStage, "src", "util.c"), "void util(void) {}\n");
            File.WriteAllText(Path.Combine(srcOkStage, "src", "util.h"), "void util(void);\n");
            File.WriteAllText(Path.Combine(srcOkStage, "README.md"), "# Source Demo\nBuild with make && make install\n");
            File.WriteAllText(Path.Combine(srcOkStage, "Makefile"), string.Join('\n',
            [
                "PREFIX ?= /usr/local",
                "all:",
                "\t@echo 'Compiling srcdemo...'",
                "\tprintf '#!/bin/sh\\necho srcdemo\\n' > srcdemo",
                "\tchmod +x srcdemo",
                "install: all",
                "\tmkdir -p \"$(DESTDIR)$(PREFIX)/bin\"",
                "\tcp srcdemo \"$(DESTDIR)$(PREFIX)/bin/srcdemo\"",
                "\tchmod +x \"$(DESTDIR)$(PREFIX)/bin/srcdemo\"",
            ]) + "\n");
            var srcOkArc = Path.Combine(tempRoot, "srcdemo-1.0.tar.gz");
            SubprocessOutput.Run(["tar", "-czf", srcOkArc, "-C", Path.Combine(tempRoot, "src_ok_stage"), "srcdemo-1.0"]);

            var srcFailStage = Path.Combine(tempRoot, "src_fail_stage", "faildemo-1.0");
            Directory.CreateDirectory(Path.Combine(srcFailStage, "src"));
            File.WriteAllText(Path.Combine(srcFailStage, "src", "main.cpp"), "#include <SDL2/SDL.h>\n");
            File.WriteAllText(Path.Combine(srcFailStage, "src", "a.cpp"), "int a = 1;\n");
            File.WriteAllText(Path.Combine(srcFailStage, "src", "b.h"), "extern int a;\n");
            File.WriteAllText(Path.Combine(srcFailStage, "Makefile"),
                "all:\n\t@echo 'src/main.cpp:1:10: fatal error: SDL2/SDL.h: No such file or directory' >&2\n\t@exit 2\n");
            var srcFailArc = Path.Combine(tempRoot, "faildemo-1.0.tar.gz");
            SubprocessOutput.Run(["tar", "-czf", srcFailArc, "-C", Path.Combine(tempRoot, "src_fail_stage"), "faildemo-1.0"]);

            I18n.Setup();
            var openedFolders = new List<string>();
            var launchedApps = new List<string>();
            var relaunchedPaths = new List<string>();
            var simulateMissingTools = false;
            var fakeAppImagePath = Path.Combine(tempRoot, "Archive_Installer-0.5.0-x86_64.AppImage");
            File.WriteAllText(fakeAppImagePath, "old-appimage");
            UnixFs.SetFileMode(fakeAppImagePath, (UnixFileMode)0x1ED);

            var fakeUpdateRelease = new UpdateReleaseInfo(
                Version: "9.9.9",
                TagName: "9.9.9",
                ReleaseUrl: "https://github.com/magynhard/archive-installer/releases/tag/9.9.9",
                Notes: "- Added in-app AppImage updater\n- Improved build recipes",
                AssetName: "Archive_Installer-9.9.9-x86_64.AppImage",
                AssetUrl: "https://github.com/magynhard/archive-installer/releases/download/9.9.9/Archive_Installer-9.9.9-x86_64.AppImage",
                Sha256Url: "https://github.com/magynhard/archive-installer/releases/download/9.9.9/Archive_Installer-9.9.9-x86_64.AppImage.sha256",
                AssetSize: 36_000_000UL);

            var app = new ArchiveInstallerApp();
            app.WindowFactory = gtkApp =>
            {
                var store = new StateStore(dataDir, migrateLegacy: false);
                var installer = new Installer(store, optRoot, binDir);
                var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
                var symlinkMgr = new SymlinkManager(installer.Runner);
                var userBinDir = Path.Combine(tempRoot, "user-bin");
                var cliCmdMgr = new CliCommandManager(installer.Runner, userBinDir, RuntimeKind.AppImage, fakeAppImagePath, pathEnvOverride: userBinDir);

                var mainWin = new MainWindow(gtkApp, new MainWindowOptions
                {
                    Store = store,
                    Installer = installer,
                    DesktopManager = desktopMgr,
                    SymlinkManager = symlinkMgr,
                    CliCommandManager = cliCmdMgr,
                    FolderOpener = path => openedFolders.Add(path),
                    AppLauncher = rec => launchedApps.Add(rec.FolderName),
                    ToolChecker = cmd => !simulateMissingTools && SourceBuilder.IsToolAvailable(cmd),
                    UpdateRuntime = RuntimeKind.AppImage,
                    UpdateChecker = _ => new UpdateCheckResult(
                        Metadata.Version,
                        true,
                        fakeUpdateRelease,
                        RuntimeKind.AppImage,
                        fakeAppImagePath),
                    UpdateInstaller = (_, target, _, onProgress) =>
                    {
                        onProgress(new UpdateProgress("downloading", 0.5, "50%"));
                        onProgress(new UpdateProgress("verifying", 0.9, "Verifying"));
                        File.WriteAllText(target, "updated-appimage-9.9.9");
                        onProgress(new UpdateProgress("done", 1.0, "Done"));
                        return target;
                    },
                    AppRelauncher = path =>
                    {
                        relaunchedPaths.Add(path);
                        return true;
                    },
                });

                var win = mainWin.Window;
                var phase = 0;
                var ticks = 0;

                GLib.Functions.TimeoutAdd(GLib.Constants.PRIORITY_DEFAULT, 250, () =>
                {
                    try
                    {
                        ticks++;
                        if (ticks > 80)
                        {
                            throw new TimeoutException($"UI smoke test timed out at phase {phase}");
                        }

                        var widgets = Descendants(win);

                        switch (phase)
                        {
                            case 0:
                                {
                                    var iconTheme = Gtk.IconTheme.GetForDisplay(Gdk.Display.GetDefault()!);
                                    string[] iconNames = ["install", "installed", "log", "archive", "drop", "folder", "menu", "warning", "rollback", "delete", "launcher", "symlink", "unlink", "open", "refresh"];
                                    foreach (var name in iconNames)
                                    {
                                        var icon = iconTheme.LookupIcon($"archive-installer-{name}-symbolic", null, 16, 1, Gtk.TextDirection.None, Gtk.IconLookupFlags.None);
                                        var uri = icon.GetFile()?.GetUri() ?? string.Empty;
                                        Check(uri.Contains($"/icons/scalable/actions/archive-installer-{name}-symbolic.svg", StringComparison.Ordinal),
                                            $"{name} symbolic icon loaded from GResource");
                                    }

                                    Check(widgets.OfType<Gtk.Image>().Any(img => img.GetName() == "app-logo" && img.GetIconName() == Metadata.AppId),
                                        "app logo displayed on Install screen");
                                    var refreshBtn = widgets.OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "header-refresh-button");
                                    Check(refreshBtn is not null && refreshBtn.GetTooltipText() == "Refresh View",
                                        "header bar shows Refresh View icon button next to burger menu");
                                    Screenshot(win, "archive-installer-drop");
                                    GC.Collect();
                                    mainWin.OpenArchive(arcV1);
                                    phase = 1;
                                    break;
                                }

                            case 1:
                                {
                                    var entry = widgets.OfType<Adw.EntryRow>().FirstOrDefault(e => e.GetName() == "target-folder-entry");
                                    if (entry is not null)
                                    {
                                        Check(CliCommandManager.IsManagedWrapper(cliCmdMgr.UserCommandPath), "startup auto-installed archive-installer CLI command in user bin");
                                        Check(entry.GetText() == "sampleapp", "normalized folder name pre-filled");
                                        entry.SetText("sample-custom");
                                        Screenshot(win, "archive-installer-preview");
                                        var installBtn = widgets.OfType<Gtk.Button>().First(b => b.GetName() == "confirm-install-button");
                                        Check(installBtn.GetLabel() == "Install", "fresh install shows Install button");
                                        Click(installBtn);
                                        phase = 2;
                                    }

                                    break;
                                }

                            case 2:
                                {
                                    var applyBtn = widgets.OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "post-install-apply");
                                    if (applyBtn is not null)
                                    {
                                        var selectAll = widgets.OfType<Gtk.CheckButton>().First(c => c.GetName() == "symlink-select-all");
                                        selectAll.SetActive(true);
                                        Screenshot(win, "archive-installer-post-install");
                                        Click(applyBtn);
                                        phase = 3;
                                    }

                                    break;
                                }

                            case 3:
                                {
                                    if (widgets.OfType<Gtk.Button>().Any(b => b.GetName() == "post-install-apply"))
                                    {
                                        return true;
                                    }

                                    var desktopFile = Path.Combine(appsDir, "archive-installer-sample-custom.desktop");
                                    Check(File.Exists(desktopFile), "custom .desktop launcher created");
                                    Check(File.ReadAllText(desktopFile).Contains("StartupWMClass=", StringComparison.Ordinal), "custom .desktop launcher includes StartupWMClass");
                                    Check(UnixFs.IsSymlink(Path.Combine(binDir, "sampleapp")), "bin/sampleapp symlink created");
                                    Check(UnixFs.IsSymlink(Path.Combine(binDir, "sample-cli")), "sample-cli symlink created");

                                    mainWin.OpenArchive(arcV2);
                                    phase = 4;
                                    break;
                                }

                            case 4:
                                {
                                    var entry = widgets.OfType<Adw.EntryRow>().FirstOrDefault(e => e.GetName() == "target-folder-entry");
                                    var installBtn = widgets.OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "confirm-install-button");
                                    if (entry is not null && installBtn is not null && entry.GetText() == "sample-custom" && installBtn.GetLabel() == "Overwrite")
                                    {
                                        Check(true, "custom folder mapping restored and Overwrite mode detected");
                                        Screenshot(win, "archive-installer-overwrite-preview");
                                        Click(installBtn);
                                        phase = 5;
                                    }

                                    break;
                                }

                            case 5:
                                {
                                    var skipBtn = widgets.OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "post-install-skip");
                                    if (skipBtn is not null)
                                    {
                                        var desktopSw = widgets.OfType<Adw.SwitchRow>().First(s => s.GetName() == "desktop-enable-switch");
                                        Check(!desktopSw.GetActive(), "existing .desktop launcher preserved by default on update");
                                        Click(skipBtn);
                                        phase = 6;
                                    }

                                    break;
                                }

                            case 6:
                                mainWin.SwitchToTab("installed");
                                phase = 7;
                                break;

                            case 7:
                                {
                                    var appRow = Descendants(win).OfType<Adw.ActionRow>().FirstOrDefault(r => r.GetName() == "installed-app-sample-custom");
                                    if (appRow is not null)
                                    {
                                        var search = Descendants(win).OfType<Gtk.SearchEntry>().First(s => s.GetName() == "installed-search-entry");
                                        search.SetText("nonexistent-app-xyz");
                                        Check(!Descendants(win).OfType<Adw.ActionRow>().Any(r => r.GetName() == "installed-app-sample-custom"), "installed search filters out non-matching apps");
                                        search.SetText("sample");
                                        Check(Descendants(win).OfType<Adw.ActionRow>().Any(r => r.GetName() == "installed-app-sample-custom"), "installed search matches program by name");
                                        search.SetText(string.Empty);
                                        Screenshot(win, "archive-installer-installed");
                                        var addExistingBtn = Descendants(win).OfType<Gtk.Button>().First(b => b.GetName() == "add-existing-button");
                                        Click(addExistingBtn);
                                        phase = 8;
                                    }

                                    break;
                                }

                            case 8:
                                {
                                    var adoptBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "adopt-folder-manual-tool");
                                    if (adoptBtn is not null)
                                    {
                                        Check(true, "Add Existing dialog discovered unmanaged /opt folder");
                                        Check(Descendants(win).OfType<Gtk.Button>().Any(b => b.GetName() == "adopt-folder-pycharm"), "Add Existing dialog expanded vendor container to propose pycharm");
                                        Check(!Descendants(win).OfType<Gtk.Button>().Any(b => b.GetName() == "adopt-folder-jetbrains"), "Add Existing dialog did not propose vendor parent jetbrains");
                                        Check(!Descendants(win).OfType<Gtk.Button>().Any(b => b.GetName() == "adopt-folder-containerd"), "Add Existing dialog ignored folder without executables");
                                        Screenshot(win, "archive-installer-add-existing");
                                        Click(adoptBtn);
                                        phase = 9;
                                    }

                                    break;
                                }

                            case 9:
                                {
                                    var applyBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "post-install-apply");
                                    if (applyBtn is not null)
                                    {
                                        var desktopSw = Descendants(win).OfType<Adw.SwitchRow>().First(s => s.GetName() == "desktop-enable-switch");
                                        Check(desktopSw.GetActive(), "new .desktop launcher enabled by default when adopted app has none");
                                        var selectAll = Descendants(win).OfType<Gtk.CheckButton>().First(c => c.GetName() == "symlink-select-all");
                                        selectAll.SetActive(true);
                                        Click(applyBtn);
                                        phase = 10;
                                    }

                                    break;
                                }

                            case 10:
                                {
                                    if (Descendants(win).OfType<Gtk.Button>().Any(b => b.GetName() == "post-install-apply"))
                                    {
                                        return true;
                                    }

                                    var manualDesktop = Path.Combine(appsDir, "archive-installer-manual-tool.desktop");
                                    Check(File.Exists(manualDesktop), "adopted program .desktop launcher created");
                                    Check(UnixFs.IsSymlink(Path.Combine(binDir, "manual-tool")), "adopted program CLI symlink created");
                                    Check(Descendants(win).OfType<Adw.ActionRow>().Any(r => r.GetName() == "installed-app-manual-tool"), "adopted program appears in Installed list");
                                    Check(Descendants(win).OfType<Gtk.Label>().Any(l => l.GetName() == "installed-badge-manual-manual-tool"), "manually added program displays Manual badge");
                                    Check(!Descendants(win).OfType<Gtk.Label>().Any(l => l.HasCssClass("status-pill") && l.GetText() == "Installed"), "redundant Installed badge is no longer shown");
                                    Screenshot(win, "archive-installer-installed-manual");
                                    Descendants(win).OfType<Adw.ActionRow>().First(r => r.GetName() == "installed-app-sample-custom").Activate();
                                    phase = 11;
                                    break;
                                }

                            case 11:
                                {
                                    Check(Descendants(win).OfType<Gtk.Button>().Any(b => b.GetName() == "detail-remove-from-list-button"), "detail header offers Remove button");
                                    Check(Descendants(win).OfType<Gtk.Button>().Any(b => b.GetName() == "detail-uninstall-button"), "detail header offers Uninstall button for /opt app");
                                    var openBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "detail-open-button");
                                    Check(openBtn is not null, "detail header offers primary Open button");
                                    Click(openBtn!);
                                    Check(launchedApps.SequenceEqual(["sample-custom"]), "detail Open button launches the program");
                                    Check(Descendants(win).OfType<Adw.ActionRow>().Any(r => r.GetName() == "detail-disk-usage-row"), "detail view displays Disk Usage row");
                                    Screenshot(win, "archive-installer-detail");

                                    File.Delete(Path.Combine(appsDir, "archive-installer-manual-tool.desktop"));
                                    Descendants(win).OfType<Adw.NavigationView>().First(nv => nv.FindPage("installed-list") is not null).PopToTag("installed-list");
                                    phase = 12;
                                    break;
                                }

                            case 12:
                                {
                                    var manualRow = Descendants(win).OfType<Adw.ActionRow>().FirstOrDefault(r => r.GetName() == "installed-app-manual-tool");
                                    if (manualRow is not null)
                                    {
                                        manualRow.Activate();
                                        phase = 13;
                                    }

                                    break;
                                }

                            case 13:
                                {
                                    var repairBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "detail-repair-health-button");
                                    if (repairBtn is not null)
                                    {
                                        Check(true, "detail view displays Health Check and Repair button for missing launcher");
                                        Check(Descendants(win).OfType<Gtk.Button>().Any(b => b.GetName() == "detail-delete-app-button"), "manually added program offers Delete App button instead of Uninstall");
                                        Check(!Descendants(win).OfType<Gtk.Button>().Any(b => b.GetName() == "detail-uninstall-button"), "manually added program does not show Uninstall button");
                                        Click(repairBtn);
                                        phase = 14;
                                    }

                                    break;
                                }

                            case 14:
                                {
                                    if (Descendants(win).OfType<Gtk.Button>().Any(b => b.GetName() == "detail-repair-health-button"))
                                    {
                                        return true;
                                    }

                                    Check(true, "Health Check cleared after clicking Repair");
                                    var removeBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "detail-remove-from-list-button");
                                    if (removeBtn is not null)
                                    {
                                        Click(removeBtn);
                                        phase = 15;
                                    }

                                    break;
                                }

                            case 15:
                                {
                                    var confirmBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetLabel() == "Remove");
                                    if (confirmBtn is not null)
                                    {
                                        Click(confirmBtn);
                                        phase = 16;
                                    }

                                    break;
                                }

                            case 16:
                                {
                                    Check(store.App("manual-tool") is null, "removed program untracked from state store");
                                    Check(!Descendants(win).OfType<Adw.ActionRow>().Any(r => r.GetName() == "installed-app-manual-tool"), "removed program no longer appears in Installed list");
                                    Check(Directory.Exists(manualDir), "removed program files kept on disk");
                                    Check(UnixFs.IsSymlink(Path.Combine(binDir, "manual-tool")), "removed program CLI symlink kept intact");
                                    mainWin.SwitchToTab("log");
                                    phase = 17;
                                    break;
                                }

                            case 17:
                                {
                                    Screenshot(win, "archive-installer-log");
                                    Check(store.AllEvents().Any(e => e.Action == "added"), "chronological log captured added existing program");
                                    Check(store.AllEvents().Any(e => e.Action == "removed"), "chronological log captured removed-from-list event");
                                    Check(store.AllEvents().Count >= 6, "chronological log captured all actions");
                                    simulateMissingTools = true;
                                    mainWin.OpenArchive(srcOkArc);
                                    phase = 18;
                                    break;
                                }

                            case 18:
                                {
                                    var errCard = Descendants(win).OfType<Gtk.Box>().FirstOrDefault(b => b.GetName() == "missing-build-tools-error");
                                    var buildSw = Descendants(win).OfType<Adw.SwitchRow>().FirstOrDefault(s => s.GetName() == "build-from-source-switch");
                                    var installBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "confirm-install-button");
                                    var recheckBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "recheck-build-tools-button");
                                    if (errCard is not null && errCard.GetVisible() && buildSw is not null && installBtn is not null && recheckBtn is not null)
                                    {
                                        Check(buildSw.GetActive(), "source archive enables Build from source switch by default");
                                        Check(installBtn.GetLabel() == "Build & Install", "source archive preview shows Build & Install button");
                                        Check(!installBtn.GetSensitive(), "Build & Install button is disabled when required build tools are missing");
                                        Screenshot(win, "archive-installer-missing-tools");
                                        buildSw.SetActive(false);
                                        Check(installBtn.GetSensitive() && installBtn.GetLabel() == "Extract Anyway", "disabling source build re-enables Extract Anyway");
                                        buildSw.SetActive(true);
                                        Check(!installBtn.GetSensitive(), "re-enabling source build blocks Build & Install again while tools are missing");
                                        simulateMissingTools = false;
                                        Click(recheckBtn);
                                        phase = 19;
                                    }

                                    break;
                                }

                            case 19:
                                {
                                    var errCard = Descendants(win).OfType<Gtk.Box>().FirstOrDefault(b => b.GetName() == "missing-build-tools-error");
                                    var installBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "confirm-install-button");
                                    if (errCard is not null && !errCard.GetVisible() && installBtn is not null && installBtn.GetSensitive())
                                    {
                                        Check(true, "Re-check build tools unlocks Build & Install once tools are available");
                                        Check(Descendants(win).OfType<Adw.ActionRow>().Any(r => r.GetName() == "view-source-readme-row"), "source archive preview offers View Build Instructions row");
                                        Screenshot(win, "archive-installer-source-preview");
                                        Click(installBtn);
                                        phase = 20;
                                    }

                                    break;
                                }

                            case 20:
                                {
                                    var skipBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "post-install-skip");
                                    if (skipBtn is not null)
                                    {
                                        Check(File.Exists(Path.Combine(optRoot, "srcdemo", "bin", "srcdemo")), "built source archive installed cleanly via DESTDIR into opt_root");
                                        Click(skipBtn);
                                        mainWin.OpenArchive(srcFailArc);
                                        phase = 21;
                                    }

                                    break;
                                }

                            case 21:
                                {
                                    var entry = Descendants(win).OfType<Adw.EntryRow>().FirstOrDefault(e => e.GetName() == "target-folder-entry");
                                    var installBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "confirm-install-button");
                                    if (entry is not null && installBtn is not null && entry.GetText() == "faildemo" && installBtn.GetSensitive())
                                    {
                                        Click(installBtn);
                                        phase = 22;
                                    }

                                    break;
                                }

                            case 22:
                                {
                                    var cleanupBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "build-cleanup-button");
                                    var keepBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "build-keep-in-opt-button");
                                    if (cleanupBtn is not null && keepBtn is not null)
                                    {
                                        var hintsBox = Descendants(win).OfType<Gtk.Box>().FirstOrDefault(b => b.GetName() == "build-failure-hints");
                                        Check(hintsBox is not null && hintsBox.GetVisible(), "failed source build shows failure diagnostic hints");
                                        var hintsDetail = Descendants(win).OfType<Gtk.Label>().FirstOrDefault(l => l.GetName() == "build-failure-hints-detail");
                                        Check(hintsDetail is not null && hintsDetail.GetSelectable(), "build failure diagnostic hints text is selectable");
                                        Screenshot(win, "archive-installer-build-failed");
                                        Click(cleanupBtn);
                                        phase = 23;
                                    }

                                    break;
                                }

                            case 23:
                                {
                                    var banner = Descendants(win).OfType<Adw.Banner>().FirstOrDefault(b => b.GetName() == "update-available-banner");
                                    if (banner is not null && banner.GetRevealed())
                                    {
                                        Check(banner.GetTitle().Contains("9.9.9", StringComparison.Ordinal), "daily startup update check revealed update banner with version");
                                        ClickBanner(banner);
                                        phase = 24;
                                    }

                                    break;
                                }

                            case 24:
                                {
                                    var installUpdBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "update-install-button");
                                    if (installUpdBtn is not null)
                                    {
                                        Check(true, "update dialog opened from banner with Download & Install button");
                                        Screenshot(win, "archive-installer-update-dialog");
                                        Click(installUpdBtn);
                                        phase = 25;
                                    }

                                    break;
                                }

                            case 25:
                                {
                                    var restartBtn = Descendants(win).OfType<Gtk.Button>().FirstOrDefault(b => b.GetName() == "update-restart-button" && b.GetVisible());
                                    if (restartBtn is not null)
                                    {
                                        Check(File.ReadAllText(fakeAppImagePath) == "updated-appimage-9.9.9", "in-app updater replaced AppImage file cleanly");
                                        var banner = Descendants(win).OfType<Adw.Banner>().FirstOrDefault(b => b.GetName() == "update-available-banner");
                                        Check(banner is not null && !banner.GetRevealed(), "update banner hidden after update completes");
                                        Click(restartBtn);
                                        Check(relaunchedPaths.SequenceEqual([fakeAppImagePath]), "Restart Now relaunched updated AppImage");
                                        gtkApp.Quit();
                                        return false;
                                    }

                                    break;
                                }
                        }

                        return true;
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        Console.Error.WriteLine($"FAIL: {ex.Message}");
                        Console.Error.WriteLine(ex);
                        win.Close();
                        gtkApp.Quit();
                        return false;
                    }
                });

                return mainWin;
            };

            var exitCode = app.Run([]);
            if (failed || exitCode != 0)
            {
                return failed ? 1 : exitCode;
            }

            // Phase 26: Verify launching with a bare archive argument ("Open With") invokes OnOpen.
            var openWithFailed = false;
            var openWithApp = new ArchiveInstallerApp();
            openWithApp.WindowFactory = gtkApp =>
            {
                var openStore = new StateStore(dataDir, migrateLegacy: false);
                var openInstaller = new Installer(openStore, optRoot, binDir);
                var openDesktopMgr = new DesktopEntryManager(appsDir, iconsDir);
                var openSymlinkMgr = new SymlinkManager(openInstaller.Runner);
                var openWin = new MainWindow(gtkApp, new MainWindowOptions
                {
                    Store = openStore,
                    Installer = openInstaller,
                    DesktopManager = openDesktopMgr,
                    SymlinkManager = openSymlinkMgr,
                    UpdateRuntime = RuntimeKind.Native,
                });
                var win = openWin.Window;
                var openTicks = 0;

                GLib.Functions.TimeoutAdd(GLib.Constants.PRIORITY_DEFAULT, 250, () =>
                {
                    try
                    {
                        openTicks++;
                        if (openTicks > 40)
                        {
                            throw new TimeoutException("Open-With smoke test timed out waiting for preview page");
                        }

                        var entry = Descendants(win).OfType<Adw.EntryRow>().FirstOrDefault(e => e.GetName() == "target-folder-entry");
                        if (entry is not null)
                        {
                            Check(entry.GetText() == "sample-custom", "launching with archive CLI argument opens preview automatically");
                            gtkApp.Quit();
                            return false;
                        }

                        return true;
                    }
                    catch (Exception ex)
                    {
                        openWithFailed = true;
                        Console.Error.WriteLine($"FAIL: {ex.Message}");
                        Console.Error.WriteLine(ex);
                        win.Close();
                        gtkApp.Quit();
                        return false;
                    }
                });

                return openWin;
            };

            var openWithExit = openWithApp.Run([arcV1]);
            return (failed || openWithFailed) ? 1 : openWithExit;
        }
        finally
        {
            try
            {
                UnixFs.SetFileMode(restrictedBin, (UnixFileMode)0x1ED);
            }
            catch
            {
            }

            try
            {
                UnixFs.SetFileMode(lockedTop, (UnixFileMode)0x1ED);
            }
            catch
            {
            }

            UnixFs.DeleteRecursively(tempRoot);
        }
    }
}
