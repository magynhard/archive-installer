using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class DesktopAndSymlinksTests
{
    [Fact]
    public void RewritesIncludedDesktopDiscoversIconsCreatesCustomEntriesAndManagesSymlinks()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var appDir = Path.Combine(optRoot, "studio");
            var binDir = Path.Combine(dir, "usr-local-bin");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            Directory.CreateDirectory(Path.Combine(appDir, "bin"));
            Directory.CreateDirectory(Path.Combine(appDir, "share", "icons"));
            Directory.CreateDirectory(binDir);

            var cli1 = Path.Combine(appDir, "bin", "studio");
            var cli2 = Path.Combine(appDir, "studio-helper");
            var libSo = Path.Combine(appDir, "libfoo.so.1");
            File.WriteAllText(cli1, "#!/bin/sh\necho studio\n");
            File.WriteAllText(cli2, "#!/bin/sh\necho helper\n");
            File.WriteAllText(libSo, "binary");
            TestHelpers.Chmod(cli1, 0x1ED);
            TestHelpers.Chmod(cli2, 0x1ED);
            TestHelpers.Chmod(libSo, 0x1ED);

            var iconSvg = Path.Combine(appDir, "share", "icons", "studio-logo.svg");
            File.WriteAllText(iconSvg, "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");

            var includedDesktop = Path.Combine(appDir, "studio.desktop");
            File.WriteAllText(includedDesktop, """
                [Desktop Entry]
                Type=Application
                Name=Studio App
                Exec=bin/studio %F
                Icon=studio-logo
                Categories=Graphics;
                """);

            var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
            Assert.Single(desktopMgr.FindIncludedDesktopFiles(appDir));
            Assert.Equal([iconSvg], desktopMgr.FindIcons(appDir, "studio"));

            var installedDesktop = desktopMgr.InstallIncludedDesktop("studio", appDir, includedDesktop);
            var content = File.ReadAllText(installedDesktop);
            Assert.Contains($"Exec={cli1} %F", content, StringComparison.Ordinal);
            Assert.Contains($"Icon={iconSvg}", content, StringComparison.Ordinal);
            Assert.Contains("StartupWMClass=studio", content, StringComparison.Ordinal);

            var extIcon = Path.Combine(dir, "custom.png");
            File.WriteAllText(extIcon, "PNGDATA");
            var cfg = new DesktopEntryConfig("Studio Custom", cli1, extIcon, ["Development", "Graphics"], "Custom launch", false);
            var customPath = desktopMgr.CreateDesktopEntry("studio", appDir, cfg);
            var customContent = File.ReadAllText(customPath);
            Assert.Contains("Name=Studio Custom", customContent, StringComparison.Ordinal);
            Assert.Contains("Categories=Development;Graphics;", customContent, StringComparison.Ordinal);
            Assert.Contains($"Icon={Path.Combine(iconsDir, "studio.png")}", customContent, StringComparison.Ordinal);
            Assert.Contains("StartupWMClass=studio", customContent, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(iconsDir, "studio.png")));

            var runner = new PrivilegedRunner(optRoot, binDir);
            var symlinkMgr = new SymlinkManager(runner);
            var candidates = symlinkMgr.DiscoverExecutables(appDir);
            Assert.Equal(["studio", "studio-helper"], candidates.Select(c => c.Name).ToList());

            var linked = symlinkMgr.Sync(candidates, []);
            Assert.Equal(2, linked.Count);
            Assert.True(UnixFs.IsSymlink(Path.Combine(binDir, "studio")));
            Assert.True(UnixFs.IsSymlink(Path.Combine(binDir, "studio-helper")));

            var remaining = symlinkMgr.Sync([candidates[0]], linked);
            Assert.Equal([Path.Combine(binDir, "studio")], remaining);
            Assert.True(UnixFs.IsSymlink(Path.Combine(binDir, "studio")));
            Assert.False(UnixFs.IsSymlink(Path.Combine(binDir, "studio-helper")));
        });
    }

    [Fact]
    public void DetectsStartupWmClassForElectronAndIgnoresChromiumHelpers()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var appDir = Path.Combine(optRoot, "antigravity-ide");
            var binDir = Path.Combine(dir, "bin");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            Directory.CreateDirectory(Path.Combine(appDir, "resources", "app"));
            Directory.CreateDirectory(binDir);

            var exe = Path.Combine(appDir, "antigravity");
            var sandbox = Path.Combine(appDir, "chrome-sandbox");
            var crashpad = Path.Combine(appDir, "chrome_crashpad_handler");
            foreach (var f in new[] { exe, sandbox, crashpad })
            {
                File.WriteAllText(f, "#!/bin/sh\n");
                TestHelpers.Chmod(f, 0x1ED);
            }

            File.WriteAllText(Path.Combine(appDir, "resources", "app", "product.json"), """{"applicationName":"antigravity","nameShort":"Antigravity"}""");

            var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
            Assert.Equal("antigravity", desktopMgr.DetectStartupWmClass(appDir, exe, "antigravity-ide"));

            var cfg = new DesktopEntryConfig("Antigravity IDE", exe, null, ["Development"]);
            var desktopPath = desktopMgr.CreateDesktopEntry("antigravity-ide", appDir, cfg);
            Assert.Contains("StartupWMClass=antigravity", File.ReadAllText(desktopPath), StringComparison.Ordinal);

            var runner = new PrivilegedRunner(optRoot, binDir);
            var symlinkMgr = new SymlinkManager(runner);
            Assert.Equal(["antigravity"], symlinkMgr.DiscoverExecutables(appDir).Select(c => c.Name).ToList());
        });
    }

    [Fact]
    public void DetectsManualDesktopLaunchersWithoutPrefixCollisions()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var app1 = Path.Combine(optRoot, "mytool");
            var app2 = Path.Combine(optRoot, "mytool-pro");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            foreach (var d in new[] { app1, app2, appsDir, iconsDir })
            {
                Directory.CreateDirectory(d);
            }

            var otherDesktop = Path.Combine(appsDir, "mytool-pro.desktop");
            File.WriteAllText(otherDesktop, $"""
                [Desktop Entry]
                Type=Application
                Name=MyTool Pro
                Exec={app2}/mytool-pro %U
                """);

            var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
            Assert.Null(desktopMgr.FindExistingLauncherFor(app1, "mytool"));
            Assert.Equal(otherDesktop, desktopMgr.FindExistingLauncherFor(app2, "mytool-pro"));
        });
    }

    [Fact]
    public void PrefersExistingDesktopLauncherIconIncludingPathMatchAndThemeNames()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var dataDir = Path.Combine(dir, "data");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            var appDir = Path.Combine(optRoot, "clonk_rage");
            foreach (var d in new[] { appDir, binDir, dataDir, appsDir, iconsDir })
            {
                Directory.CreateDirectory(d);
            }

            File.WriteAllText(Path.Combine(appDir, "clonk_rage.svg"), "<svg/>");
            var realIcon = Path.Combine(appDir, "custom-badge.png");
            File.WriteAllText(realIcon, "pngdata");

            var desktopPath = Path.Combine(appsDir, "clonk-rage.desktop");
            File.WriteAllText(desktopPath, $"""
                [Desktop Entry]
                Type=Application
                Name=Clonk Rage
                Path={appDir}
                Exec=./clonk
                Icon=custom-badge.png
                """);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, binDir);
            var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
            var symlinkMgr = new SymlinkManager(installer.Runner);

            Assert.Equal(desktopPath, desktopMgr.FindExistingLauncherFor(appDir, "clonk_rage"));
            var rec = installer.AdoptExisting(appDir, desktopMgr, symlinkMgr);
            Assert.Equal(desktopPath, rec.DesktopFilePath);
            Assert.Equal("Clonk Rage", rec.DisplayName);
            Assert.Equal(realIcon, rec.IconPath);
            Assert.Equal("clonk-theme-icon", desktopMgr.ResolveDesktopIcon("clonk-theme-icon", appDir));
        });
    }

    [Fact]
    public void IgnoresBrowserPwasResolvesSymlinksAndShellWrappersAndUsesBfsForIcons()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var dataDir = Path.Combine(dir, "data");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            var chromeDir = Path.Combine(optRoot, "google", "chrome");
            foreach (var d in new[] { chromeDir, binDir, dataDir, appsDir, iconsDir })
            {
                Directory.CreateDirectory(d);
            }

            var chromeExe = Path.Combine(chromeDir, "google-chrome");
            File.WriteAllText(chromeExe, "#!/bin/sh\necho chrome\n");
            TestHelpers.Chmod(chromeExe, 0x1ED);
            var chromeSymlink = Path.Combine(binDir, "google-chrome-stable");
            File.CreateSymbolicLink(chromeSymlink, chromeExe);

            File.WriteAllText(Path.Combine(appsDir, "chrome-cifhbcnohmdccbgoicgdjpfamggdegmo-Default.desktop"), $"""
                [Desktop Entry]
                Version=1.0
                Name=Microsoft Teams
                Exec={chromeExe} --profile-directory=Default --app-id=cifhbcnohmdccbgoicgdjpfamggdegmo
                Icon=chrome-cifhbcnohmdccbgoicgdjpfamggdegmo-Default
                StartupWMClass=crx_cifhbcnohmdccbgoicgdjpfamggdegmo
                Type=Application
                """);

            File.WriteAllText(Path.Combine(appsDir, "a-edge-app.desktop"), $"""
                [Desktop Entry]
                Name=Web App
                Exec={chromeExe} --app=https://example.com
                Type=Application
                """);

            var chromeDesktop = Path.Combine(appsDir, "google-chrome.desktop");
            File.WriteAllText(chromeDesktop, $"""
                [Desktop Entry]
                Name=Google Chrome
                Exec={chromeSymlink} %U
                Icon=google-chrome
                Type=Application
                """);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, binDir);
            var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
            var symlinkMgr = new SymlinkManager(installer.Runner);

            Assert.Equal(chromeDesktop, desktopMgr.FindExistingLauncherFor(chromeDir, "chrome"));
            var rec = installer.AdoptExisting(chromeDir, desktopMgr, symlinkMgr);
            Assert.Equal("Google Chrome", rec.DisplayName);
            Assert.Equal(chromeDesktop, rec.DesktopFilePath);
            Assert.Equal("google-chrome", rec.IconPath);

            File.Delete(chromeSymlink);
            File.WriteAllText(chromeSymlink, $"#!/bin/sh\nexec {chromeExe} \"$@\"\n");
            TestHelpers.Chmod(chromeSymlink, 0x1ED);
            Assert.Equal(chromeDesktop, desktopMgr.FindExistingLauncherFor(chromeDir, "chrome"));

            var localesDir = Path.Combine(chromeDir, "locales");
            Directory.CreateDirectory(localesDir);
            for (var i = 0; i < 200; i++)
            {
                File.WriteAllText(Path.Combine(localesDir, $"lang_{i}.pak"), "x");
            }

            var logo = Path.Combine(chromeDir, "product_logo_256.png");
            File.WriteAllText(logo, "png");
            Assert.Contains(logo, desktopMgr.FindIcons(chromeDir, "chrome", maxDepth: 3, maxEntries: 100));
        });
    }

    [Fact]
    public void SkipsUnreadableDirectoriesWithoutCrashingDuringDiscovery()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var dataDir = Path.Combine(dir, "data");
            var containerdDir = Path.Combine(optRoot, "containerd");
            var containerdBin = Path.Combine(containerdDir, "bin");
            var lockedDir = Path.Combine(optRoot, "locked-root-app");
            foreach (var d in new[] { containerdBin, lockedDir, binDir, dataDir })
            {
                Directory.CreateDirectory(d);
            }

            var topExe = Path.Combine(containerdDir, "top-tool");
            File.WriteAllText(topExe, "#!/bin/sh\n");
            TestHelpers.Chmod(topExe, 0x1ED);

            TestHelpers.Chmod(containerdBin, 0);
            TestHelpers.Chmod(lockedDir, 0);
            try
            {
                var runner = new PrivilegedRunner(optRoot, binDir);
                var symlinkMgr = new SymlinkManager(runner);
                Assert.Equal(["top-tool"], symlinkMgr.DiscoverExecutables(containerdDir).Select(c => c.Name).ToList());
                Assert.Empty(symlinkMgr.DiscoverExecutables(lockedDir));

                var store = new StateStore(dataDir, migrateLegacy: false);
                var installer = new Installer(store, optRoot, binDir);
                var names = installer.DiscoverUnmanagedFolders().Select(f => f.FolderName).ToList();
                Assert.Contains("containerd", names);
                Assert.DoesNotContain("locked-root-app", names);
            }
            finally
            {
                TestHelpers.Chmod(containerdBin, 0x1ED);
                TestHelpers.Chmod(lockedDir, 0x1ED);
            }
        });
    }

    [Fact]
    public void ResolvesLaunchCommandsAndFallsBackToDiscoveredExecutables()
    {
        Assert.Equal(
            ["/opt/my app/bin/run", "--flag", "a b", "%foo"],
            AppLauncher.ParseExecArgv("\"/opt/my app/bin/run\" --flag \"a b\" %U %%foo"));

        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var dataDir = Path.Combine(dir, "data");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            var appDir = Path.Combine(optRoot, "launch-demo");
            foreach (var d in new[] { Path.Combine(appDir, "bin"), binDir, dataDir, appsDir, iconsDir })
            {
                Directory.CreateDirectory(d);
            }

            var exe = Path.Combine(appDir, "bin", "launch-demo");
            File.WriteAllText(exe, "#!/bin/sh\necho hi\n");
            TestHelpers.Chmod(exe, 0x1ED);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, binDir);
            var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
            var symlinkMgr = new SymlinkManager(installer.Runner);

            var rec = installer.AdoptExisting(appDir, desktopMgr, symlinkMgr);
            var cmd = AppLauncher.ResolveLaunchCommand(rec, desktopMgr, symlinkMgr)!;
            Assert.Equal([exe], cmd.Argv);
            Assert.Equal(appDir, cmd.WorkingDir);
            Assert.False(cmd.Terminal);

            var desktopPath = Path.Combine(appsDir, "archive-installer-launch-demo.desktop");
            File.WriteAllText(desktopPath, $"""
                [Desktop Entry]
                Type=Application
                Name=Launch Demo
                Path={appDir}
                Exec=./bin/launch-demo --start %U
                Terminal=true
                """);
            var rec2 = store.UpdateIntegration(rec.FolderName, desktopFilePath: desktopPath, updateDesktop: true)!;
            var cmd2 = AppLauncher.ResolveLaunchCommand(rec2, desktopMgr, symlinkMgr)!;
            Assert.Equal([exe, "--start"], cmd2.Argv);
            Assert.Equal(appDir, cmd2.WorkingDir);
            Assert.True(cmd2.Terminal);
        });
    }

    [Fact]
    public void FiltersOutNonRunnablePlusXFilesAndEmitsPathOnLaunchers()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var appsDir = Path.Combine(dir, "applications");
            var iconsDir = Path.Combine(dir, "icons");
            var appDir = Path.Combine(optRoot, "blockstein");
            foreach (var d in new[] { appDir, binDir, appsDir, iconsDir })
            {
                Directory.CreateDirectory(d);
            }

            var elfExe = Path.Combine(appDir, "blockstein_linux");
            File.WriteAllBytes(elfExe, [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0]);
            TestHelpers.Chmod(elfExe, 0x1ED);

            var noise = new Dictionary<string, string>
            {
                ["blockstein.dll~"] = "old backup stub\n",
                ["blockstein.dll"] = "MZdummy\n",
                ["einstellungen.konfig"] = "vollbild=0\n",
                ["stg.konfig"] = "keys=wasd\n",
                ["liesmich.txt"] = "readme\n",
                ["unknown_no_ext"] = "plain text without shebang\n",
            };
            foreach (var (fname, content) in noise)
            {
                var p = Path.Combine(appDir, fname);
                File.WriteAllText(p, content);
                TestHelpers.Chmod(p, 0x1ED);
            }

            var runner = new PrivilegedRunner(optRoot, binDir);
            var sm = new SymlinkManager(runner);
            Assert.Equal(["blockstein_linux"], sm.DiscoverExecutables(appDir).Select(c => c.Name).ToList());

            var dm = new DesktopEntryManager(appsDir, iconsDir);
            var cfg = new DesktopEntryConfig("Blockstein", elfExe, null, ["Game"]);
            var desktop = dm.CreateDesktopEntry("blockstein", appDir, cfg);
            var text = File.ReadAllText(desktop);
            Assert.Contains($"Exec={elfExe}", text, StringComparison.Ordinal);
            Assert.Contains($"Path={appDir}", text, StringComparison.Ordinal);

            var srcDesktop = Path.Combine(appDir, "included.desktop");
            File.WriteAllText(srcDesktop, "[Desktop Entry]\nType=Application\nName=Blockstein\nExec=blockstein_linux\n");
            var installedDesktop = dm.InstallIncludedDesktop("blockstein-inc", appDir, srcDesktop, fallbackExec: elfExe);
            Assert.Contains($"Path={appDir}", File.ReadAllText(installedDesktop), StringComparison.Ordinal);
        });
    }
}
