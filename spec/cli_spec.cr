require "./spec_helper"

private def run_cli_in(
  dir : String,
  args : Array(String),
  stdin_data : String = "",
  interactive : Bool = false,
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
    interactive: interactive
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
end
