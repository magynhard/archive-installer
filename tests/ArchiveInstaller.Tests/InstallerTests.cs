using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class InstallerTests
{
    [Fact]
    public void InstallsRemembersMappingOverwritesCleansExpiredBackupsRollsBackAndUninstalls()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var dataDir = Path.Combine(dir, "data");
            Directory.CreateDirectory(optRoot);
            Directory.CreateDirectory(binDir);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, binDir);

            var src1 = Path.Combine(dir, "src1");
            Directory.CreateDirectory(Path.Combine(src1, "demoapp-1.0.0-linux-x64", "bin"));
            var exe1 = Path.Combine(src1, "demoapp-1.0.0-linux-x64", "bin", "demoapp");
            File.WriteAllText(exe1, "#!/bin/sh\necho v1\n");
            TestHelpers.Chmod(exe1, 0x1ED);
            var arc1 = TestHelpers.CreateTarArchive(Path.Combine(dir, "demoapp-1.0.0-linux-x64.tar.gz"), src1, "gz");

            var info1 = ArchiveInspector.Inspect(arc1);
            Assert.Equal("demoapp", info1.NormalizedName);

            var t1 = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
            var res1 = installer.Install(info1, "demoapp-lts", now: t1);
            Assert.False(res1.Overwritten);
            Assert.Null(res1.BackupPath);
            Assert.Contains("echo v1", File.ReadAllText(Path.Combine(optRoot, "demoapp-lts", "bin", "demoapp")), StringComparison.Ordinal);
            Assert.Equal("demoapp-lts", store.SuggestedFolderName("demoapp"));

            var oldBak = Path.Combine(optRoot, "oldapp.bak.2026-11-10");
            Directory.CreateDirectory(oldBak);
            File.WriteAllText(Path.Combine(oldBak, "stale.txt"), "old");

            var src2 = Path.Combine(dir, "src2");
            Directory.CreateDirectory(Path.Combine(src2, "demoapp-2.0.0-linux-x64", "bin"));
            var exe2 = Path.Combine(src2, "demoapp-2.0.0-linux-x64", "bin", "demoapp");
            File.WriteAllText(exe2, "#!/bin/sh\necho v2\n");
            TestHelpers.Chmod(exe2, 0x1ED);
            var arc2 = TestHelpers.CreateTarArchive(Path.Combine(dir, "demoapp-2.0.0-linux-x64.tar.gz"), src2, "gz");

            var info2 = ArchiveInspector.Inspect(arc2);
            var t2 = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
            var res2 = installer.Install(info2, "demoapp-lts", now: t2);
            Assert.True(res2.Overwritten);
            Assert.Equal(Path.Combine(optRoot, "demoapp-lts.bak.2026-11-27"), res2.BackupPath);
            Assert.Contains("echo v2", File.ReadAllText(Path.Combine(optRoot, "demoapp-lts", "bin", "demoapp")), StringComparison.Ordinal);
            Assert.Contains("echo v1", File.ReadAllText(Path.Combine(res2.BackupPath!, "bin", "demoapp")), StringComparison.Ordinal);

            Assert.Contains(oldBak, res2.CleanedBackups);
            Assert.False(Directory.Exists(oldBak));

            var backups = installer.ListBackups("demoapp-lts", now: t2);
            Assert.Single(backups);
            var t3 = new DateTimeOffset(2026, 11, 27, 12, 5, 0, TimeSpan.Zero);
            var stash = installer.Rollback("demoapp-lts", backups[0], now: t3);
            Assert.Contains("echo v1", File.ReadAllText(Path.Combine(optRoot, "demoapp-lts", "bin", "demoapp")), StringComparison.Ordinal);
            Assert.Contains("echo v2", File.ReadAllText(Path.Combine(stash, "bin", "demoapp")), StringComparison.Ordinal);

            var actions = store.AllEvents().Select(e => e.Action).ToList();
            Assert.Contains("installed", actions);
            Assert.Contains("overwritten", actions);
            Assert.Contains("rolled_back", actions);
            Assert.Equal(3, store.EventsFor("demoapp-lts").Count);

            installer.Uninstall("demoapp-lts", removeBackups: true, now: t3);
            Assert.False(Directory.Exists(Path.Combine(optRoot, "demoapp-lts")));
            Assert.Empty(installer.ListBackups("demoapp-lts", now: t3));
            Assert.Null(store.App("demoapp-lts"));
            Assert.Equal("uninstalled", store.AllEvents()[0].Action);
        });
    }

    [Fact]
    public void DiscoversUnmanagedFoldersAdoptsExistingAndSafelyRemovesExternalWithoutDeletingFiles()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var dataDir = Path.Combine(dir, "data");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            var externalApp = Path.Combine(dir, "external-apps", "custom-tool");
            foreach (var d in new[] { optRoot, binDir, dataDir, appsDir, iconsDir, Path.Combine(externalApp, "bin") })
            {
                Directory.CreateDirectory(d);
            }

            var manualOpt = Path.Combine(optRoot, "manual-editor");
            Directory.CreateDirectory(Path.Combine(manualOpt, "bin"));
            var manualExe = Path.Combine(manualOpt, "bin", "manual-editor");
            File.WriteAllText(manualExe, "#!/bin/sh\necho manual\n");
            TestHelpers.Chmod(manualExe, 0x1ED);
            var manualIcon = Path.Combine(manualOpt, "manual-editor.svg");
            File.WriteAllText(manualIcon, "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
            File.CreateSymbolicLink(Path.Combine(binDir, "manual-editor"), manualExe);

            Directory.CreateDirectory(Path.Combine(optRoot, "manual-editor.bak.2026-11-20"));
            Directory.CreateDirectory(Path.Combine(optRoot, "manual-editor.installing.12345"));
            Directory.CreateDirectory(Path.Combine(optRoot, ".hidden-dir"));

            var existingDesktop = Path.Combine(appsDir, "manual-editor-user.desktop");
            File.WriteAllText(existingDesktop, $"""
                [Desktop Entry]
                Type=Application
                Name=Manual Editor Pro
                Exec={manualExe} %F
                Icon={manualIcon}
                """);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, binDir);
            var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
            var symlinkMgr = new SymlinkManager(installer.Runner);

            Assert.Equal(["manual-editor"], installer.DiscoverUnmanagedFolders().Select(f => f.FolderName).ToList());

            var rec = installer.AdoptExisting(manualOpt, desktopMgr, symlinkMgr);
            Assert.Equal("manual-editor", rec.FolderName);
            Assert.Equal("Manual Editor Pro", rec.DisplayName);
            Assert.Equal(manualOpt, rec.TargetPath);
            Assert.Equal(existingDesktop, rec.DesktopFilePath);
            Assert.Equal(manualIcon, rec.IconPath);
            Assert.Equal([Path.Combine(binDir, "manual-editor")], rec.Symlinks);
            Assert.Equal(string.Empty, rec.LastArchive);
            Assert.Equal("added", store.AllEvents()[0].Action);

            Assert.Empty(installer.DiscoverUnmanagedFolders());
            Assert.Throws<ArchiveError>(() => installer.AdoptExisting(manualOpt, desktopMgr, symlinkMgr));

            var extExe = Path.Combine(externalApp, "bin", "custom-tool");
            File.WriteAllText(extExe, "#!/bin/sh\necho ext\n");
            TestHelpers.Chmod(extExe, 0x1ED);
            var extRec = installer.AdoptExisting(externalApp, desktopMgr, symlinkMgr);
            Assert.Equal("custom-tool", extRec.FolderName);
            Assert.Equal(externalApp, extRec.TargetPath);
            Assert.Null(extRec.DesktopFilePath);
            Assert.False(installer.IsManagedInOptRoot(extRec.TargetPath));

            installer.Uninstall(extRec.FolderName, removeBackups: false, removeFiles: false);
            Assert.True(Directory.Exists(externalApp));
            Assert.True(File.Exists(extExe));
            Assert.Null(store.App(extRec.FolderName));

            installer.RemoveFromList("manual-editor");
            Assert.Null(store.App("manual-editor"));
            Assert.True(Directory.Exists(manualOpt));
            Assert.True(File.Exists(manualExe));
            Assert.True(Directory.Exists(Path.Combine(optRoot, "manual-editor.bak.2026-11-20")));
            Assert.True(File.Exists(existingDesktop));
            Assert.True(UnixFs.IsSymlink(Path.Combine(binDir, "manual-editor")));
            Assert.Equal("removed", store.AllEvents()[0].Action);
            Assert.Equal(["manual-editor"], installer.DiscoverUnmanagedFolders().Select(f => f.FolderName).ToList());
        });
    }

    [Fact]
    public void ExpandsVendorContainersAndEnforcesManualDeleteSafety()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var dataDir = Path.Combine(dir, "data");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            foreach (var d in new[] { optRoot, binDir, dataDir, appsDir, iconsDir })
            {
                Directory.CreateDirectory(d);
            }

            var chromeDir = Path.Combine(optRoot, "google", "chrome");
            Directory.CreateDirectory(chromeDir);
            var chromeExe = Path.Combine(chromeDir, "google-chrome");
            File.WriteAllText(chromeExe, "#!/bin/sh\necho chrome\n");
            TestHelpers.Chmod(chromeExe, 0x1ED);

            var ideaDir = Path.Combine(optRoot, "jetbrains", "idea");
            var pycharmDir = Path.Combine(optRoot, "jetbrains", "pycharm");
            var notesDir = Path.Combine(optRoot, "jetbrains", "notes");
            Directory.CreateDirectory(Path.Combine(ideaDir, "bin"));
            Directory.CreateDirectory(Path.Combine(pycharmDir, "bin"));
            Directory.CreateDirectory(notesDir);
            File.WriteAllText(Path.Combine(ideaDir, "bin", "idea.sh"), "#!/bin/sh\n");
            TestHelpers.Chmod(Path.Combine(ideaDir, "bin", "idea.sh"), 0x1ED);
            File.WriteAllText(Path.Combine(pycharmDir, "bin", "pycharm.sh"), "#!/bin/sh\n");
            TestHelpers.Chmod(Path.Combine(pycharmDir, "bin", "pycharm.sh"), 0x1ED);
            File.WriteAllText(Path.Combine(notesDir, "README.txt"), "not an app\n");

            var normalApp = Path.Combine(optRoot, "mygame");
            Directory.CreateDirectory(Path.Combine(normalApp, "lib"));
            Directory.CreateDirectory(Path.Combine(normalApp, "subtool"));
            File.WriteAllText(Path.Combine(normalApp, "mygame"), "#!/bin/sh\n");
            TestHelpers.Chmod(Path.Combine(normalApp, "mygame"), 0x1ED);
            File.WriteAllText(Path.Combine(normalApp, "subtool", "helper"), "#!/bin/sh\n");
            TestHelpers.Chmod(Path.Combine(normalApp, "subtool", "helper"), 0x1ED);

            var emptyData = Path.Combine(optRoot, "data-only");
            Directory.CreateDirectory(emptyData);
            File.WriteAllText(Path.Combine(emptyData, "info.txt"), "just text\n");

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, binDir);
            var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
            var symlinkMgr = new SymlinkManager(installer.Runner);

            var discovered = installer.DiscoverUnmanagedFolders(symlinkMgr)
                .Select(f => f.TargetPath)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
            var expected = new[] { chromeDir, ideaDir, pycharmDir, normalApp }.OrderBy(p => p, StringComparer.Ordinal).ToList();
            Assert.Equal(expected, discovered);

            var rec = installer.AdoptExisting(ideaDir, desktopMgr, symlinkMgr);
            Assert.Equal(ideaDir, rec.TargetPath);
            var remainingPaths = installer.DiscoverUnmanagedFolders(symlinkMgr).Select(f => f.TargetPath).ToList();
            Assert.Contains(pycharmDir, remainingPaths);
            Assert.DoesNotContain(ideaDir, remainingPaths);
            Assert.DoesNotContain(Path.Combine(optRoot, "jetbrains"), remainingPaths);

            var fakeHome = Path.Combine(dir, "home");
            var homeApp = Path.Combine(fakeHome, "apps", "my-home-app");
            var homeDownloads = Path.Combine(fakeHome, "Downloads");
            Directory.CreateDirectory(homeApp);
            Directory.CreateDirectory(homeDownloads);

            Assert.True(installer.CanDeleteManually(ideaDir, fakeHome));
            Assert.True(installer.CanDeleteManually(homeApp, fakeHome));
            Assert.False(installer.CanDeleteManually(optRoot, fakeHome));
            Assert.False(installer.CanDeleteManually(fakeHome, fakeHome));
            Assert.False(installer.CanDeleteManually(homeDownloads, fakeHome));
            Assert.False(installer.CanDeleteManually("/usr", fakeHome));

            installer.Uninstall(rec.FolderName, removeBackups: true, removeFiles: true, allowManualDelete: true, homeDir: fakeHome);
            Assert.False(Directory.Exists(ideaDir));
            Assert.True(Directory.Exists(pycharmDir));
            Assert.Null(store.App(rec.FolderName));

            var homeExe = Path.Combine(homeApp, "run-home");
            File.WriteAllText(homeExe, "#!/bin/sh\n");
            TestHelpers.Chmod(homeExe, 0x1ED);
            var homeRec = installer.AdoptExisting(homeApp, desktopMgr, symlinkMgr);
            var homeDesk = desktopMgr.CreateDesktopEntry(
                homeRec.FolderName,
                homeRec.TargetPath,
                new DesktopEntryConfig("My Home App", homeExe, null, ["Utility"]));
            store.UpdateIntegration(homeRec.FolderName, desktopFilePath: homeDesk, updateDesktop: true);
            installer.Uninstall(homeRec.FolderName, removeBackups: true, removeFiles: true, allowManualDelete: true, homeDir: fakeHome);
            Assert.False(Directory.Exists(homeApp));
            Assert.False(File.Exists(homeDesk));
            Assert.Null(store.App(homeRec.FolderName));
        });
    }

    [Fact]
    public void DetectsFlatpakPortalAndFusePathsAndStagesHostReadableCopies()
    {
        Assert.True(PrivilegedRunner.NeedsHostStaging("/run/user/1000/doc/8WJMJC_WFm3ENA_xDiXDxw/obsidian-1.15.1.tar.gz", sandboxed: false));
        Assert.True(PrivilegedRunner.NeedsHostStaging("/run/user/1000/doc/8WJMJC_WFm3ENA_xDiXDxw/obsidian-1.15.1.tar.gz", sandboxed: true));
        Assert.True(PrivilegedRunner.NeedsHostStaging("/run/user/1000/gvfs/sftp:host=example/app.tar.gz", sandboxed: false));
        Assert.True(PrivilegedRunner.NeedsHostStaging("/tmp/private-sandbox-archive.tar.gz", sandboxed: true));
        Assert.False(PrivilegedRunner.NeedsHostStaging("/tmp/host-archive.tar.gz", sandboxed: false));
        Assert.False(PrivilegedRunner.NeedsHostStaging("/home/user/Downloads/obsidian-1.15.1.tar.gz", sandboxed: true));

        var origin = PrivilegedRunner.ParseDocumentInfoOrigin("""
            id: 8WJMJC_WFm3ENA_xDiXDxw
            path: /run/user/1000/doc/8WJMJC_WFm3ENA_xDiXDxw/obsidian-1.15.1.tar.gz
            origin: /home/user/My Downloads/obsidian-1.15.1.tar.gz
            permissions:
              de.magynhard.ArchiveInstaller read, write
            """);
        Assert.Equal("/home/user/My Downloads/obsidian-1.15.1.tar.gz", origin);

        TestHelpers.WithTempDir(dir =>
        {
            var archive = Path.Combine(dir, "obsidian-1.15.1.tar.gz");
            File.WriteAllText(archive, "fake-gzip-payload");
            var stageRoot = Path.Combine(dir, "cache");
            var runner = new PrivilegedRunner(Path.Combine(dir, "opt"), Path.Combine(dir, "bin"));

            var (cleanupNone, unchanged) = runner.StageArchiveForHost(archive, sandboxed: false, baseDir: stageRoot);
            Assert.Null(cleanupNone);
            Assert.Equal(archive, unchanged);

            var (cleanupDir, staged) = runner.StageArchiveForHost(archive, sandboxed: true, baseDir: stageRoot);
            try
            {
                Assert.NotNull(cleanupDir);
                Assert.NotEqual(archive, staged);
                Assert.Equal("obsidian-1.15.1.tar.gz", Path.GetFileName(staged));
                Assert.StartsWith(stageRoot, staged, StringComparison.Ordinal);
                Assert.Equal("fake-gzip-payload", File.ReadAllText(staged));
            }
            finally
            {
                if (cleanupDir is not null)
                {
                    UnixFs.DeleteRecursively(cleanupDir);
                }
            }
        });
    }
}
