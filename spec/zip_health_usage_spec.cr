require "./spec_helper"

describe "ZIP archives, HealthChecker, and DiskUsage" do
  it "inspects and installs single-root and flat .zip archives with executable permissions" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      data_dir = File.join(dir, "data")
      [opt_root, bin_dir, data_dir].each { |d| Dir.mkdir_p(d) }

      # Single-root .zip
      src = File.join(dir, "zip-src")
      Dir.mkdir_p(File.join(src, "zipapp-1.5.0-linux-x86_64", "bin"))
      exe = File.join(src, "zipapp-1.5.0-linux-x86_64", "bin", "zipapp")
      File.write(exe, "#!/bin/sh\necho zip-v1.5\n")
      File.chmod(exe, 0o755)
      File.write(File.join(src, "zipapp-1.5.0-linux-x86_64", "data.bin"), "A" * 2048)

      zip_path = SpecHelpers.create_zip_archive(File.join(dir, "zipapp-1.5.0-linux-x86_64.zip"), src)
      ArchiveInstaller::Normalizer.supported_archive?(zip_path).should be_true
      ArchiveInstaller::Normalizer.format_label(zip_path).should eq("ZIP")

      info = ArchiveInstaller::ArchiveInspector.inspect(zip_path)
      info.format_label.should eq("ZIP")
      info.single_root_dir.should eq("zipapp-1.5.0-linux-x86_64")
      info.normalized_name.should eq("zipapp")
      info.detected_version.should eq("1.5.0")
      info.executable_candidates.should eq(["bin/zipapp"])

      store = ArchiveInstaller::StateStore.new(data_dir)
      installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
      res = installer.install(info, info.normalized_name)
      File.file?(File.join(res.target_path, "bin", "zipapp")).should be_true
      File::Info.executable?(File.join(res.target_path, "bin", "zipapp")).should be_true

      # Measure disk usage (2048 bytes + script bytes)
      sz = ArchiveInstaller::DiskUsage.directory_size_bytes(res.target_path)
      sz.should be >= 2048_u64
    end
  end

  it "rejects unsafe .zip archives with path traversal or escaping symlinks" do
    SpecHelpers.with_temp_dir do |dir|
      python3 = Process.find_executable("python3") || "/usr/bin/python3"

      # Path traversal zip
      bad_zip = File.join(dir, "bad-traversal.zip")
      Process.run(python3, ["-c", %(
import sys, zipfile
with zipfile.ZipFile(sys.argv[1], "w") as zf:
  zf.writestr("../escape.txt", "nope")
), bad_zip])
      expect_raises(ArchiveInstaller::UnsafeArchiveError) do
        ArchiveInstaller::ArchiveInspector.inspect(bad_zip)
      end

      # Escaping symlink zip
      bad_link_zip = File.join(dir, "bad-link.zip")
      Process.run(python3, ["-c", %(
import stat, sys, zipfile
with zipfile.ZipFile(sys.argv[1], "w") as zf:
  zi = zipfile.ZipInfo("app/evil")
  zi.external_attr = (stat.S_IFLNK | 0o777) << 16
  zf.writestr(zi, b"../../etc/passwd")
), bad_link_zip])
      expect_raises(ArchiveInstaller::UnsafeArchiveError) do
        ArchiveInstaller::ArchiveInspector.inspect(bad_link_zip)
      end
    end
  end

  it "detects and repairs health issues and reports disk usage accurately" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      data_dir = File.join(dir, "data")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      [opt_root, bin_dir, data_dir, apps_dir, icons_dir].each { |d| Dir.mkdir_p(d) }

      app_dir = File.join(opt_root, "healthtool")
      Dir.mkdir_p(File.join(app_dir, "bin"))
      exe = File.join(app_dir, "bin", "healthtool")
      File.write(exe, "#!/bin/sh\necho ok\n")
      File.chmod(exe, 0o755)
      File.write(File.join(app_dir, "payload.dat"), "B" * 4096)

      # Also add an unreadable subdir to ensure DiskUsage never crashes on EACCES
      locked = File.join(app_dir, "locked")
      Dir.mkdir_p(locked)
      File.chmod(locked, 0o000)

      begin
        store = ArchiveInstaller::StateStore.new(data_dir)
        installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
        desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
        symlink_mgr = ArchiveInstaller::SymlinkManager.new(installer.runner)

        rec = installer.adopt_existing(app_dir, desktop_mgr, symlink_mgr)
        desktop_path = desktop_mgr.create_desktop_entry(
          rec.folder_name,
          rec.target_path,
          ArchiveInstaller::DesktopEntryConfig.new(
            display_name: "Health Tool",
            exec_path: exe,
            icon_path: nil,
            categories: ["Utility"]
          )
        )
        candidates = symlink_mgr.discover_executables(app_dir)
        links = symlink_mgr.sync(candidates, [] of String)
        rec = store.update_integration(
          rec.folder_name,
          desktop_file_path: desktop_path,
          update_desktop: true,
          symlinks: links
        ).not_nil!

        # Initially healthy
        health = ArchiveInstaller::HealthChecker.check(rec, desktop_mgr)
        health.healthy?.should be_true

        # DiskUsage ignores unreadable dirs and counts payload bytes
        summary = ArchiveInstaller::DiskUsage.measure_all(store.apps, installer.list_backups)
        summary.total_apps_bytes.should be >= 4096_u64

        # Break the symlink target and delete the .desktop file
        File.delete(exe)
        File.delete(desktop_path)

        broken_health = ArchiveInstaller::HealthChecker.check(rec, desktop_mgr)
        broken_health.healthy?.should be_false
        broken_health.broken_symlinks.size.should eq(1)
        broken_health.missing_desktop?.should be_true
        broken_health.auto_repairable?.should be_true

        # Repair via CLI `repair` subcommand
        stdout = IO::Memory.new
        stderr = IO::Memory.new
        code = ArchiveInstaller::CLI.run_if_cli(
          ["repair", "healthtool"],
          stdout: stdout,
          stderr: stderr,
          store: store,
          installer: installer,
          desktop_manager: desktop_mgr,
          symlink_manager: symlink_mgr
        )
        code.should eq(0)
        stderr.to_s.should be_empty
        stdout.to_s.should contain("Removed 1 broken symlink")
        stdout.to_s.should contain("Cleared missing desktop launcher")

        File.symlink?(File.join(bin_dir, "healthtool")).should be_false
        repaired_rec = store.app("healthtool").not_nil!
        repaired_rec.symlinks.should be_empty
        repaired_rec.desktop_file_path.should be_nil
        ArchiveInstaller::HealthChecker.check(repaired_rec, desktop_mgr).healthy?.should be_true

        # Broken Exec= in an existing .desktop file is detected
        bad_desktop = desktop_mgr.create_desktop_entry(
          repaired_rec.folder_name,
          repaired_rec.target_path,
          ArchiveInstaller::DesktopEntryConfig.new(
            display_name: "Health Tool",
            exec_path: File.join(app_dir, "bin", "does-not-exist"),
            icon_path: nil,
            categories: ["Utility"]
          )
        )
        rec_bad_exec = store.update_integration(
          repaired_rec.folder_name,
          desktop_file_path: bad_desktop,
          update_desktop: true
        ).not_nil!
        ArchiveInstaller::HealthChecker.check(rec_bad_exec, desktop_mgr).broken_desktop_exec?.should be_true
      ensure
        File.chmod(locked, 0o755)
      end
    end
  end
end
