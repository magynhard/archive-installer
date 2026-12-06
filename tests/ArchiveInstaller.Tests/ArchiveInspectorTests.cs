using ArchiveInstaller.Core;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class ArchiveInspectorTests
{
    [Fact]
    public void InspectsSingleRootTarGzAndDetectsDesktopExecutablesAndIcons()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var src = Path.Combine(dir, "src");
            var root = Path.Combine(src, "mytool-2.5.0-linux-x86_64");
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            Directory.CreateDirectory(Path.Combine(root, "share", "icons"));

            var binFile = Path.Combine(root, "bin", "mytool");
            File.WriteAllText(binFile, "#!/bin/sh\necho hello\n");
            TestHelpers.Chmod(binFile, 0x1ED);

            File.WriteAllText(Path.Combine(root, "mytool.desktop"), "[Desktop Entry]\nName=My Tool\nExec=bin/mytool\nIcon=mytool\n");
            File.WriteAllText(Path.Combine(root, "share", "icons", "mytool.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");

            var archive = TestHelpers.CreateTarArchive(Path.Combine(dir, "mytool-2.5.0-linux-x86_64.tar.gz"), src, "gz");
            var info = ArchiveInspector.Inspect(archive);

            Assert.Equal("mytool-2.5.0-linux-x86_64", info.SingleRootDir);
            Assert.Equal("mytool", info.NormalizedName);
            Assert.Equal("2.5.0", info.DetectedVersion);
            Assert.Equal("TAR.GZ", info.FormatLabel);
            Assert.Equal(["mytool.desktop"], info.DesktopFiles);
            Assert.Equal(["bin/mytool"], info.ExecutableCandidates);
            Assert.Equal(["share/icons/mytool.svg"], info.IconCandidates);
        });
    }

    [Fact]
    public void InspectsFlatTarXzArchiveWithoutSingleRoot()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var src = Path.Combine(dir, "flat");
            Directory.CreateDirectory(src);
            var binFile = Path.Combine(src, "fastcli");
            File.WriteAllText(binFile, "#!/bin/sh\necho ok\n");
            TestHelpers.Chmod(binFile, 0x1ED);
            File.WriteAllText(Path.Combine(src, "README.txt"), "Docs");

            var archive = TestHelpers.CreateTarArchive(Path.Combine(dir, "fastcli-v1.0.4-amd64.tar.xz"), src, "xz");
            var info = ArchiveInspector.Inspect(archive);

            Assert.Null(info.SingleRootDir);
            Assert.Equal("fastcli", info.NormalizedName);
            Assert.Equal("1.0.4", info.DetectedVersion);
            Assert.Equal("TAR.XZ", info.FormatLabel);
            Assert.Equal(["fastcli"], info.ExecutableCandidates);
        });
    }

    [Fact]
    public void RejectsPathTraversalEntriesDuringSafetyValidation()
    {
        List<ArchiveEntry> entries = [new("../etc/passwd", 10, false, false, false, null)];
        Assert.Throws<UnsafeArchiveError>(() => ArchiveInspector.ValidateSafety(entries));
    }

    [Fact]
    public void RejectsSymlinksEscapingTargetDirectory()
    {
        List<ArchiveEntry> entries = [new("app/link", 0, false, false, true, "../../etc/shadow")];
        Assert.Throws<UnsafeArchiveError>(() => ArchiveInspector.ValidateSafety(entries));
    }
}
