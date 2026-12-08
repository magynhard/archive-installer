using System.Text.Json;
using ArchiveInstaller.Core;
using ArchiveInstaller.Core.Platform;
using ArchiveInstaller.Core.Subprocess;
using Xunit;

namespace ArchiveInstaller.Tests;

public sealed class CliCommandTests
{
    [Fact]
    public void BuildsSafeShellWrappersForFlatpakAndAppImageIncludingSpecialCharacters()
    {
        var flatpak = CliCommandManager.BuildWrapperContent(RuntimeKind.Flatpak, null);
        Assert.Contains("# Managed by Archive Installer (flatpak)", flatpak, StringComparison.Ordinal);
        Assert.Contains("exec flatpak run de.magynhard.ArchiveInstaller \"$@\"", flatpak, StringComparison.Ordinal);

        var trickyPath = "/tmp/my apps/O'Connor/Archive_Installer-0.5.0-x86_64.AppImage";
        var appImage = CliCommandManager.BuildWrapperContent(RuntimeKind.AppImage, trickyPath);
        Assert.Contains("# Managed by Archive Installer (appimage)", appImage, StringComparison.Ordinal);
        Assert.Contains("exec '/tmp/my apps/O'\\''Connor/Archive_Installer-0.5.0-x86_64.AppImage' \"$@\"", appImage, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoInstallsAndUpdatesOnStartupForFlatpakAndAppImageAndRespectsOptOutAndConflicts()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var dataDir = Path.Combine(dir, "data");
            var optRoot = Path.Combine(dir, "opt");
            var sysBin = Path.Combine(dir, "sys-bin");
            var userBin = Path.Combine(dir, "user-bin");
            Directory.CreateDirectory(optRoot);
            Directory.CreateDirectory(sysBin);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var runner = new PrivilegedRunner(optRoot, sysBin);

            // 1. Native builds do not auto-create ~/.local/bin wrapper on startup
            var nativeMgr = new CliCommandManager(runner, userBin, RuntimeKind.Native, "/usr/bin/archive-installer", pathEnvOverride: userBin);
            Assert.False(nativeMgr.SyncOnStartup(store));
            Assert.False(File.Exists(nativeMgr.UserCommandPath));

            // 2. AppImage auto-installs wrapper into user bin on startup
            var fakeAppImageV1 = Path.Combine(dir, "Archive_Installer-0.5.0.AppImage");
            File.WriteAllText(fakeAppImageV1, "#!/bin/sh\necho appimage-v1 \"$*\"\n");
            TestHelpers.Chmod(fakeAppImageV1, 0x1ED);

            var appImageMgrV1 = new CliCommandManager(runner, userBin, RuntimeKind.AppImage, fakeAppImageV1, pathEnvOverride: userBin);
            Assert.True(appImageMgrV1.SyncOnStartup(store));
            Assert.True(CliCommandManager.IsManagedWrapper(appImageMgrV1.UserCommandPath));
            Assert.True(UnixFs.IsExecutable(appImageMgrV1.UserCommandPath));

            var execRes = SubprocessOutput.Run([appImageMgrV1.UserCommandPath, "--version"]);
            Assert.True(execRes.Success, execRes.Stderr);
            Assert.Equal("appimage-v1 --version", execRes.Stdout.Trim());

            // Calling SyncOnStartup again when already up-to-date is a no-op
            Assert.False(appImageMgrV1.SyncOnStartup(store));

            // 3. Switching to Flatpak updates the managed wrapper automatically
            var flatpakMgr = new CliCommandManager(runner, userBin, RuntimeKind.Flatpak, null, pathEnvOverride: userBin);
            Assert.True(flatpakMgr.SyncOnStartup(store));
            var flatpakContent = File.ReadAllText(flatpakMgr.UserCommandPath);
            Assert.Contains("exec flatpak run de.magynhard.ArchiveInstaller \"$@\"", flatpakContent, StringComparison.Ordinal);

            // 4. Removing via RemoveAll deletes wrapper and sets opt-out so next startup does not re-create it
            var removed = flatpakMgr.RemoveAll(store);
            Assert.True(removed.Changed);
            Assert.False(File.Exists(flatpakMgr.UserCommandPath));
            Assert.True(store.CliCommandDisabled);
            Assert.False(flatpakMgr.SyncOnStartup(store));
            Assert.False(File.Exists(flatpakMgr.UserCommandPath));

            // 5. Explicitly installing system-wide clears opt-out and installs to /usr/local/bin (sysBin)
            var sysInstalled = appImageMgrV1.InstallSystem(store);
            Assert.True(sysInstalled.Changed);
            Assert.False(store.CliCommandDisabled);
            Assert.True(CliCommandManager.IsManagedWrapper(appImageMgrV1.SystemCommandPath));
            Assert.False(File.Exists(appImageMgrV1.UserCommandPath));

            // Startup does not duplicate into user bin when managed system-wide wrapper is already up-to-date
            Assert.False(appImageMgrV1.SyncOnStartup(store));
            Assert.False(File.Exists(appImageMgrV1.UserCommandPath));

            // 6. Never overwrites or removes an unmanaged file
            var otherUserBin = Path.Combine(dir, "conflict-bin");
            Directory.CreateDirectory(otherUserBin);
            var foreignFile = Path.Combine(otherUserBin, CliCommandManager.CommandName);
            File.WriteAllText(foreignFile, "#!/bin/sh\necho custom-user-script\n");
            TestHelpers.Chmod(foreignFile, 0x1ED);

            var conflictMgr = new CliCommandManager(runner, otherUserBin, RuntimeKind.Flatpak, null, pathEnvOverride: otherUserBin);
            var conflictStatus = conflictMgr.InspectStatus(store);
            Assert.True(conflictStatus.UserConflict);
            Assert.False(conflictStatus.UserInstalled);
            Assert.False(conflictMgr.SyncOnStartup(store));
            Assert.Throws<PrivilegedError>(() => conflictMgr.InstallUser(store));
            Assert.Equal("#!/bin/sh\necho custom-user-script\n", File.ReadAllText(foreignFile));
        });
    }

    [Fact]
    public void SupportsCliCommandSubcommandWithJsonAndSystemFlag()
    {
        TestHelpers.WithTempDir(dir =>
        {
            var dataDir = Path.Combine(dir, "data");
            var optRoot = Path.Combine(dir, "opt");
            var sysBin = Path.Combine(dir, "sys-bin");
            var userBin = Path.Combine(dir, "user-bin");
            Directory.CreateDirectory(optRoot);
            Directory.CreateDirectory(sysBin);

            var store = new StateStore(dataDir, migrateLegacy: false);
            var installer = new Installer(store, optRoot, sysBin);
            var mgr = new CliCommandManager(installer.Runner, userBin, RuntimeKind.Flatpak, null, pathEnvOverride: userBin);

            (int Code, string Out, string Err) RunCli(params string[] args)
            {
                var stdout = new StringWriter();
                var stderr = new StringWriter();
                var code = Cli.RunIfCli(
                    args,
                    stdout: stdout,
                    stderr: stderr,
                    store: store,
                    installer: installer,
                    cliCommandManager: mgr);
                return (code ?? -1, stdout.ToString(), stderr.ToString());
            }

            // Status before install
            var st0 = RunCli("cli-command", "--json");
            Assert.Equal(0, st0.Code);
            using (var doc = JsonDocument.Parse(st0.Out))
            {
                Assert.False(doc.RootElement.GetProperty("installed").GetBoolean());
                Assert.Equal("none", doc.RootElement.GetProperty("active_scope").GetString());
            }

            // Install for current user
            var instUser = RunCli("cli-command", "--install", "--json");
            Assert.Equal(0, instUser.Code);
            using (var doc = JsonDocument.Parse(instUser.Out))
            {
                Assert.True(doc.RootElement.GetProperty("user_installed").GetBoolean());
                Assert.Equal("user", doc.RootElement.GetProperty("active_scope").GetString());
            }

            Assert.True(File.Exists(mgr.UserCommandPath));

            // Install system-wide (replaces redundant managed user wrapper)
            var instSys = RunCli("cli-command", "--install", "--system", "--json");
            Assert.Equal(0, instSys.Code);
            using (var doc = JsonDocument.Parse(instSys.Out))
            {
                Assert.True(doc.RootElement.GetProperty("system_installed").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("user_installed").GetBoolean());
                Assert.Equal("system", doc.RootElement.GetProperty("active_scope").GetString());
            }

            Assert.True(File.Exists(mgr.SystemCommandPath));
            Assert.False(File.Exists(mgr.UserCommandPath));

            // Remove managed command
            var rem = RunCli("cli-command", "--remove", "--json");
            Assert.Equal(0, rem.Code);
            using (var doc = JsonDocument.Parse(rem.Out))
            {
                Assert.False(doc.RootElement.GetProperty("installed").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("auto_install_disabled").GetBoolean());
            }

            Assert.False(File.Exists(mgr.SystemCommandPath));

            // Invalid flag combinations return exit code 2
            Assert.Equal(2, RunCli("cli-command", "--install", "--remove").Code);
            Assert.Equal(2, RunCli("cli-command", "--system").Code);
        });
    }
}
