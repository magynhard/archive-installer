using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class ZipHealthUsageTests
{
    [Fact]
    public void InspectsAndInstallsSingleRootZipArchivesWithExecutablePermissions()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var dataDir = Path.Combine(dir, "data");
            Directory.CreateDirectory(optRoot);
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(dataDir);

            var src = Path.Combine(dir, "zip-src");
            Directory.CreateDirectory(Path.Combine(src, "zipapp-1.5.0-linux-x86_64", "bin"));
            var exe = Path.Combine(src, "zipapp-1.5.0-linux-x86_64", "bin", "zipapp");
            File.WriteAllText(exe, "#!/bin/sh\necho zip-v1.5\n");
            TestHelpers.Chmod(exe, 0x1ED);
            File.WriteAllText(Path.Combine(src, "zipapp-1.5.0-linux-x86_64", "data.bin"), new string('A', 2048));

            var zipPath = TestHelpers.CreateZipArchive(Path.Combine(dir, "zipapp-1.5.0-linux-x86_64.zip"), src);
            Assert.True(Normalizer.IsSupportedArchive(zipPath));
            Assert.Equal("ZIP", Normalizer.FormatLabel(zipPath));

            var info = ArchiveInspector.Inspect(zipPath);
            Assert.Equal("ZIP", info.FormatLabel);
            Assert.Equal("zipapp-1.5.0-linux-x86_64", info.SingleRootDir);
            Assert.Equal("zipapp", info.NormalizedName);
            Assert.Equal("1.5.0", info.DetectedVersion);
            Assert.Equal(["bin/zipapp"], info.ExecutableCandidates);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, binDir);
            var res = installer.Install(info, info.NormalizedName);
            var installedExe = Path.Combine(res.TargetPath, "bin", "zipapp");
            Assert.True(File.Exists(installedExe));
            Assert.True(UnixFs.IsExecutable(installedExe));

            var sz = DiskUsage.DirectorySizeBytes(res.TargetPath);
            Assert.True(sz >= 2048UL);
        });
    }

    [Fact]
    public void RejectsUnsafeZipArchivesWithPathTraversalOrEscapingSymlinks()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var python3 = UnixFs.FindExecutable("python3") ?? "/usr/bin/python3";

            var badZip = Path.Combine(dir, "bad-traversal.zip");
            SubprocessOutput.Run([python3, "-c", "import sys, zipfile\nwith zipfile.ZipFile(sys.argv[1], 'w') as zf:\n  zf.writestr('../escape.txt', 'nope')", badZip]);
            Assert.Throws<UnsafeArchiveError>(() => ArchiveInspector.Inspect(badZip));

            var badLinkZip = Path.Combine(dir, "bad-link.zip");
            SubprocessOutput.Run([python3, "-c", "import stat, sys, zipfile\nwith zipfile.ZipFile(sys.argv[1], 'w') as zf:\n  zi = zipfile.ZipInfo('app/evil')\n  zi.external_attr = (stat.S_IFLNK | 0o777) << 16\n  zf.writestr(zi, b'../../etc/passwd')", badLinkZip]);
            Assert.Throws<UnsafeArchiveError>(() => ArchiveInspector.Inspect(badLinkZip));
        });
    }

    [Fact]
    public void DetectsAndRepairsHealthIssuesAndReportsDiskUsageAccurately()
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

            var appDir = Path.Combine(optRoot, "healthtool");
            Directory.CreateDirectory(Path.Combine(appDir, "bin"));
            var exe = Path.Combine(appDir, "bin", "healthtool");
            File.WriteAllText(exe, "#!/bin/sh\necho ok\n");
            TestHelpers.Chmod(exe, 0x1ED);
            File.WriteAllText(Path.Combine(appDir, "payload.dat"), new string('B', 4096));

            var locked = Path.Combine(appDir, "locked");
            Directory.CreateDirectory(locked);
            TestHelpers.Chmod(locked, 0);

            try
            {
                var store = new StateStore(dataDir, migrateLegacy: false);
                var installer = new Installer(store, optRoot, binDir);
                var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
                var symlinkMgr = new SymlinkManager(installer.Runner);

                var rec = installer.AdoptExisting(appDir, desktopMgr, symlinkMgr);
                var desktopPath = desktopMgr.CreateDesktopEntry(
                    rec.FolderName,
                    rec.TargetPath,
                    new DesktopEntryConfig("Health Tool", exe, null, ["Utility"]));
                var candidates = symlinkMgr.DiscoverExecutables(appDir);
                var links = symlinkMgr.Sync(candidates, []);
                rec = store.UpdateIntegration(rec.FolderName, desktopFilePath: desktopPath, updateDesktop: true, symlinks: links)!;

                Assert.True(HealthChecker.Check(rec, desktopMgr).Healthy);

                var summary = DiskUsage.MeasureAll(store.Apps(), installer.ListBackups());
                Assert.True(summary.TotalAppsBytes >= 4096UL);

                File.Delete(exe);
                File.Delete(desktopPath);

                var brokenHealth = HealthChecker.Check(rec, desktopMgr);
                Assert.False(brokenHealth.Healthy);
                Assert.Single(brokenHealth.BrokenSymlinks);
                Assert.True(brokenHealth.MissingDesktop);
                Assert.True(brokenHealth.AutoRepairable);

                var stdout = new StringWriter();
                var stderr = new StringWriter();
                var code = Cli.RunIfCli(
                    ["repair", "healthtool"],
                    stdout: stdout,
                    stderr: stderr,
                    store: store,
                    installer: installer,
                    desktopManager: desktopMgr,
                    symlinkManager: symlinkMgr);
                Assert.Equal(0, code);
                Assert.Empty(stderr.ToString());
                Assert.Contains("Removed 1 broken symlink", stdout.ToString(), StringComparison.Ordinal);
                Assert.Contains("Cleared missing desktop launcher", stdout.ToString(), StringComparison.Ordinal);

                Assert.False(UnixFs.IsSymlink(Path.Combine(binDir, "healthtool")));
                var repairedRec = store.App("healthtool")!;
                Assert.Empty(repairedRec.Symlinks);
                Assert.Null(repairedRec.DesktopFilePath);
                Assert.True(HealthChecker.Check(repairedRec, desktopMgr).Healthy);

                var badDesktop = desktopMgr.CreateDesktopEntry(
                    repairedRec.FolderName,
                    repairedRec.TargetPath,
                    new DesktopEntryConfig("Health Tool", Path.Combine(appDir, "bin", "does-not-exist"), null, ["Utility"]));
                var recBadExec = store.UpdateIntegration(repairedRec.FolderName, desktopFilePath: badDesktop, updateDesktop: true)!;
                Assert.True(HealthChecker.Check(recBadExec, desktopMgr).BrokenDesktopExec);
            }
            finally
            {
                TestHelpers.Chmod(locked, 0x1ED);
            }
        });
    }

    [Fact]
    public void PreservesSafeRelativeParentSymlinksInZipArchivesDuringInstallAndSourceBuild()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var zipPath = Path.Combine(dir, "relsym-1.0.0.zip");
            var script = """
                import sys, zipfile
                with zipfile.ZipFile(sys.argv[1], "w") as zf:
                    asset = zipfile.ZipInfo("relsym-1.0.0/extra/logo.txt")
                    asset.external_attr = (0o100644 << 16)
                    zf.writestr(asset, "logo-bytes")

                    link = zipfile.ZipInfo("relsym-1.0.0/sub/extra")
                    link.create_system = 3
                    link.external_attr = (0o120777 << 16)
                    zf.writestr(link, "../extra")

                    mk = zipfile.ZipInfo("relsym-1.0.0/Makefile")
                    mk.external_attr = (0o100644 << 16)
                    mk_body = "all:\n\ttest -f sub/extra/logo.txt\n\tmkdir -p bin && printf '#!/bin/sh\\necho ok\\n' > bin/relsym && chmod 755 bin/relsym\ninstall:\n\tmkdir -p $(DESTDIR)$(PREFIX)/bin && cp bin/relsym $(DESTDIR)$(PREFIX)/bin/relsym\n"
                    zf.writestr(mk, mk_body)
                """;
            var py = UnixFs.FindExecutable("python3") ?? "/usr/bin/python3";
            var res = ArchiveInstaller.Core.Subprocess.SubprocessOutput.Run([py, "-c", script, zipPath]);
            Assert.True(res.Success, res.Stderr);

            var info = ArchiveInspector.Inspect(zipPath);
            Assert.Equal("relsym-1.0.0", info.SingleRootDir);

            // 1. Source build extracts zip and verifies sub/extra/logo.txt resolves through ../extra
            var outcome = SourceBuilder.Build(
                archivePath: zipPath,
                singleRoot: info.SingleRootDir,
                folderName: "relsym",
                targetPath: Path.Combine(dir, "opt", "relsym"),
                commands: "make && make install DESTDIR=\"$STAGE\" PREFIX=\"$PREFIX\"",
                onOutput: _ => { });
            try
            {
                Assert.True(outcome.Succeeded, outcome.Log);
                Assert.NotNull(outcome.InstallSourceDir);
                Assert.True(File.Exists(Path.Combine(outcome.InstallSourceDir!, "bin", "relsym")));
            }
            finally
            {
                SourceBuilder.CleanupWorkspace(outcome.WorkspaceDir);
            }

            // 2. Direct archive install also preserves the relative symlink
            var store = new StateStore(Path.Combine(dir, "data"), migrateLegacy: false);
            var installer = new Installer(store, Path.Combine(dir, "opt"), Path.Combine(dir, "bin"));
            var installed = installer.Install(info, "relsym");
            Assert.True(UnixFs.IsSymlink(Path.Combine(installed.TargetPath, "sub", "extra")));
            Assert.Equal("logo-bytes", File.ReadAllText(Path.Combine(installed.TargetPath, "sub", "extra", "logo.txt")));
        });
    }
}
