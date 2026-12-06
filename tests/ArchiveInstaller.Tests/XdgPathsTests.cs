using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class XdgPathsTests
{
    [Fact]
    public void ResolvesHostLocalShareInsideFlatpakWhenXdgDataHomePointsToVarApp()
    {
        const string fakeHome = "/home/tester";
        const string flatpakData = "/home/tester/.var/app/de.magynhard.ArchiveInstaller/data";

        Assert.Equal(
            "/home/tester/.local/share",
            XdgPaths.HostDataHome(sandboxed: true, envXdgDataHome: flatpakData, homeDir: fakeHome, envProvided: true));

        Assert.Equal(
            $"{flatpakData}/de.magynhard.ArchiveInstaller",
            XdgPaths.LegacyFlatpakDataDir(sandboxed: true, envXdgDataHome: flatpakData, envProvided: true));

        Assert.Equal(
            "/custom/data",
            XdgPaths.HostDataHome(sandboxed: false, envXdgDataHome: "/custom/data", homeDir: fakeHome, envProvided: true));

        Assert.Equal(
            "/home/tester/.local/share",
            XdgPaths.HostDataHome(sandboxed: false, envXdgDataHome: null, homeDir: fakeHome, envProvided: true));

        Assert.Null(XdgPaths.LegacyFlatpakDataDir(sandboxed: false, envXdgDataHome: flatpakData, envProvided: true));
    }

    [Fact]
    public void MigratesLegacyFlatpakStateJsonOnlyWhenHostStateDoesNotExistYet()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var hostDir = Path.Combine(dir, "host-data", "de.magynhard.ArchiveInstaller");
            var legacyDir = Path.Combine(dir, "sandbox-data", "de.magynhard.ArchiveInstaller");

            var legacyStore = new StateStore(legacyDir, migrateLegacy: false);
            legacyStore.RecordInstall(
                folderName: "obsidian",
                normalizedName: "obsidian",
                displayName: "Obsidian",
                targetPath: "/opt/obsidian",
                archiveName: "obsidian-1.15.1.tar.gz",
                version: "1.15.1",
                overwritten: false,
                backupPath: null);

            Assert.True(StateStore.MigrateLegacyFlatpakState(hostDir, legacyDir));
            var migrated = new StateStore(hostDir, migrateLegacy: false);
            Assert.NotNull(migrated.App("obsidian"));
            Assert.Equal("1.15.1", migrated.App("obsidian")!.CurrentVersion);

            migrated.RecordInstall(
                folderName: "obsidian",
                normalizedName: "obsidian",
                displayName: "Obsidian",
                targetPath: "/opt/obsidian",
                archiveName: "obsidian-1.16.0.tar.gz",
                version: "1.16.0",
                overwritten: true,
                backupPath: "/opt/obsidian.bak.2026-12-02");

            Assert.False(StateStore.MigrateLegacyFlatpakState(hostDir, legacyDir));
            Assert.Equal("1.16.0", new StateStore(hostDir, migrateLegacy: false).App("obsidian")!.CurrentVersion);
        });
    }
}
