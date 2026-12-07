using ArchiveInstaller.Core;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class NormalizerTests
{
    [Fact]
    public void RecognizesAllSupportedArchiveFormats()
    {
        string[] supported =
        [
            "app.tar.gz", "app.tgz", "app.tar.xz", "app.txz",
            "app.tar.zst", "app.tzst", "app.tar.bz2", "app.tbz2", "app.tbz", "app.tar", "app.zip",
            "APP-1.0.TAR.GZ", "APP-1.0.ZIP",
        ];

        foreach (var name in supported)
        {
            Assert.True(Normalizer.IsSupportedArchive(name), name);
        }

        Assert.False(Normalizer.IsSupportedArchive("app.rar"));
        Assert.False(Normalizer.IsSupportedArchive("README.md"));
    }

    [Fact]
    public void NormalizesSingleRootFoldersAndStripsVersionAndPlatformTokens()
    {
        var res = Normalizer.Normalize("blender-4.3.2-linux-x64.tar.xz", "blender-4.3.2-linux-x64");
        Assert.Equal("blender", res.FolderName);
        Assert.Equal("Blender", res.DisplayName);
        Assert.Equal("4.3.2", res.DetectedVersion);
    }

    [Fact]
    public void NormalizesFlatArchivesFromFilename()
    {
        var res = Normalizer.Normalize("ripgrep-14.1.1-x86_64-unknown-linux-musl.tar.gz", null);
        Assert.Equal("ripgrep", res.FolderName);
        Assert.Equal("Ripgrep", res.DisplayName);
        Assert.Equal("14.1.1", res.DetectedVersion);
    }

    [Fact]
    public void ExtractsVersionFromArchiveNameWhenRootFolderHasNone()
    {
        var res = Normalizer.Normalize("firefox-132.0.1.tar.bz2", "firefox");
        Assert.Equal("firefox", res.FolderName);
        Assert.Equal("Firefox", res.DisplayName);
        Assert.Equal("132.0.1", res.DetectedVersion);
    }

    [Fact]
    public void HandlesEmbeddedVersionTokensLikeGo1231()
    {
        var res = Normalizer.Normalize("go1.23.1.linux-amd64.tar.gz", "go");
        Assert.Equal("go", res.FolderName);
        Assert.Equal("1.23.1", res.DetectedVersion);
    }

    [Fact]
    public void ValidatesFolderNamesStrictly()
    {
        Assert.True(Normalizer.IsValidFolderName("blender"));
        Assert.True(Normalizer.IsValidFolderName("my-app_2.0"));
        Assert.False(Normalizer.IsValidFolderName(""));
        Assert.False(Normalizer.IsValidFolderName(".."));
        Assert.False(Normalizer.IsValidFolderName(".hidden"));
        Assert.False(Normalizer.IsValidFolderName("foo/bar"));
        Assert.False(Normalizer.IsValidFolderName("app.bak.2026-11-27"));
        Assert.False(Normalizer.IsValidFolderName("app.installing.123"));
    }
}
