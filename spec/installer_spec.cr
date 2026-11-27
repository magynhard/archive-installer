require "./spec_helper"

describe ArchiveInstaller::Installer do
  it "installs, remembers custom folder mappings, overwrites with timestamped .bak, cleans expired backups, rolls back, and uninstalls" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      data_dir = File.join(dir, "data")
      Dir.mkdir_p(opt_root)
      Dir.mkdir_p(bin_dir)

      store = ArchiveInstaller::StateStore.new(data_dir)
      installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)

      # Build v1 archive with single root folder
      src1 = File.join(dir, "src1")
      Dir.mkdir_p(File.join(src1, "demoapp-1.0.0-linux-x64", "bin"))
      exe1 = File.join(src1, "demoapp-1.0.0-linux-x64", "bin", "demoapp")
      File.write(exe1, "#!/bin/sh\necho v1\n")
      File.chmod(exe1, 0o755)
      arc1 = SpecHelpers.create_tar_archive(File.join(dir, "demoapp-1.0.0-linux-x64.tar.gz"), src1, "gz")

      info1 = ArchiveInstaller::ArchiveInspector.inspect(arc1)
      info1.normalized_name.should eq("demoapp")

      # User customizes folder name to "demoapp-lts"
      t1 = Time.utc(2026, 11, 20, 10, 0, 0)
      res1 = installer.install(info1, "demoapp-lts", now: t1)
      res1.overwritten.should be_false
      res1.backup_path.should be_nil
      File.read(File.join(opt_root, "demoapp-lts", "bin", "demoapp")).should contain("echo v1")

      # Mapping is persisted for future updates
      store.suggested_folder_name("demoapp").should eq("demoapp-lts")

      # Create an old expired backup (> 7 days old)
      old_bak = File.join(opt_root, "oldapp.bak.2026-11-10")
      Dir.mkdir_p(old_bak)
      File.write(File.join(old_bak, "stale.txt"), "old")

      # Build v2 archive and overwrite
      src2 = File.join(dir, "src2")
      Dir.mkdir_p(File.join(src2, "demoapp-2.0.0-linux-x64", "bin"))
      exe2 = File.join(src2, "demoapp-2.0.0-linux-x64", "bin", "demoapp")
      File.write(exe2, "#!/bin/sh\necho v2\n")
      File.chmod(exe2, 0o755)
      arc2 = SpecHelpers.create_tar_archive(File.join(dir, "demoapp-2.0.0-linux-x64.tar.gz"), src2, "gz")

      info2 = ArchiveInstaller::ArchiveInspector.inspect(arc2)
      t2 = Time.utc(2026, 11, 27, 12, 0, 0)
      res2 = installer.install(info2, "demoapp-lts", now: t2)
      res2.overwritten.should be_true
      res2.backup_path.should eq(File.join(opt_root, "demoapp-lts.bak.2026-11-27"))
      File.read(File.join(opt_root, "demoapp-lts", "bin", "demoapp")).should contain("echo v2")
      File.read(File.join(res2.backup_path.not_nil!, "bin", "demoapp")).should contain("echo v1")

      # Expired backup older than 7 days was automatically cleaned up
      res2.cleaned_backups.should contain(old_bak)
      Dir.exists?(old_bak).should be_false

      # Rollback restores v1 and preserves v2 as a new backup
      backups = installer.list_backups("demoapp-lts", now: t2)
      backups.size.should eq(1)
      t3 = Time.utc(2026, 11, 27, 12, 5, 0)
      stash = installer.rollback("demoapp-lts", backups.first, now: t3)
      File.read(File.join(opt_root, "demoapp-lts", "bin", "demoapp")).should contain("echo v1")
      File.read(File.join(stash, "bin", "demoapp")).should contain("echo v2")

      # History contains installed, overwritten, backups_cleaned, rolled_back
      store.all_events.map(&.action).should contain("installed")
      store.all_events.map(&.action).should contain("overwritten")
      store.all_events.map(&.action).should contain("rolled_back")
      store.events_for("demoapp-lts").size.should eq(3)

      # Uninstall removes target and backups
      installer.uninstall("demoapp-lts", remove_backups: true, now: t3)
      Dir.exists?(File.join(opt_root, "demoapp-lts")).should be_false
      installer.list_backups("demoapp-lts", now: t3).should be_empty
      store.app("demoapp-lts").should be_nil
      store.all_events.first.action.should eq("uninstalled")
    end
  end
end
