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

  it "discovers unmanaged folders in opt_root, adopts existing programs, and safely removes external programs without deleting files" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      data_dir = File.join(dir, "data")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      external_app = File.join(dir, "external-apps", "custom-tool")
      [opt_root, bin_dir, data_dir, apps_dir, icons_dir, File.join(external_app, "bin")].each { |d| Dir.mkdir_p(d) }

      # Unmanaged manual app in opt_root
      manual_opt = File.join(opt_root, "manual-editor")
      Dir.mkdir_p(File.join(manual_opt, "bin"))
      manual_exe = File.join(manual_opt, "bin", "manual-editor")
      File.write(manual_exe, "#!/bin/sh\necho manual\n")
      File.chmod(manual_exe, 0o755)
      manual_icon = File.join(manual_opt, "manual-editor.svg")
      File.write(manual_icon, "<svg xmlns=\"http://www.w3.org/2000/svg\"/>")
      File.symlink(manual_exe, File.join(bin_dir, "manual-editor"))

      # Backup, staging, and hidden directories must be ignored
      Dir.mkdir_p(File.join(opt_root, "manual-editor.bak.2026-11-20"))
      Dir.mkdir_p(File.join(opt_root, "manual-editor.installing.12345"))
      Dir.mkdir_p(File.join(opt_root, ".hidden-dir"))

      # Pre-existing manual .desktop launcher pointing to manual_opt
      existing_desktop = File.join(apps_dir, "manual-editor-user.desktop")
      File.write(existing_desktop, <<-DESKTOP)
        [Desktop Entry]
        Type=Application
        Name=Manual Editor Pro
        Exec=#{manual_exe} %F
        Icon=#{manual_icon}
      DESKTOP

      store = ArchiveInstaller::StateStore.new(data_dir)
      installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
      desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
      symlink_mgr = ArchiveInstaller::SymlinkManager.new(installer.runner)

      unmanaged = installer.discover_unmanaged_folders
      unmanaged.map(&.folder_name).should eq(["manual-editor"])

      # Adopt manual app from opt_root
      rec = installer.adopt_existing(manual_opt, desktop_mgr, symlink_mgr)
      rec.folder_name.should eq("manual-editor")
      rec.display_name.should eq("Manual Editor Pro")
      rec.target_path.should eq(manual_opt)
      rec.desktop_file_path.should eq(existing_desktop)
      rec.icon_path.should eq(manual_icon)
      rec.symlinks.should eq([File.join(bin_dir, "manual-editor")])
      rec.last_archive.should eq("")
      store.all_events.first.action.should eq("added")

      # Now no longer appears in unmanaged folders, and duplicate adopt is rejected
      installer.discover_unmanaged_folders.should be_empty
      expect_raises(ArchiveInstaller::ArchiveError) do
        installer.adopt_existing(manual_opt, desktop_mgr, symlink_mgr)
      end

      # Adopt an external directory outside opt_root
      ext_exe = File.join(external_app, "bin", "custom-tool")
      File.write(ext_exe, "#!/bin/sh\necho ext\n")
      File.chmod(ext_exe, 0o755)
      ext_rec = installer.adopt_existing(external_app, desktop_mgr, symlink_mgr)
      ext_rec.folder_name.should eq("custom-tool")
      ext_rec.target_path.should eq(external_app)
      ext_rec.desktop_file_path.should be_nil
      installer.managed_in_opt_root?(ext_rec.target_path).should be_false

      # Removing external app from list cleans up Archive Installer state without deleting its files
      installer.uninstall(ext_rec.folder_name, remove_backups: false, remove_files: false)
      Dir.exists?(external_app).should be_true
      File.file?(ext_exe).should be_true
      store.app(ext_rec.folder_name).should be_nil

      # Removing an /opt app from list only untracks it without deleting files, backups, launcher, or symlinks
      installer.remove_from_list("manual-editor")
      store.app("manual-editor").should be_nil
      Dir.exists?(manual_opt).should be_true
      File.file?(manual_exe).should be_true
      Dir.exists?(File.join(opt_root, "manual-editor.bak.2026-11-20")).should be_true
      File.file?(existing_desktop).should be_true
      File.symlink?(File.join(bin_dir, "manual-editor")).should be_true
      store.all_events.first.action.should eq("removed")
      installer.discover_unmanaged_folders.map(&.folder_name).should eq(["manual-editor"])
    end
  end

  it "expands vendor container folders in /opt and ignores folders without executables" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      data_dir = File.join(dir, "data")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      [opt_root, bin_dir, data_dir, apps_dir, icons_dir].each { |d| Dir.mkdir_p(d) }

      # Single-child vendor container: /opt/google/chrome
      chrome_dir = File.join(opt_root, "google", "chrome")
      Dir.mkdir_p(chrome_dir)
      chrome_exe = File.join(chrome_dir, "google-chrome")
      File.write(chrome_exe, "#!/bin/sh\necho chrome\n")
      File.chmod(chrome_exe, 0o755)

      # Multi-child vendor container: /opt/jetbrains/{idea, pycharm, notes-without-bin}
      idea_dir = File.join(opt_root, "jetbrains", "idea")
      pycharm_dir = File.join(opt_root, "jetbrains", "pycharm")
      notes_dir = File.join(opt_root, "jetbrains", "notes")
      [File.join(idea_dir, "bin"), File.join(pycharm_dir, "bin"), notes_dir].each { |d| Dir.mkdir_p(d) }
      File.write(File.join(idea_dir, "bin", "idea.sh"), "#!/bin/sh\n")
      File.chmod(File.join(idea_dir, "bin", "idea.sh"), 0o755)
      File.write(File.join(pycharm_dir, "bin", "pycharm.sh"), "#!/bin/sh\n")
      File.chmod(File.join(pycharm_dir, "bin", "pycharm.sh"), 0o755)
      File.write(File.join(notes_dir, "README.txt"), "not an app\n")

      # Regular app folder containing an app-internal subdir (lib/) + nested dir should NOT expand
      normal_app = File.join(opt_root, "mygame")
      Dir.mkdir_p(File.join(normal_app, "lib"))
      Dir.mkdir_p(File.join(normal_app, "subtool"))
      File.write(File.join(normal_app, "mygame"), "#!/bin/sh\n")
      File.chmod(File.join(normal_app, "mygame"), 0o755)
      File.write(File.join(normal_app, "subtool", "helper"), "#!/bin/sh\n")
      File.chmod(File.join(normal_app, "subtool", "helper"), 0o755)

      # Folder without any executables should be ignored
      empty_data = File.join(opt_root, "data-only")
      Dir.mkdir_p(empty_data)
      File.write(File.join(empty_data, "info.txt"), "just text\n")

      store = ArchiveInstaller::StateStore.new(data_dir)
      installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
      desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
      symlink_mgr = ArchiveInstaller::SymlinkManager.new(installer.runner)

      discovered = installer.discover_unmanaged_folders(symlink_mgr)
      discovered.map(&.target_path).sort.should eq([
        chrome_dir,
        idea_dir,
        pycharm_dir,
        normal_app,
      ].sort)

      # Adopt one JetBrains app -> only the remaining one stays proposed, never /opt/jetbrains itself
      rec = installer.adopt_existing(idea_dir, desktop_mgr, symlink_mgr)
      rec.target_path.should eq(idea_dir)
      remaining_paths = installer.discover_unmanaged_folders(symlink_mgr).map(&.target_path)
      remaining_paths.should contain(pycharm_dir)
      remaining_paths.should_not contain(idea_dir)
      remaining_paths.should_not contain(File.join(opt_root, "jetbrains"))

      # Path safety for manual deletion
      fake_home = File.join(dir, "home")
      home_app = File.join(fake_home, "apps", "my-home-app")
      home_downloads = File.join(fake_home, "Downloads")
      [home_app, home_downloads].each { |d| Dir.mkdir_p(d) }

      installer.can_delete_manually?(idea_dir, fake_home).should be_true
      installer.can_delete_manually?(home_app, fake_home).should be_true
      installer.can_delete_manually?(opt_root, fake_home).should be_false
      installer.can_delete_manually?(fake_home, fake_home).should be_false
      installer.can_delete_manually?(home_downloads, fake_home).should be_false
      installer.can_delete_manually?("/usr", fake_home).should be_false

      # Manual delete on nested /opt/jetbrains/idea deletes only idea/ and keeps /opt/jetbrains/pycharm
      installer.uninstall(rec.folder_name, remove_backups: true, remove_files: true, allow_manual_delete: true, home_dir: fake_home)
      Dir.exists?(idea_dir).should be_false
      Dir.exists?(pycharm_dir).should be_true
      store.app(rec.folder_name).should be_nil

      # Manual delete on a user-home app deletes its folder and user desktop launcher
      home_exe = File.join(home_app, "run-home")
      File.write(home_exe, "#!/bin/sh\n")
      File.chmod(home_exe, 0o755)
      home_rec = installer.adopt_existing(home_app, desktop_mgr, symlink_mgr)
      home_desk = desktop_mgr.create_desktop_entry(
        home_rec.folder_name,
        home_rec.target_path,
        ArchiveInstaller::DesktopEntryConfig.new(
          display_name: "My Home App",
          exec_path: home_exe,
          icon_path: nil,
          categories: ["Utility"]
        )
      )
      store.update_integration(home_rec.folder_name, desktop_file_path: home_desk, update_desktop: true)
      installer.uninstall(home_rec.folder_name, remove_backups: true, remove_files: true, allow_manual_delete: true, home_dir: fake_home)
      Dir.exists?(home_app).should be_false
      File.file?(home_desk).should be_false
      store.app(home_rec.folder_name).should be_nil
    end
  end

  it "detects Flatpak portal/FUSE archive paths and stages host-readable copies" do
    ArchiveInstaller::PrivilegedRunner.needs_host_staging?(
      "/run/user/1000/doc/8WJMJC_WFm3ENA_xDiXDxw/obsidian-1.15.1.tar.gz",
      sandboxed: false
    ).should be_true
    ArchiveInstaller::PrivilegedRunner.needs_host_staging?(
      "/run/user/1000/doc/8WJMJC_WFm3ENA_xDiXDxw/obsidian-1.15.1.tar.gz",
      sandboxed: true
    ).should be_true
    ArchiveInstaller::PrivilegedRunner.needs_host_staging?(
      "/run/user/1000/gvfs/sftp:host=example/app.tar.gz",
      sandboxed: false
    ).should be_true
    ArchiveInstaller::PrivilegedRunner.needs_host_staging?(
      "/tmp/private-sandbox-archive.tar.gz",
      sandboxed: true
    ).should be_true
    ArchiveInstaller::PrivilegedRunner.needs_host_staging?(
      "/tmp/host-archive.tar.gz",
      sandboxed: false
    ).should be_false
    ArchiveInstaller::PrivilegedRunner.needs_host_staging?(
      "/home/user/Downloads/obsidian-1.15.1.tar.gz",
      sandboxed: true
    ).should be_false

    origin = ArchiveInstaller::PrivilegedRunner.parse_document_info_origin(<<-OUT)
      id: 8WJMJC_WFm3ENA_xDiXDxw
      path: /run/user/1000/doc/8WJMJC_WFm3ENA_xDiXDxw/obsidian-1.15.1.tar.gz
      origin: /home/user/My Downloads/obsidian-1.15.1.tar.gz
      permissions:
        de.magynhard.ArchiveInstaller read, write
    OUT
    origin.should eq("/home/user/My Downloads/obsidian-1.15.1.tar.gz")

    SpecHelpers.with_temp_dir do |dir|
      archive = File.join(dir, "obsidian-1.15.1.tar.gz")
      File.write(archive, "fake-gzip-payload")
      stage_root = File.join(dir, "cache")
      runner = ArchiveInstaller::PrivilegedRunner.new(File.join(dir, "opt"), File.join(dir, "bin"))

      # Non-sandboxed /tmp file does not need staging
      cleanup_none, unchanged = runner.stage_archive_for_host(archive, sandboxed: false, base_dir: stage_root)
      cleanup_none.should be_nil
      unchanged.should eq(archive)

      # Sandboxed /tmp file gets staged into base_dir preserving filename and contents
      cleanup_dir, staged = runner.stage_archive_for_host(archive, sandboxed: true, base_dir: stage_root)
      begin
        cleanup_dir.should_not be_nil
        staged.should_not eq(archive)
        File.basename(staged).should eq("obsidian-1.15.1.tar.gz")
        staged.starts_with?(stage_root).should be_true
        File.read(staged).should eq("fake-gzip-payload")
      ensure
        FileUtils.rm_rf(cleanup_dir) if cleanup_dir && Dir.exists?(cleanup_dir)
      end
    end
  end
end
