require "./spec_helper"

private def run_cli_in(
  dir : String,
  args : Array(String),
  stdin_data : String = "",
  interactive : Bool = false,
  tool_checker : Proc(String, Bool)? = nil,
  app_launcher : Proc(ArchiveInstaller::InstalledAppRecord, Nil)? = nil,
  update_checker : Proc(ArchiveInstaller::UpdateCheckResult)? = nil,
  update_installer : Proc(ArchiveInstaller::UpdateReleaseInfo, String, Proc(ArchiveInstaller::UpdateProgress, Nil), String)? = nil,
) : {Int32?, String, String}
  opt_root = File.join(dir, "opt")
  bin_dir = File.join(dir, "bin")
  data_dir = File.join(dir, "data")
  apps_dir = File.join(dir, "applications")
  icons_dir = File.join(dir, "icons")
  [opt_root, bin_dir, data_dir, apps_dir, icons_dir].each { |d| Dir.mkdir_p(d) }

  store = ArchiveInstaller::StateStore.new(data_dir)
  installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
  desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
  symlink_mgr = ArchiveInstaller::SymlinkManager.new(installer.runner)

  stdout = IO::Memory.new
  stderr = IO::Memory.new
  stdin = IO::Memory.new(stdin_data)

  code = ArchiveInstaller::CLI.run_if_cli(
    args,
    stdout: stdout,
    stderr: stderr,
    stdin: stdin,
    store: store,
    installer: installer,
    desktop_manager: desktop_mgr,
    symlink_manager: symlink_mgr,
    interactive: interactive,
    tool_checker: tool_checker,
    app_launcher: app_launcher,
    update_checker: update_checker,
    update_installer: update_installer
  )
  {code, stdout.to_s, stderr.to_s}
end

