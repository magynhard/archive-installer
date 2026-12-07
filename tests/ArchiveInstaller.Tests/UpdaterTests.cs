using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class UpdaterTests
{
    [Fact]
    public void ComparesSemanticVersionsAccurately()
    {
        Assert.True(Updater.IsVersionNewer("0.1.5", "0.1.4"));
        Assert.True(Updater.IsVersionNewer("v0.2.0", "0.1.9"));
        Assert.True(Updater.IsVersionNewer("0.10.0", "0.9.9"));
        Assert.True(Updater.IsVersionNewer("1.0.0", "0.9.9"));
        Assert.False(Updater.IsVersionNewer("0.1.4", "0.1.4"));
        Assert.False(Updater.IsVersionNewer("0.1.3", "0.1.4"));
        Assert.False(Updater.IsVersionNewer("0.1.4-rc1", "0.1.4"));
        Assert.True(Updater.IsVersionNewer("0.1.4", "0.1.4-rc1"));
    }

    [Fact]
    public void Enforces24HourDailyUpdateCheckCooldown()
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        Assert.True(Updater.IsCheckDue(null, now));
        Assert.True(Updater.IsCheckDue("", now));
        Assert.True(Updater.IsCheckDue("invalid-ts", now));
        Assert.False(Updater.IsCheckDue(UnixFs.FormatRfc3339(now.AddHours(-23)), now));
        Assert.True(Updater.IsCheckDue(UnixFs.FormatRfc3339(now.AddHours(-24)), now));
        Assert.True(Updater.IsCheckDue(UnixFs.FormatRfc3339(now.AddHours(-25)), now));
    }

    [Fact]
    public void ValidatesGitHubHttpsDownloadUrlsStrictly()
    {
        Assert.True(Updater.IsAllowedDownloadUrl("https://github.com/magynhard/archive-installer/releases/download/0.5.0/Archive_Installer-0.5.0-x86_64.AppImage"));
        Assert.True(Updater.IsAllowedDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset/foo"));
        Assert.False(Updater.IsAllowedDownloadUrl("http://github.com/magynhard/archive-installer/releases/download/0.5.0/a.AppImage"));
        Assert.False(Updater.IsAllowedDownloadUrl("https://evil.example.com/a.AppImage"));
    }

    [Fact]
    public void ParsesGitHubReleaseJsonSkipsDraftsPrereleasesAndSelectsMatchingAssets()
    {
        const string json = """
            {
              "tag_name": "0.5.0",
              "draft": false,
              "prerelease": false,
              "html_url": "https://github.com/magynhard/archive-installer/releases/tag/0.5.0",
              "body": "- Added in-app AppImage updater\n- Bug fixes",
              "assets": [
                {
                  "name": "Archive_Installer-0.5.0-x86_64.AppImage",
                  "size": 37000000,
                  "browser_download_url": "https://github.com/magynhard/archive-installer/releases/download/0.5.0/Archive_Installer-0.5.0-x86_64.AppImage"
                },
                {
                  "name": "Archive_Installer-0.5.0-x86_64.AppImage.sha256",
                  "size": 106,
                  "browser_download_url": "https://github.com/magynhard/archive-installer/releases/download/0.5.0/Archive_Installer-0.5.0-x86_64.AppImage.sha256"
                },
                {
                  "name": "Archive_Installer-0.5.0-x86_64.flatpak",
                  "size": 8500000,
                  "browser_download_url": "https://github.com/magynhard/archive-installer/releases/download/0.5.0/Archive_Installer-0.5.0-x86_64.flatpak"
                }
              ]
            }
            """;

        var rel = Updater.ParseGitHubRelease(json, arch: "x86_64");
        Assert.NotNull(rel);
        Assert.Equal("0.5.0", rel.Version);
        Assert.Equal("0.5.0", rel.TagName);
        Assert.Equal("Archive_Installer-0.5.0-x86_64.AppImage", rel.AssetName);
        Assert.True(rel.CanSelfUpdate);
        Assert.Equal(37_000_000UL, rel.AssetSize);
        Assert.Contains("Added in-app AppImage updater", rel.Notes, StringComparison.Ordinal);

        var armRel = Updater.ParseGitHubRelease(json, arch: "aarch64");
        Assert.NotNull(armRel);
        Assert.False(armRel.CanSelfUpdate);

        var preJson = json.Replace("\"prerelease\": false", "\"prerelease\": true", StringComparison.Ordinal);
        Assert.Null(Updater.ParseGitHubRelease(preJson, arch: "x86_64"));
    }

    [Fact]
    public void DetectsRuntimeKindAndHostSoftwareCenterInFlatpakMode()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var fakeAppImage = Path.Combine(dir, "Archive_Installer-0.5.0-x86_64.AppImage");
            File.WriteAllText(fakeAppImage, "appimage-v1");

            Assert.Equal(RuntimeKind.AppImage, Updater.DetectRuntime(fakeAppImage, sandboxed: false, envProvided: true));
            Assert.Equal(RuntimeKind.Native, Updater.DetectRuntime(null, sandboxed: false, envProvided: true));
            Assert.Equal(RuntimeKind.Flatpak, Updater.DetectRuntime(fakeAppImage, sandboxed: true, envProvided: true));

            var fakeHost = Path.Combine(dir, "host-root");
            Directory.CreateDirectory(Path.Combine(fakeHost, "usr", "bin"));
            var gs = Path.Combine(fakeHost, "usr", "bin", "gnome-software");
            File.WriteAllText(gs, "#!/bin/sh\n");
            TestHelpers.Chmod(gs, 0x1ED);

            var sc = Updater.DetectSoftwareCenter(sandboxed: true, hostSpawn: true, hostRootPrefix: fakeHost);
            Assert.NotNull(sc);
            Assert.Equal("GNOME Software", sc.Name);
            Assert.Equal(["flatpak-spawn", "--host", "gnome-software", "--details=de.magynhard.ArchiveInstaller"], sc.Command);
        });
    }

    [Fact]
    public void VerifiesSha256AndAtomicallyReplacesAppImageRejectingCorruptedDownloads()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var target = Path.Combine(dir, "Archive_Installer-0.5.0-x86_64.AppImage");
            File.WriteAllText(target, "old-appimage-binary");
            TestHelpers.Chmod(target, 0x1ED);

            const string newBytes = "new-appimage-binary-0.5.1";
            var newTmpSrc = Path.Combine(dir, "release-src.AppImage");
            File.WriteAllText(newTmpSrc, newBytes);
            var goodSha = Updater.ComputeSha256(newTmpSrc);

            var rel = new UpdateReleaseInfo(
                Version: "0.5.1",
                TagName: "0.5.1",
                ReleaseUrl: "https://github.com/magynhard/archive-installer/releases/tag/0.5.1",
                Notes: "New release",
                AssetName: "Archive_Installer-0.5.1-x86_64.AppImage",
                AssetUrl: "https://github.com/magynhard/archive-installer/releases/download/0.5.1/Archive_Installer-0.5.1-x86_64.AppImage",
                Sha256Url: "https://github.com/magynhard/archive-installer/releases/download/0.5.1/Archive_Installer-0.5.1-x86_64.AppImage.sha256",
                AssetSize: (ulong)newBytes.Length);

            var runner = new PrivilegedRunner(Path.Combine(dir, "opt"), Path.Combine(dir, "bin"));

            var ex = Assert.Throws<UpdateError>(() =>
                Updater.InstallAppImageUpdate(
                    rel,
                    target,
                    _ => { },
                    runner: runner,
                    textFetcher: _ => $"{goodSha}  Archive_Installer-0.5.1-x86_64.AppImage\n",
                    downloader: (_, dest) => File.WriteAllText(dest, "corrupted-bytes")));
            Assert.Contains("SHA-256", ex.Message, StringComparison.Ordinal);
            Assert.Equal("old-appimage-binary", File.ReadAllText(target));

            var stages = new List<string>();
            var updated = Updater.InstallAppImageUpdate(
                rel,
                target,
                prog => stages.Add(prog.Stage),
                runner: runner,
                textFetcher: _ => $"{goodSha}  Archive_Installer-0.5.1-x86_64.AppImage\n",
                downloader: (_, dest) => File.WriteAllText(dest, newBytes));

            Assert.Equal(UnixFs.ResolveRealPath(target), updated);
            Assert.Equal(newBytes, File.ReadAllText(target));
            Assert.True(UnixFs.IsExecutable(target));
            Assert.Contains("downloading", stages);
            Assert.Contains("verifying", stages);
            Assert.Contains("installing", stages);
            Assert.Contains("done", stages);
        });
    }

    [Fact]
    public void PersistsLastUpdateCheckAtInStateStore()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var store = new StateStore(dir, migrateLegacy: false);
            Assert.Null(store.LastUpdateCheckAt);

            var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
            store.RecordUpdateCheck(now);
            Assert.Equal(UnixFs.FormatRfc3339(now), store.LastUpdateCheckAt);

            var reloaded = new StateStore(dir, migrateLegacy: false);
            Assert.Equal(UnixFs.FormatRfc3339(now), reloaded.LastUpdateCheckAt);
        });
    }
}
