using System.Text.Json;
using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class CliTests
{
    private static (int? Code, string Stdout, string Stderr) RunCliIn(
        string dir,
        string[] args,
        string stdinData = "",
        bool interactive = false,
        Func<string, bool>? toolChecker = null,
        Action<InstalledAppRecord>? appLauncher = null,
        Func<UpdateCheckResult>? updateChecker = null,
        Func<UpdateReleaseInfo, string, Action<UpdateProgress>, string>? updateInstaller = null)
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

        var store = new StateStore(dataDir, migrateLegacy: false);
        var installer = new Installer(store, optRoot, binDir);
        var desktopMgr = new DesktopEntryManager(appsDir, iconsDir);
        var symlinkMgr = new SymlinkManager(installer.Runner);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var stdin = new StringReader(stdinData);

        var code = Cli.RunIfCli(
            args,
            stdout: stdout,
            stderr: stderr,
            stdin: stdin,
            store: store,
            installer: installer,
            desktopManager: desktopMgr,
            symlinkManager: symlinkMgr,
            interactive: interactive,
            toolChecker: toolChecker,
            appLauncher: appLauncher,
            updateChecker: updateChecker,
            updateInstaller: updateInstaller);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void DistinguishesGuiInvocationsFromCliInvocations()
    {
        Assert.False(Cli.IsCliInvocation([]));
        Assert.False(Cli.IsCliInvocation(["/tmp/app-1.0.tar.gz"]));
        Assert.False(Cli.IsCliInvocation(["--gapplication-service"]));
        Assert.False(Cli.IsCliInvocation(["--display=:0"]));

        Assert.True(Cli.IsCliInvocation(["--version"]));
        Assert.True(Cli.IsCliInvocation(["-v"]));
        Assert.True(Cli.IsCliInvocation(["--help"]));
        Assert.True(Cli.IsCliInvocation(["--list"]));
        Assert.True(Cli.IsCliInvocation(["list"]));
        Assert.True(Cli.IsCliInvocation(["install", "foo.tar.gz"]));
        Assert.True(Cli.IsCliInvocation(["--unknown-flag"]));
    }

    [Fact]
    public void PrintsVersionAndHelpMessages()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var (code, stdout, err) = RunCliIn(dir, ["--version"]);
            Assert.Equal(0, code);
            Assert.Equal($"{VersionInfo.AppName} {VersionInfo.Version}", stdout.Trim());
            Assert.Empty(err);

            (code, stdout, _) = RunCliIn(dir, ["-v"]);
            Assert.Equal(0, code);
            Assert.Contains(VersionInfo.Version, stdout, StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["--help"]);
            Assert.Equal(0, code);
            Assert.Contains("install <archive>", stdout, StringComparison.Ordinal);
            Assert.Contains("uninstall <name>", stdout, StringComparison.Ordinal);
            Assert.Contains("--list", stdout, StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["help", "install"]);
            Assert.Equal(0, code);
            Assert.Contains("--dry-run", stdout, StringComparison.Ordinal);

            (code, _, err) = RunCliIn(dir, ["--bogus"]);
            Assert.Equal(2, code);
            Assert.Contains("Unknown option or command", err, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void SupportsFullCliLifecycle()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var appsDir = Path.Combine(dir, "applications");

            var srcV1 = Path.Combine(dir, "src-v1");
            Directory.CreateDirectory(Path.Combine(srcV1, "demo-1.0.0-linux-x86_64", "bin"));
            var exe1 = Path.Combine(srcV1, "demo-1.0.0-linux-x86_64", "bin", "demo-cli");
            File.WriteAllText(exe1, "#!/bin/sh\necho v1\n");
            TestHelpers.Chmod(exe1, 0x1ED);
            var arcV1 = TestHelpers.CreateTarArchive(Path.Combine(dir, "demo-1.0.0-linux-x86_64.tar.gz"), srcV1);

            var srcV2 = Path.Combine(dir, "src-v2");
            Directory.CreateDirectory(Path.Combine(srcV2, "demo-2.0.0-linux-x86_64", "bin"));
            var exe2 = Path.Combine(srcV2, "demo-2.0.0-linux-x86_64", "bin", "demo-cli");
            File.WriteAllText(exe2, "#!/bin/sh\necho v2\n");
            TestHelpers.Chmod(exe2, 0x1ED);
            var arcV2 = TestHelpers.CreateTarArchive(Path.Combine(dir, "demo-2.0.0-linux-x86_64.tar.gz"), srcV2);

            var (code, stdout, err) = RunCliIn(dir, ["--list"]);
            Assert.Equal(0, code);
            Assert.Contains("No installed programs tracked", stdout, StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["install", arcV1, "--dry-run"]);
            Assert.Equal(0, code);
            Assert.Contains("Dry run complete", stdout, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(optRoot, "demo")));

            (code, stdout, err) = RunCliIn(dir, ["install", arcV1, "--desktop", "--link-all"]);
            Assert.Empty(err);
            Assert.Equal(0, code);
            Assert.Contains("Installed Demo", stdout, StringComparison.Ordinal);
            Assert.Contains("Desktop launcher installed", stdout, StringComparison.Ordinal);
            Assert.Contains("CLI symlinks linked", stdout, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(appsDir, "archive-installer-demo.desktop")));
            Assert.True(UnixFs.IsSymlink(Path.Combine(binDir, "demo-cli")));

            (code, stdout, _) = RunCliIn(dir, ["--list"]);
            Assert.Equal(0, code);
            Assert.Contains("demo", stdout, StringComparison.Ordinal);
            Assert.Contains("v1.0.0", stdout, StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["list", "--json"]);
            Assert.Equal(0, code);
            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.Equal(1, doc.RootElement.GetArrayLength());
                Assert.Equal("demo", doc.RootElement[0].GetProperty("folder_name").GetString());
            }

            (code, stdout, _) = RunCliIn(dir, ["install", arcV2, "--desktop"]);
            Assert.Equal(0, code);
            Assert.Contains("Updated Demo", stdout, StringComparison.Ordinal);
            Assert.Contains("Backup created:", stdout, StringComparison.Ordinal);
            Assert.Contains("Preserved existing launcher", stdout, StringComparison.Ordinal);
            Assert.Contains("v2", File.ReadAllText(Path.Combine(optRoot, "demo", "bin", "demo-cli")), StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["info", "demo"]);
            Assert.Equal(0, code);
            Assert.Contains("v2.0.0", stdout, StringComparison.Ordinal);
            Assert.Contains("demo-cli", stdout, StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["info", "demo", "--json"]);
            Assert.Equal(0, code);
            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.Equal("2.0.0", doc.RootElement.GetProperty("current_version").GetString());
            }

            (code, stdout, _) = RunCliIn(dir, ["backups", "demo"]);
            Assert.Equal(0, code);
            Assert.Contains("demo.bak.", stdout, StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["rollback", "demo"]);
            Assert.Equal(0, code);
            Assert.Contains("Restored", stdout, StringComparison.Ordinal);
            Assert.Contains("v1", File.ReadAllText(Path.Combine(optRoot, "demo", "bin", "demo-cli")), StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["cleanup-backups"]);
            Assert.Equal(0, code);
            Assert.Contains("No backups older than 7 days", stdout, StringComparison.Ordinal);

            var manualDir = Path.Combine(optRoot, "manual-app");
            Directory.CreateDirectory(Path.Combine(manualDir, "bin"));
            var manualExe = Path.Combine(manualDir, "bin", "manual-tool");
            File.WriteAllText(manualExe, "#!/bin/sh\necho manual\n");
            TestHelpers.Chmod(manualExe, 0x1ED);

            (code, stdout, err) = RunCliIn(dir, ["add", manualDir, "--desktop", "--link", "manual-tool"]);
            Assert.Empty(err);
            Assert.Equal(0, code);
            Assert.Contains("Added Manual App", stdout, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(appsDir, "archive-installer-manual-app.desktop")));
            Assert.True(UnixFs.IsSymlink(Path.Combine(binDir, "manual-tool")));

            (code, stdout, _) = RunCliIn(dir, ["remove", "manual-app"]);
            Assert.Equal(0, code);
            Assert.Contains("Removed Manual App from Installed Programs", stdout, StringComparison.Ordinal);
            Assert.True(Directory.Exists(manualDir));
            Assert.True(File.Exists(Path.Combine(appsDir, "archive-installer-manual-app.desktop")));
            Assert.True(UnixFs.IsSymlink(Path.Combine(binDir, "manual-tool")));

            var extDir = Path.Combine(dir, "external-app");
            Directory.CreateDirectory(Path.Combine(extDir, "bin"));
            var extExe = Path.Combine(extDir, "bin", "ext-tool");
            File.WriteAllText(extExe, "#!/bin/sh\necho ext\n");
            TestHelpers.Chmod(extExe, 0x1ED);

            (code, stdout, _) = RunCliIn(dir, ["add", extDir, "--desktop"]);
            Assert.Equal(0, code);
            Assert.Contains("Added External App", stdout, StringComparison.Ordinal);

            (code, _, err) = RunCliIn(dir, ["uninstall", "external-app", "--yes"]);
            Assert.Equal(1, code);
            Assert.Contains("located outside", err, StringComparison.Ordinal);

            (code, _, _) = RunCliIn(dir, ["remove", "external-app"]);
            Assert.Equal(0, code);
            Assert.True(Directory.Exists(extDir));

            (code, _, err) = RunCliIn(dir, ["uninstall", "demo"]);
            Assert.Equal(2, code);
            Assert.Contains("--yes", err, StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["uninstall", "demo"], stdinData: "n\n", interactive: true);
            Assert.Equal(1, code);
            Assert.Contains("Cancelled", stdout, StringComparison.Ordinal);
            Assert.True(Directory.Exists(Path.Combine(optRoot, "demo")));

            (code, stdout, _) = RunCliIn(dir, ["uninstall", "demo", "--yes"]);
            Assert.Equal(0, code);
            Assert.Contains("Uninstalled Demo", stdout, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(optRoot, "demo")));

            (code, stdout, _) = RunCliIn(dir, ["log", "--action", "removed"]);
            Assert.Equal(0, code);
            Assert.Contains("External App", stdout, StringComparison.Ordinal);

            (code, stdout, _) = RunCliIn(dir, ["log", "--limit", "5", "--json"]);
            Assert.Equal(0, code);
            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.Equal(5, doc.RootElement.GetArrayLength());
            }
        });
    }

    [Fact]
    public void SupportsSourceInspectionToolGatingBuildsDiscoverIntegrateOpenAndManualDelete()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var optRoot = Path.Combine(dir, "opt");
            var binDir = Path.Combine(dir, "bin");
            var appsDir = Path.Combine(dir, "applications");

            var pkgDir = Path.Combine(dir, "pkg", "clitool-1.0.0");
            Directory.CreateDirectory(Path.Combine(pkgDir, "src"));
            File.WriteAllText(Path.Combine(pkgDir, "src", "main.c"), "int main(void) { return 0; }\n");
            File.WriteAllText(Path.Combine(pkgDir, "src", "a.c"), "int a = 1;\n");
            File.WriteAllText(Path.Combine(pkgDir, "src", "a.h"), "extern int a;\n");
            File.WriteAllText(Path.Combine(pkgDir, "README.md"), "# CLI Tool\n");
            File.WriteAllText(Path.Combine(pkgDir, "Makefile"), string.Join('\n',
            [
                "PREFIX ?= /usr/local",
                "all:",
                "\tprintf '#!/bin/sh\\necho clitool\\n' > clitool",
                "\tchmod +x clitool",
                "install: all",
                "\tmkdir -p \"$(DESTDIR)$(PREFIX)/bin\"",
                "\tcp clitool \"$(DESTDIR)$(PREFIX)/bin/clitool\"",
                "\tchmod +x \"$(DESTDIR)$(PREFIX)/bin/clitool\"",
            ]) + "\n");
            var srcArc = TestHelpers.CreateTarArchive(Path.Combine(dir, "clitool-1.0.0.tar.gz"), Path.Combine(dir, "pkg"));

            var (code, stdout, err) = RunCliIn(dir, ["inspect", srcArc, "--json"], toolChecker: c => c == "make");
            Assert.Empty(err);
            Assert.Equal(0, code);
            using (var doc = JsonDocument.Parse(stdout))
            {
                var sp = doc.RootElement.GetProperty("source_project");
                Assert.Equal("Make", sp.GetProperty("build_system").GetString());
                Assert.False(sp.GetProperty("tools_all_available").GetBoolean());
                Assert.Contains("C/C++ Compiler (g++ / clang++)", sp.GetProperty("missing_tools").EnumerateArray().Select(e => e.GetString()!));
            }

            (code, _, err) = RunCliIn(dir, ["install", srcArc], toolChecker: _ => false);
            Assert.Equal(1, code);
            Assert.Contains("Required build tools are missing", err, StringComparison.Ordinal);
            Assert.Contains("GNU Make (make)", err, StringComparison.Ordinal);

            (code, stdout, err) = RunCliIn(dir, ["install", srcArc, "--build"], toolChecker: _ => true);
            Assert.Empty(err);
            Assert.Equal(0, code);
            Assert.Contains("Installed Clitool", stdout, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(optRoot, "clitool", "bin", "clitool")));

            (code, stdout, err) = RunCliIn(dir, ["integrate", "clitool", "--desktop", "--link-all"]);
            Assert.Empty(err);
            Assert.Equal(0, code);
            Assert.Contains("Desktop launcher installed", stdout, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(appsDir, "archive-installer-clitool.desktop")));
            Assert.True(UnixFs.IsSymlink(Path.Combine(binDir, "clitool")));

            var launched = new List<string>();
            (code, _, err) = RunCliIn(dir, ["open", "clitool"], appLauncher: r => launched.Add(r.FolderName));
            Assert.Empty(err);
            Assert.Equal(0, code);
            Assert.Equal(["clitool"], launched);

            (code, _, _) = RunCliIn(dir, ["integrate", "clitool", "--unlink-all"]);
            Assert.Equal(0, code);
            Assert.False(UnixFs.IsSymlink(Path.Combine(binDir, "clitool")));

            var failPkg = Path.Combine(dir, "failpkg", "failtool-1.0");
            Directory.CreateDirectory(Path.Combine(failPkg, "src"));
            File.WriteAllText(Path.Combine(failPkg, "src", "main.cpp"), "#include <SDL2/SDL.h>\n");
            File.WriteAllText(Path.Combine(failPkg, "src", "a.cpp"), "int x;\n");
            File.WriteAllText(Path.Combine(failPkg, "src", "a.h"), "extern int x;\n");
            File.WriteAllText(Path.Combine(failPkg, "Makefile"),
                "all:\n\t@echo 'src/main.cpp:1:10: fatal error: SDL2/SDL.h: No such file or directory' >&2\n\t@exit 2\n");
            var failArc = TestHelpers.CreateTarArchive(Path.Combine(dir, "failtool-1.0.tar.gz"), Path.Combine(dir, "failpkg"));

            (code, stdout, err) = RunCliIn(dir, ["install", failArc, "--keep-on-fail"], toolChecker: _ => true);
            Assert.Equal(1, code);
            Assert.Contains("Missing development header: SDL2/SDL.h", err, StringComparison.Ordinal);
            Assert.Contains("Kept unpacked source directory", stdout, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(optRoot, "failtool", "Makefile")));

            var nestedApp = Path.Combine(optRoot, "vendor", "nested-cli");
            Directory.CreateDirectory(Path.Combine(nestedApp, "bin"));
            var exe = Path.Combine(nestedApp, "bin", "nested-cli");
            File.WriteAllText(exe, "#!/bin/sh\necho nested\n");
            TestHelpers.Chmod(exe, 0x1ED);

            (code, stdout, err) = RunCliIn(dir, ["discover", "--json"]);
            Assert.Empty(err);
            Assert.Equal(0, code);
            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.Contains(doc.RootElement.EnumerateArray(), e => e.GetProperty("folder_name").GetString() == "nested-cli");
            }

            (code, _, _) = RunCliIn(dir, ["add", nestedApp]);
            Assert.Equal(0, code);

            (code, stdout, err) = RunCliIn(dir, ["uninstall", "nested-cli", "--allow-manual", "--yes"]);
            Assert.Empty(err);
            Assert.Equal(0, code);
            Assert.Contains("Deleted Nested Cli", stdout, StringComparison.Ordinal);
            Assert.False(Directory.Exists(nestedApp));

            var nodePkg = Path.Combine(dir, "nodepkg", "insomnia-core-1.0.0");
            Directory.CreateDirectory(Path.Combine(nodePkg, "packages", "app"));
            File.WriteAllText(Path.Combine(nodePkg, "package.json"), """{"name":"insomnia","private":true}""");
            File.WriteAllText(Path.Combine(nodePkg, "DEVELOPMENT.md"), "Run npm ci\n");
            File.WriteAllText(Path.Combine(nodePkg, "packages", "app", "a.ts"), "export const a = 1;\n");
            File.WriteAllText(Path.Combine(nodePkg, "packages", "app", "b.ts"), "export const b = 2;\n");
            File.WriteAllText(Path.Combine(nodePkg, "packages", "app", "c.ts"), "export const c = 3;\n");
            var nodeZip = TestHelpers.CreateZipArchive(Path.Combine(dir, "insomnia-core-1.0.0.zip"), Path.Combine(dir, "nodepkg"));

            (code, stdout, err) = RunCliIn(dir, ["inspect", nodeZip, "--json"]);
            Assert.Empty(err);
            Assert.Equal(0, code);
            using (var doc = JsonDocument.Parse(stdout))
            {
                var sp = doc.RootElement.GetProperty("source_project");
                Assert.Equal("Node.js / npm", sp.GetProperty("build_system").GetString());
                Assert.False(sp.GetProperty("auto_build_supported").GetBoolean());
            }

            (code, _, err) = RunCliIn(dir, ["install", nodeZip]);
            Assert.Equal(1, code);
            Assert.Contains("no automatic build recipe", err, StringComparison.Ordinal);

            (code, stdout, err) = RunCliIn(dir, ["install", nodeZip, "--no-build"]);
            Assert.Empty(err);
            Assert.Equal(0, code);
            Assert.Contains("Installed Insomnia Core", stdout, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void SupportsNonInteractiveCheckUpdateAndSelfUpdate()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var fakeAppImage = Path.Combine(dir, "Archive_Installer-0.5.0-x86_64.AppImage");
            File.WriteAllText(fakeAppImage, "old-appimage");

            var rel = new UpdateReleaseInfo(
                Version: "0.5.1",
                TagName: "0.5.1",
                ReleaseUrl: "https://github.com/magynhard/archive-installer/releases/tag/0.5.1",
                Notes: "- New in-app updater",
                AssetName: "Archive_Installer-0.5.1-x86_64.AppImage",
                AssetUrl: "https://github.com/magynhard/archive-installer/releases/download/0.5.1/Archive_Installer-0.5.1-x86_64.AppImage",
                Sha256Url: "https://github.com/magynhard/archive-installer/releases/download/0.5.1/Archive_Installer-0.5.1-x86_64.AppImage.sha256",
                AssetSize: 12_345);

            var appImageResult = new UpdateCheckResult("0.5.0", true, rel, RuntimeKind.AppImage, fakeAppImage);

            var (code, stdout, err) = RunCliIn(dir, ["check-update", "--json"], updateChecker: () => appImageResult);
            Assert.Empty(err);
            Assert.Equal(0, code);
            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.True(doc.RootElement.GetProperty("update_available").GetBoolean());
                Assert.Equal("0.5.1", doc.RootElement.GetProperty("latest_version").GetString());
                Assert.True(doc.RootElement.GetProperty("can_self_update").GetBoolean());
            }

            (code, _, err) = RunCliIn(dir, ["self-update"], updateChecker: () => appImageResult);
            Assert.Equal(2, code);
            Assert.Contains("--yes", err, StringComparison.Ordinal);

            var installedCalled = false;
            (code, stdout, err) = RunCliIn(
                dir,
                ["self-update", "--yes", "--json"],
                updateChecker: () => appImageResult,
                updateInstaller: (_, target, _) =>
                {
                    installedCalled = true;
                    File.WriteAllText(target, "new-appimage");
                    return target;
                });
            Assert.Empty(err);
            Assert.Equal(0, code);
            Assert.True(installedCalled);
            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.True(doc.RootElement.GetProperty("updated").GetBoolean());
            }

            Assert.Equal("new-appimage", File.ReadAllText(fakeAppImage));

            var nativeResult = new UpdateCheckResult("0.5.0", true, rel, RuntimeKind.Native, null);
            (code, _, err) = RunCliIn(dir, ["self-update", "--yes"], updateChecker: () => nativeResult);
            Assert.Equal(1, code);
            Assert.Contains("only available for AppImage", err, StringComparison.Ordinal);
        });
    }
}