describe ArchiveInstaller::CLI do
  it "distinguishes GUI invocations from CLI invocations" do
    ArchiveInstaller::CLI.cli_invocation?([] of String).should be_false
    ArchiveInstaller::CLI.cli_invocation?(["/tmp/app-1.0.tar.gz"]).should be_false
    ArchiveInstaller::CLI.cli_invocation?(["--gapplication-service"]).should be_false
    ArchiveInstaller::CLI.cli_invocation?(["--display=:0"]).should be_false

    ArchiveInstaller::CLI.cli_invocation?(["--version"]).should be_true
    ArchiveInstaller::CLI.cli_invocation?(["-v"]).should be_true
    ArchiveInstaller::CLI.cli_invocation?(["--help"]).should be_true
    ArchiveInstaller::CLI.cli_invocation?(["--list"]).should be_true
    ArchiveInstaller::CLI.cli_invocation?(["list"]).should be_true
    ArchiveInstaller::CLI.cli_invocation?(["install", "foo.tar.gz"]).should be_true
    ArchiveInstaller::CLI.cli_invocation?(["--unknown-flag"]).should be_true
  end

  it "prints version and help messages" do
    SpecHelpers.with_temp_dir do |dir|
      code, stdout, err = run_cli_in(dir, ["--version"])
      code.should eq(0)
      stdout.strip.should eq("#{ArchiveInstaller::APP_NAME} #{ArchiveInstaller::VERSION}")
      err.should be_empty

      code, stdout, _ = run_cli_in(dir, ["-v"])
      code.should eq(0)
      stdout.should contain(ArchiveInstaller::VERSION)

      code, stdout, _ = run_cli_in(dir, ["--help"])
      code.should eq(0)
      stdout.should contain("install <archive>")
      stdout.should contain("uninstall <name>")
      stdout.should contain("--list")

      code, stdout, _ = run_cli_in(dir, ["help", "install"])
      code.should eq(0)
      stdout.should contain("--dry-run")

      code, _, err = run_cli_in(dir, ["--bogus"])
      code.should eq(2)
      err.should contain("Unknown option or command")
    end
  end

  it "supports full CLI lifecycle: dry-run, install, list, info, rollback, log, add, remove, and uninstall" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      apps_dir = File.join(dir, "applications")

      # Build v1 and v2 archives
      src_v1 = File.join(dir, "src-v1")
      Dir.mkdir_p(File.join(src_v1, "demo-1.0.0-linux-x86_64", "bin"))
      exe1 = File.join(src_v1, "demo-1.0.0-linux-x86_64", "bin", "demo-cli")
      File.write(exe1, "#!/bin/sh\necho v1\n")
      File.chmod(exe1, 0o755)
      arc_v1 = SpecHelpers.create_tar_archive(File.join(dir, "demo-1.0.0-linux-x86_64.tar.gz"), src_v1)

      src_v2 = File.join(dir, "src-v2")
      Dir.mkdir_p(File.join(src_v2, "demo-2.0.0-linux-x86_64", "bin"))
      exe2 = File.join(src_v2, "demo-2.0.0-linux-x86_64", "bin", "demo-cli")
      File.write(exe2, "#!/bin/sh\necho v2\n")
      File.chmod(exe2, 0o755)
      arc_v2 = SpecHelpers.create_tar_archive(File.join(dir, "demo-2.0.0-linux-x86_64.tar.gz"), src_v2)

      # Empty list
      code, stdout, _ = run_cli_in(dir, ["--list"])
      code.should eq(0)
      stdout.should contain("No installed programs tracked")

      # Dry-run install
      code, stdout, _ = run_cli_in(dir, ["install", arc_v1, "--dry-run"])
      code.should eq(0)
      stdout.should contain("Dry run complete")
      Dir.exists?(File.join(opt_root, "demo")).should be_false

      # Install v1 with desktop launcher and symlinks
      code, stdout, err = run_cli_in(dir, ["install", arc_v1, "--desktop", "--link-all"])
      err.should be_empty
      code.should eq(0)
      stdout.should contain("Installed Demo")
      stdout.should contain("Desktop launcher installed")
      stdout.should contain("CLI symlinks linked")
      File.file?(File.join(apps_dir, "archive-installer-demo.desktop")).should be_true
      File.symlink?(File.join(bin_dir, "demo-cli")).should be_true

      # List table and JSON
      code, stdout, _ = run_cli_in(dir, ["--list"])
      code.should eq(0)
      stdout.should contain("demo")
      stdout.should contain("v1.0.0")

      code, stdout, _ = run_cli_in(dir, ["list", "--json"])
      code.should eq(0)
      parsed = JSON.parse(stdout)
      parsed.as_a.size.should eq(1)
      parsed[0]["folder_name"].as_s.should eq("demo")

      # Update to v2 -> backup created and existing launcher preserved
      code, stdout, _ = run_cli_in(dir, ["install", arc_v2, "--desktop"])
      code.should eq(0)
      stdout.should contain("Updated Demo")
      stdout.should contain("Backup created:")
      stdout.should contain("Preserved existing launcher")
      File.read(File.join(opt_root, "demo", "bin", "demo-cli")).should contain("v2")

      # Info command (text & JSON)
      code, stdout, _ = run_cli_in(dir, ["info", "demo"])
      code.should eq(0)
      stdout.should contain("v2.0.0")
      stdout.should contain("demo-cli")

      code, stdout, _ = run_cli_in(dir, ["info", "demo", "--json"])
      code.should eq(0)
      JSON.parse(stdout)["current_version"].as_s.should eq("2.0.0")

      # Backups & rollback
      code, stdout, _ = run_cli_in(dir, ["backups", "demo"])
      code.should eq(0)
      stdout.should contain("demo.bak.")

      code, stdout, _ = run_cli_in(dir, ["rollback", "demo"])
      code.should eq(0)
      stdout.should contain("Restored")
      File.read(File.join(opt_root, "demo", "bin", "demo-cli")).should contain("v1")

      # Cleanup expired backups (none expired yet)
      code, stdout, _ = run_cli_in(dir, ["cleanup-backups"])
      code.should eq(0)
      stdout.should contain("No backups older than 7 days")

      # Add existing /opt folder with launcher and CLI symlink, then remove from list without deleting files
      manual_dir = File.join(opt_root, "manual-app")
      Dir.mkdir_p(File.join(manual_dir, "bin"))
      manual_exe = File.join(manual_dir, "bin", "manual-tool")
      File.write(manual_exe, "#!/bin/sh\necho manual\n")
      File.chmod(manual_exe, 0o755)

      code, stdout, err = run_cli_in(dir, ["add", manual_dir, "--desktop", "--link", "manual-tool"])
      err.should be_empty
      code.should eq(0)
      stdout.should contain("Added Manual App")
      File.file?(File.join(apps_dir, "archive-installer-manual-app.desktop")).should be_true
      File.symlink?(File.join(bin_dir, "manual-tool")).should be_true

      # Remove from list keeps files, launcher, and symlink intact
      code, stdout, _ = run_cli_in(dir, ["remove", "manual-app"])
      code.should eq(0)
      stdout.should contain("Removed Manual App from Installed Programs")
      Dir.exists?(manual_dir).should be_true
      File.file?(File.join(apps_dir, "archive-installer-manual-app.desktop")).should be_true
      File.symlink?(File.join(bin_dir, "manual-tool")).should be_true

      # Add existing external folder and verify destructive uninstall is refused
      ext_dir = File.join(dir, "external-app")
      Dir.mkdir_p(File.join(ext_dir, "bin"))
      ext_exe = File.join(ext_dir, "bin", "ext-tool")
      File.write(ext_exe, "#!/bin/sh\necho ext\n")
      File.chmod(ext_exe, 0o755)

      code, stdout, _ = run_cli_in(dir, ["add", ext_dir, "--desktop"])
      code.should eq(0)
      stdout.should contain("Added External App")

      code, _, err = run_cli_in(dir, ["uninstall", "external-app", "--yes"])
      code.should eq(1)
      err.should contain("located outside")

      code, stdout, _ = run_cli_in(dir, ["remove", "external-app"])
      code.should eq(0)
      Dir.exists?(ext_dir).should be_true

      # Uninstall requires --yes when non-interactive, respects "n" when interactive, succeeds with --yes
      code, _, err = run_cli_in(dir, ["uninstall", "demo"])
      code.should eq(2)
      err.should contain("--yes")

      code, stdout, _ = run_cli_in(dir, ["uninstall", "demo"], stdin_data: "n\n", interactive: true)
      code.should eq(1)
      stdout.should contain("Cancelled")
      Dir.exists?(File.join(opt_root, "demo")).should be_true

      code, stdout, _ = run_cli_in(dir, ["uninstall", "demo", "--yes"])
      code.should eq(0)
      stdout.should contain("Uninstalled Demo")
      Dir.exists?(File.join(opt_root, "demo")).should be_false

      # Log output (filtered & JSON)
      code, stdout, _ = run_cli_in(dir, ["log", "--action", "removed"])
      code.should eq(0)
      stdout.should contain("External App")

      code, stdout, _ = run_cli_in(dir, ["log", "--limit", "5", "--json"])
      code.should eq(0)
      JSON.parse(stdout).as_a.size.should eq(5)
    end
  end

  it "supports non-interactive source inspection, tool gating, source builds, keep-on-fail, discover, integrate, open, and manual delete" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      apps_dir = File.join(dir, "applications")

      # Build a working Make source tarball
      pkg_dir = File.join(dir, "pkg", "clitool-1.0.0")
      Dir.mkdir_p(File.join(pkg_dir, "src"))
      File.write(File.join(pkg_dir, "src", "main.c"), "int main(void) { return 0; }\n")
      File.write(File.join(pkg_dir, "src", "a.c"), "int a = 1;\n")
      File.write(File.join(pkg_dir, "src", "a.h"), "extern int a;\n")
      File.write(File.join(pkg_dir, "README.md"), "# CLI Tool\n")
      File.write(
        File.join(pkg_dir, "Makefile"),
        [
          "PREFIX ?= /usr/local",
          "all:",
          "\tprintf '#!/bin/sh\\necho clitool\\n' > clitool",
          "\tchmod +x clitool",
          "install: all",
          "\tmkdir -p \"$(DESTDIR)$(PREFIX)/bin\"",
          "\tcp clitool \"$(DESTDIR)$(PREFIX)/bin/clitool\"",
          "\tchmod +x \"$(DESTDIR)$(PREFIX)/bin/clitool\"",
        ].join("\n") + "\n"
      )
      src_arc = File.join(dir, "clitool-1.0.0.tar.gz")
      SpecHelpers.create_tar_archive(src_arc, File.join(dir, "pkg"))

      # 1. inspect --json reports source project and readable tool labels
      code, stdout, err = run_cli_in(dir, ["inspect", src_arc, "--json"], tool_checker: ->(c : String) { c == "make" })
      err.should be_empty
      code.should eq(0)
      parsed = JSON.parse(stdout)
      parsed["source_project"]["build_system"].as_s.should eq("Make")
      parsed["source_project"]["tools_all_available"].as_bool.should be_false
      parsed["source_project"]["missing_tools"].as_a.map(&.as_s).should contain("C/C++ Compiler (g++ / clang++)")

      # 2. install refuses to build when required build tools are missing
      code, _, err = run_cli_in(dir, ["install", src_arc], tool_checker: ->(_c : String) { false })
      code.should eq(1)
      err.should contain("Required build tools are missing")
      err.should contain("GNU Make (make)")

      # 3. install builds from source cleanly when tools are present
      code, stdout, err = run_cli_in(dir, ["install", src_arc, "--build"], tool_checker: ->(_c : String) { true })
      err.should be_empty
      code.should eq(0)
      stdout.should contain("Installed Clitool")
      File.file?(File.join(opt_root, "clitool", "bin", "clitool")).should be_true

      # 4. integrate links executables & creates launcher non-interactively, then unlinks
      code, stdout, err = run_cli_in(dir, ["integrate", "clitool", "--desktop", "--link-all"])
      err.should be_empty
      code.should eq(0)
      stdout.should contain("Desktop launcher installed")
      File.file?(File.join(apps_dir, "archive-installer-clitool.desktop")).should be_true
      File.symlink?(File.join(bin_dir, "clitool")).should be_true

      # 5. open launches the installed program
      launched = [] of String
      code, stdout, err = run_cli_in(dir, ["open", "clitool"], app_launcher: ->(r : ArchiveInstaller::InstalledAppRecord) { launched << r.folder_name; nil })
      err.should be_empty
      code.should eq(0)
      launched.should eq(["clitool"])

      code, _, _ = run_cli_in(dir, ["integrate", "clitool", "--unlink-all"])
      code.should eq(0)
      File.symlink?(File.join(bin_dir, "clitool")).should be_false

      # 6. failing build with --keep-on-fail preserves unpacked sources in opt_root
      fail_pkg = File.join(dir, "failpkg", "failtool-1.0")
      Dir.mkdir_p(File.join(fail_pkg, "src"))
      File.write(File.join(fail_pkg, "src", "main.cpp"), "#include <SDL2/SDL.h>\n")
      File.write(File.join(fail_pkg, "src", "a.cpp"), "int x;\n")
      File.write(File.join(fail_pkg, "src", "a.h"), "extern int x;\n")
      File.write(
        File.join(fail_pkg, "Makefile"),
        "all:\n\t@echo 'src/main.cpp:1:10: fatal error: SDL2/SDL.h: No such file or directory' >&2\n\t@exit 2\n"
      )
      fail_arc = File.join(dir, "failtool-1.0.tar.gz")
      SpecHelpers.create_tar_archive(fail_arc, File.join(dir, "failpkg"))

      code, stdout, err = run_cli_in(dir, ["install", fail_arc, "--keep-on-fail"], tool_checker: ->(_c : String) { true })
      code.should eq(1)
      err.should contain("Missing development header: SDL2/SDL.h")
      stdout.should contain("Kept unpacked source directory")
      File.file?(File.join(opt_root, "failtool", "Makefile")).should be_true

      # 7. discover finds unmanaged nested vendor app + uninstall --allow-manual --yes deletes it
      nested_app = File.join(opt_root, "vendor", "nested-cli")
      Dir.mkdir_p(File.join(nested_app, "bin"))
      exe = File.join(nested_app, "bin", "nested-cli")
      File.write(exe, "#!/bin/sh\necho nested\n")
      File.chmod(exe, 0o755)

      code, stdout, err = run_cli_in(dir, ["discover", "--json"])
      err.should be_empty
      code.should eq(0)
      discovered = JSON.parse(stdout).as_a
      discovered.any? { |entry| entry["folder_name"].as_s == "nested-cli" }.should be_true

      code, _, _ = run_cli_in(dir, ["add", nested_app])
      code.should eq(0)

      code, stdout, err = run_cli_in(dir, ["uninstall", "nested-cli", "--allow-manual", "--yes"])
      err.should be_empty
      code.should eq(0)
      stdout.should contain("Deleted Nested Cli")
      Dir.exists?(nested_app).should be_false

      # 8. Node.js monorepo source zip is flagged as non-auto-buildable and refused unless --no-build or --build-cmd is passed
      node_pkg = File.join(dir, "nodepkg", "insomnia-core-1.0.0")
      Dir.mkdir_p(File.join(node_pkg, "packages", "app"))
      File.write(File.join(node_pkg, "package.json"), %({"name":"insomnia","private":true}))
      File.write(File.join(node_pkg, "DEVELOPMENT.md"), "Run npm ci\n")
      File.write(File.join(node_pkg, "packages", "app", "a.ts"), "export const a = 1;\n")
      File.write(File.join(node_pkg, "packages", "app", "b.ts"), "export const b = 2;\n")
      File.write(File.join(node_pkg, "packages", "app", "c.ts"), "export const c = 3;\n")
      node_zip = File.join(dir, "insomnia-core-1.0.0.zip")
      SpecHelpers.create_zip_archive(node_zip, File.join(dir, "nodepkg"))

      code, stdout, err = run_cli_in(dir, ["inspect", node_zip, "--json"])
      err.should be_empty
      code.should eq(0)
      inspected = JSON.parse(stdout)
      inspected["source_project"]["build_system"].as_s.should eq("Node.js / npm")
      inspected["source_project"]["auto_build_supported"].as_bool.should be_false

      code, _, err = run_cli_in(dir, ["install", node_zip])
      code.should eq(1)
      err.should contain("no automatic build recipe")

      code, stdout, err = run_cli_in(dir, ["install", node_zip, "--no-build"])
      err.should be_empty
      code.should eq(0)
      stdout.should contain("Installed Insomnia Core")
    end
  end

  it "supports non-interactive check-update and self-update CLI commands" do
    SpecHelpers.with_temp_dir do |dir|
      fake_appimage = File.join(dir, "Archive_Installer-0.1.4-x86_64.AppImage")
      File.write(fake_appimage, "old-appimage")

      rel = ArchiveInstaller::UpdateReleaseInfo.new(
        version: "0.1.5",
        tag_name: "0.1.5",
        release_url: "https://github.com/magynhard/archive-installer.cr/releases/tag/0.1.5",
        notes: "- New in-app updater",
        asset_name: "Archive_Installer-0.1.5-x86_64.AppImage",
        asset_url: "https://github.com/magynhard/archive-installer.cr/releases/download/0.1.5/Archive_Installer-0.1.5-x86_64.AppImage",
        sha256_url: "https://github.com/magynhard/archive-installer.cr/releases/download/0.1.5/Archive_Installer-0.1.5-x86_64.AppImage.sha256",
        asset_size: 12_345_u64
      )

      appimage_result = ArchiveInstaller::UpdateCheckResult.new(
        current_version: "0.1.4",
        update_available: true,
        release: rel,
        runtime: ArchiveInstaller::RuntimeKind::AppImage,
        appimage_path: fake_appimage
      )

      code, stdout, err = run_cli_in(dir, ["check-update", "--json"], update_checker: -> { appimage_result })
      err.should be_empty
      code.should eq(0)
      parsed = JSON.parse(stdout)
      parsed["update_available"].as_bool.should be_true
      parsed["latest_version"].as_s.should eq("0.1.5")
      parsed["can_self_update"].as_bool.should be_true

      # Non-interactive self-update requires --yes
      code, _, err = run_cli_in(dir, ["self-update"], update_checker: -> { appimage_result })
      code.should eq(2)
      err.should contain("--yes")

      # Non-interactive self-update with --yes succeeds
      installed_called = false
      code, stdout, err = run_cli_in(
        dir,
        ["self-update", "--yes", "--json"],
        update_checker: -> { appimage_result },
        update_installer: ->(_r : ArchiveInstaller::UpdateReleaseInfo, target : String, _p : Proc(ArchiveInstaller::UpdateProgress, Nil)) {
          installed_called = true
          File.write(target, "new-appimage")
          target
        }
      )
      err.should be_empty
      code.should eq(0)
      installed_called.should be_true
      JSON.parse(stdout)["updated"].as_bool.should be_true
      File.read(fake_appimage).should eq("new-appimage")

      # Native runtime refuses self-update cleanly
      native_result = ArchiveInstaller::UpdateCheckResult.new(
        current_version: "0.1.4",
        update_available: true,
        release: rel,
        runtime: ArchiveInstaller::RuntimeKind::Native,
        appimage_path: nil
      )
      code, _, err = run_cli_in(dir, ["self-update", "--yes"], update_checker: -> { native_result })
      code.should eq(1)
      err.should contain("only available for AppImage")
    end
  end
end
