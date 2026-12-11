using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Subprocess;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class DebianPackageTests
{
    [Fact]
    public void ImportsStandalonePayloadAndLauncherWithoutSystemFiles()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var source = Path.Combine(dir, "source");
            var app = Directory.CreateDirectory(Path.Combine(source, "opt", "Demo App")).FullName;
            var desktop = Directory.CreateDirectory(Path.Combine(source, "usr/share/applications")).FullName;
            File.WriteAllText(Path.Combine(desktop, "demo.desktop"), "[Desktop Entry]\nName=Demo\nExec=\"/opt/Demo App/demo\" %U\n");
            File.WriteAllText(Path.Combine(app, "demo"), "#!/bin/sh\n");
            TestHelpers.Chmod(Path.Combine(app, "demo"), 0x1ED);
            File.CreateSymbolicLink(Path.Combine(app, "alias"), "demo");
            var package = CreatePackage(dir, source);
            var info = ArchiveInspector.Inspect(package);
            Assert.Equal("DEB", info.FormatLabel);
            Assert.Equal("demo-app", info.NormalizedName);
            Assert.Null(info.SourceProject);
            Assert.Contains("demo", info.ExecutableCandidates);
            var launcher = Assert.Single(info.DesktopFiles);
            var opt = Directory.CreateDirectory(Path.Combine(dir, "target")).FullName;
            var installer = new Installer(new StateStore(Path.Combine(dir, "state"), migrateLegacy: false),
                opt, Path.Combine(dir, "bin"));
            var installed = installer.Install(info, "custom-demo");
            Assert.True(File.Exists(Path.Combine(installed.TargetPath, launcher)));
            var integration = new DesktopEntryManager(Path.Combine(dir, "applications"), Path.Combine(dir, "icons"));
            var entry = integration.InstallIncludedDesktop("custom-demo", installed.TargetPath, Path.Combine(installed.TargetPath, launcher));
            Assert.Contains($"Exec={installed.TargetPath}/demo %U", File.ReadAllText(entry));
            Assert.Equal("demo", new FileInfo(Path.Combine(installed.TargetPath, "alias")).LinkTarget);
            Assert.False(Directory.Exists(Path.Combine(installed.TargetPath, "usr")));

            File.CreateSymbolicLink(Path.Combine(app, "outside"), "../outside");
            CreatePackage(dir, source);
            Assert.Contains("symlink", Assert.Throws<ArchiveError>(() => ArchiveInspector.Inspect(package)).Message);
            File.Delete(Path.Combine(app, "outside"));

            var system = Directory.CreateDirectory(Path.Combine(source, "etc")).FullName;
            File.WriteAllText(Path.Combine(system, "demo.conf"), "test");
            CreatePackage(dir, source);
            Assert.Contains("etc/demo.conf", Assert.Throws<ArchiveError>(() => installer.Install(info, "custom-demo")).Message);
            Assert.Empty(installer.ListBackups());
            Assert.True(File.Exists(Path.Combine(installed.TargetPath, "demo")));
        });
    }

    [Theory]
    [InlineData("usr", "../lib/demo/actual-launcher")]
    [InlineData("usr/local", "../../lib/demo/actual-launcher")]
    public void RelocatesPrivateLibraryLauncherOnlyWithExplicitProfileConsent(string prefix, string target)
    {
        TestHelpers.WithTempDir(dir =>
        {
            var source = Path.Combine(dir, "source");
            string DirectoryInPackage(string relative) => Directory.CreateDirectory(Path.Combine(source, relative)).FullName;
            var program = Path.Combine(DirectoryInPackage("usr/lib/demo"), "actual-launcher");
            File.WriteAllText(program, "#!/bin/sh\n");
            TestHelpers.Chmod(program, 0x1ED);
            var alias = Path.Combine(DirectoryInPackage($"{prefix}/bin"), "demo");
            File.CreateSymbolicLink(alias, target);
            File.WriteAllText(Path.Combine(DirectoryInPackage($"{prefix}/share/applications"), "demo.desktop"),
                "[Desktop Entry]\nName=Demo\nExec=demo %U\nIcon=demo\n");
            File.WriteAllText(Path.Combine(DirectoryInPackage($"{prefix}/share/pixmaps"), "demo.svg"), "<svg/>");
            File.WriteAllText(Path.Combine(DirectoryInPackage("etc/apparmor.d"), "demo"), "profile");
            File.WriteAllText(Path.Combine(DirectoryInPackage("usr/share/swcatalog/xml"), "demo.xml"), "<component/>");
            var package = CreatePackage(dir, source);
            var info = ArchiveInspector.Inspect(package);
            Assert.Equal("/etc/apparmor.d/demo", info.OmittedAppArmorProfile);
            var opt = Directory.CreateDirectory(Path.Combine(dir, "opt")).FullName;
            var installer = new Installer(new StateStore(Path.Combine(dir, "state"), migrateLegacy: false), opt, Path.Combine(dir, "bin"));
            Assert.Throws<ArchiveError>(() => installer.Install(info, "custom-name"));
            Assert.Empty(Directory.GetFileSystemEntries(opt));
            var result = installer.Install(info, "custom-name", skipAppArmorProfile: true);
            var desktops = new DesktopEntryManager(Path.Combine(dir, "applications"), Path.Combine(dir, "icons"));
            var included = Assert.Single(desktops.FindIncludedDesktopFiles(result.TargetPath));
            var installed = desktops.InstallIncludedDesktop("custom-name", result.TargetPath, included.SourcePath);
            Assert.Contains($"Exec={result.TargetPath}/actual-launcher %U", File.ReadAllText(installed));
            Assert.Contains($"Icon={result.TargetPath}/debian-integration/pixmaps/demo.svg", File.ReadAllText(installed));
            Assert.False(Directory.Exists(Path.Combine(result.TargetPath, "etc")));
            File.Delete(alias);
            File.CreateSymbolicLink(alias, "/usr/bin/unrelated");
            CreatePackage(dir, source);
            Assert.Throws<ArchiveError>(() => ArchiveInspector.Inspect(package));
            File.Delete(alias);
            File.Copy(program, alias);
            CreatePackage(dir, source);
            var error = Assert.Throws<ArchiveError>(() => ArchiveInspector.Inspect(package));
            Assert.Contains($"shared /{prefix} prefix (/{prefix}/bin/demo)", error.Message);
        });
    }

    [Fact]
    public void OmitsMimeDefinitionsAndRequiresConsentForBundleProfile()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var source = Path.Combine(dir, "source");
            var app = Directory.CreateDirectory(Path.Combine(source, "opt", "Notebook")).FullName;
            var resources = Directory.CreateDirectory(Path.Combine(app, "resources")).FullName;
            File.WriteAllText(Path.Combine(resources, "apparmor-profile"), "test profile");
            var program = Path.Combine(app, "notebook");
            File.WriteAllText(program, "#!/bin/sh\n");
            TestHelpers.Chmod(program, 0x1ED);
            var mime = Directory.CreateDirectory(Path.Combine(source, "usr/share/mime/packages")).FullName;
            File.WriteAllText(Path.Combine(mime, "notebook.xml"), "<mime-info/>");
            var icons = Directory.CreateDirectory(Path.Combine(source, "usr/share/icons/hicolor/scalable/apps")).FullName;
            File.WriteAllText(Path.Combine(icons, "notebook.svg"), "<svg/>");
            var desktop = Directory.CreateDirectory(Path.Combine(source, "usr/share/applications")).FullName;
            File.WriteAllText(Path.Combine(desktop, "notebook.desktop"), "[Desktop Entry]\nName=Notebook\nExec=/opt/Notebook/notebook\nIcon=notebook\n");
            var package = CreatePackage(dir, source);
            var info = ArchiveInspector.Inspect(package);
            Assert.Equal("/opt/Notebook/resources/apparmor-profile", info.OmittedAppArmorProfile);
            var opt = Directory.CreateDirectory(Path.Combine(dir, "target")).FullName;
            var installer = new Installer(new StateStore(Path.Combine(dir, "state"), migrateLegacy: false), opt, Path.Combine(dir, "bin"));
            Assert.Throws<ArchiveError>(() => installer.Install(info, "notebook"));
            var result = installer.Install(info, "notebook", skipAppArmorProfile: true);
            Assert.True(File.Exists(Path.Combine(result.TargetPath, "notebook")));
            var manager = new DesktopEntryManager(Path.Combine(dir, "applications"), Path.Combine(dir, "icons"));
            var launcher = manager.InstallIncludedDesktop("notebook", result.TargetPath,
                Assert.Single(manager.FindIncludedDesktopFiles(result.TargetPath)).SourcePath);
            Assert.Contains($"Icon={result.TargetPath}/debian-integration/icons/hicolor/scalable/apps/notebook.svg", File.ReadAllText(launcher));
            Assert.False(File.Exists(Path.Combine(result.TargetPath, "resources/apparmor-profile")));
            Assert.Empty(Directory.GetFiles(result.TargetPath, "*.xml", SearchOption.AllDirectories));
            File.WriteAllText(Path.Combine(mime, "unexpected.conf"), "test");
            CreatePackage(dir, source);
            Assert.Throws<ArchiveError>(() => ArchiveInspector.Inspect(package));
        });
    }

    private static string CreatePackage(string dir, string source)
    {
        File.WriteAllText(Path.Combine(dir, "debian-binary"), "2.0\n");
        var control = Directory.CreateDirectory(Path.Combine(dir, "control")).FullName;
        TestHelpers.CreateTarArchive(Path.Combine(dir, "control.tar.gz"), control);
        TestHelpers.CreateTarArchive(Path.Combine(dir, "data.tar.xz"), source, "xz");
        var package = Path.Combine(dir, "demo_1.2_amd64.deb");
        var result = SubprocessOutput.Run(["ar", "rc", package, "debian-binary", "control.tar.gz", "data.tar.xz"], cwd: dir);
        Assert.True(result.Success, result.Stderr);
        return package;
    }
}
