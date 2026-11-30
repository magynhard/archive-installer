require "./spec_helper"

describe "DesktopEntryManager and SymlinkManager" do
  it "rewrites included .desktop files, discovers icons, creates custom entries, and manages symlinks" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      app_dir = File.join(opt_root, "studio")
      bin_dir = File.join(dir, "usr-local-bin")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      Dir.mkdir_p(File.join(app_dir, "bin"))
      Dir.mkdir_p(File.join(app_dir, "share", "icons"))
      Dir.mkdir_p(bin_dir)

      cli1 = File.join(app_dir, "bin", "studio")
      cli2 = File.join(app_dir, "studio-helper")
      lib_so = File.join(app_dir, "libfoo.so.1")
      File.write(cli1, "#!/bin/sh\necho studio\n")
      File.write(cli2, "#!/bin/sh\necho helper\n")
      File.write(lib_so, "binary")
      File.chmod(cli1, 0o755)
      File.chmod(cli2, 0o755)
      File.chmod(lib_so, 0o755)

      icon_svg = File.join(app_dir, "share", "icons", "studio-logo.svg")
      File.write(icon_svg, "<svg xmlns=\"http://www.w3.org/2000/svg\"/>")

      included_desktop = File.join(app_dir, "studio.desktop")
      File.write(included_desktop, <<-DESKTOP)
        [Desktop Entry]
        Type=Application
        Name=Studio App
        Exec=bin/studio %F
        Icon=studio-logo
        Categories=Graphics;
      DESKTOP

      desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
      desktop_mgr.find_included_desktop_files(app_dir).size.should eq(1)
      desktop_mgr.find_icons(app_dir, "studio").should eq([icon_svg])

      installed_desktop = desktop_mgr.install_included_desktop("studio", app_dir, included_desktop)
      content = File.read(installed_desktop)
      content.should contain("Exec=#{cli1} %F")
      content.should contain("Icon=#{icon_svg}")
      content.should contain("StartupWMClass=studio")

      # Custom icon copied into user icons dir
      ext_icon = File.join(dir, "custom.png")
      File.write(ext_icon, "PNGDATA")
      cfg = ArchiveInstaller::DesktopEntryConfig.new(
        display_name: "Studio Custom",
        exec_path: cli1,
        icon_path: ext_icon,
        categories: ["Development", "Graphics"],
        comment: "Custom launch",
        terminal: false
      )
      custom_path = desktop_mgr.create_desktop_entry("studio", app_dir, cfg)
      custom_content = File.read(custom_path)
      custom_content.should contain("Name=Studio Custom")
      custom_content.should contain("Categories=Development;Graphics;")
      custom_content.should contain("Icon=#{File.join(icons_dir, "studio.png")}")
      custom_content.should contain("StartupWMClass=studio")
      File.file?(File.join(icons_dir, "studio.png")).should be_true

      # Symlink discovery skips .so libraries and detects root + bin/ executables
      runner = ArchiveInstaller::PrivilegedRunner.new(opt_root: opt_root, bin_dir: bin_dir)
      symlink_mgr = ArchiveInstaller::SymlinkManager.new(runner)
      candidates = symlink_mgr.discover_executables(app_dir)
      candidates.map(&.name).should eq(["studio", "studio-helper"])

      linked = symlink_mgr.sync(candidates, [] of String)
      linked.size.should eq(2)
      File.symlink?(File.join(bin_dir, "studio")).should be_true
      File.symlink?(File.join(bin_dir, "studio-helper")).should be_true

      # Unchecking one removes only that symlink
      remaining = symlink_mgr.sync([candidates.first], linked)
      remaining.should eq([File.join(bin_dir, "studio")])
      File.symlink?(File.join(bin_dir, "studio")).should be_true
      File.symlink?(File.join(bin_dir, "studio-helper")).should be_false
    end
  end

  it "detects StartupWMClass for Electron/VS Code-style apps and ignores internal Chromium helpers" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      app_dir = File.join(opt_root, "antigravity-ide")
      bin_dir = File.join(dir, "bin")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      Dir.mkdir_p(File.join(app_dir, "resources", "app"))
      Dir.mkdir_p(bin_dir)

      exe = File.join(app_dir, "antigravity")
      sandbox = File.join(app_dir, "chrome-sandbox")
      crashpad = File.join(app_dir, "chrome_crashpad_handler")
      [exe, sandbox, crashpad].each do |f|
        File.write(f, "#!/bin/sh\n")
        File.chmod(f, 0o755)
      end

      File.write(File.join(app_dir, "resources", "app", "product.json"), %({"applicationName":"antigravity","nameShort":"Antigravity"}))

      desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
      desktop_mgr.detect_startup_wm_class(app_dir, exe, "antigravity-ide").should eq("antigravity")

      cfg = ArchiveInstaller::DesktopEntryConfig.new(
        display_name: "Antigravity IDE",
        exec_path: exe,
        icon_path: nil,
        categories: ["Development"]
      )
      desktop_path = desktop_mgr.create_desktop_entry("antigravity-ide", app_dir, cfg)
      File.read(desktop_path).should contain("StartupWMClass=antigravity")

      runner = ArchiveInstaller::PrivilegedRunner.new(opt_root: opt_root, bin_dir: bin_dir)
      symlink_mgr = ArchiveInstaller::SymlinkManager.new(runner)
      symlink_mgr.discover_executables(app_dir).map(&.name).should eq(["antigravity"])
    end
  end

  it "detects manually created .desktop launchers by Exec path without prefix collisions" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      app1 = File.join(opt_root, "mytool")
      app2 = File.join(opt_root, "mytool-pro")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      [app1, app2, apps_dir, icons_dir].each { |d| Dir.mkdir_p(d) }

      other_desktop = File.join(apps_dir, "mytool-pro.desktop")
      File.write(other_desktop, <<-DESKTOP)
        [Desktop Entry]
        Type=Application
        Name=MyTool Pro
        Exec=#{app2}/mytool-pro %U
      DESKTOP

      desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
      desktop_mgr.find_existing_launcher_for(app1, "mytool").should be_nil
      desktop_mgr.find_existing_launcher_for(app2, "mytool-pro").should eq(other_desktop)
    end
  end

  it "prefers existing desktop launcher icon (including Path= match, relative path, and theme icon names)" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      data_dir = File.join(dir, "data")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      app_dir = File.join(opt_root, "clonk_rage")
      [app_dir, bin_dir, data_dir, apps_dir, icons_dir].each { |d| Dir.mkdir_p(d) }

      # Put a decoy icon in app_dir that find_icons would normally pick first
      File.write(File.join(app_dir, "clonk_rage.svg"), "<svg/>")
      real_icon = File.join(app_dir, "custom-badge.png")
      File.write(real_icon, "pngdata")

      # Launcher matched via Path= + relative Exec= with relative Icon=
      desktop_path = File.join(apps_dir, "clonk-rage.desktop")
      File.write(desktop_path, <<-DESKTOP)
        [Desktop Entry]
        Type=Application
        Name=Clonk Rage
        Path=#{app_dir}
        Exec=./clonk
        Icon=custom-badge.png
      DESKTOP

      store = ArchiveInstaller::StateStore.new(data_dir)
      installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
      desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
      symlink_mgr = ArchiveInstaller::SymlinkManager.new(installer.runner)

      desktop_mgr.find_existing_launcher_for(app_dir, "clonk_rage").should eq(desktop_path)
      rec = installer.adopt_existing(app_dir, desktop_mgr, symlink_mgr)
      rec.desktop_file_path.should eq(desktop_path)
      rec.display_name.should eq("Clonk Rage")
      rec.icon_path.should eq(real_icon)

      # Theme icon name without path separators is preserved when no matching file exists
      desktop_mgr.resolve_desktop_icon("clonk-theme-icon", app_dir).should eq("clonk-theme-icon")
    end
  end

  it "ignores browser PWA desktop entries and resolves symlinked browser launchers" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      data_dir = File.join(dir, "data")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      chrome_dir = File.join(opt_root, "google", "chrome")
      [chrome_dir, bin_dir, data_dir, apps_dir, icons_dir].each { |d| Dir.mkdir_p(d) }

      chrome_exe = File.join(chrome_dir, "google-chrome")
      File.write(chrome_exe, "#!/bin/sh\necho chrome\n")
      File.chmod(chrome_exe, 0o755)
      chrome_symlink = File.join(bin_dir, "google-chrome-stable")
      File.symlink(chrome_exe, chrome_symlink)

      # Teams PWA installed via Chrome (alphabetically BEFORE google-chrome.desktop!)
      pwa_desktop = File.join(apps_dir, "chrome-cifhbcnohmdccbgoicgdjpfamggdegmo-Default.desktop")
      File.write(pwa_desktop, <<-DESKTOP)
        [Desktop Entry]
        Version=1.0
        Name=Microsoft Teams
        Exec=#{chrome_exe} --profile-directory=Default --app-id=cifhbcnohmdccbgoicgdjpfamggdegmo
        Icon=chrome-cifhbcnohmdccbgoicgdjpfamggdegmo-Default
        StartupWMClass=crx_cifhbcnohmdccbgoicgdjpfamggdegmo
        Type=Application
      DESKTOP

      # Edge / Epiphany / Firefox PWA variants
      edge_pwa = File.join(apps_dir, "a-edge-app.desktop")
      File.write(edge_pwa, <<-DESKTOP)
        [Desktop Entry]
        Name=Web App
        Exec=#{chrome_exe} --app=https://example.com
        Type=Application
      DESKTOP

      # Real Google Chrome launcher referencing symlinked /usr/bin-style path
      chrome_desktop = File.join(apps_dir, "google-chrome.desktop")
      File.write(chrome_desktop, <<-DESKTOP)
        [Desktop Entry]
        Name=Google Chrome
        Exec=#{chrome_symlink} %U
        Icon=google-chrome
        Type=Application
      DESKTOP

      store = ArchiveInstaller::StateStore.new(data_dir)
      installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
      desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
      symlink_mgr = ArchiveInstaller::SymlinkManager.new(installer.runner)

      desktop_mgr.find_existing_launcher_for(chrome_dir, "chrome").should eq(chrome_desktop)
      rec = installer.adopt_existing(chrome_dir, desktop_mgr, symlink_mgr)
      rec.display_name.should eq("Google Chrome")
      rec.desktop_file_path.should eq(chrome_desktop)
      rec.icon_path.should eq("google-chrome")

      # Also matches shell wrapper scripts (e.g. Arch /usr/bin/google-chrome-stable)
      # and BFS find_icons discovers top-level product_logo_256.png even with huge subdirs.
      File.delete(chrome_symlink)
      File.write(chrome_symlink, "#!/bin/sh\nexec #{chrome_exe} \"$@\"\n")
      File.chmod(chrome_symlink, 0o755)
      desktop_mgr.find_existing_launcher_for(chrome_dir, "chrome").should eq(chrome_desktop)

      locales_dir = File.join(chrome_dir, "locales")
      Dir.mkdir_p(locales_dir)
      200.times { |i| File.write(File.join(locales_dir, "lang_#{i}.pak"), "x") }
      logo = File.join(chrome_dir, "product_logo_256.png")
      File.write(logo, "png")
      desktop_mgr.find_icons(chrome_dir, "chrome", max_depth: 3, max_entries: 100).should contain(logo)
    end
  end

  it "skips unreadable directories without crashing during discovery" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      data_dir = File.join(dir, "data")
      containerd_dir = File.join(opt_root, "containerd")
      containerd_bin = File.join(containerd_dir, "bin")
      locked_dir = File.join(opt_root, "locked-root-app")
      [containerd_bin, locked_dir, bin_dir, data_dir].each { |d| Dir.mkdir_p(d) }

      top_exe = File.join(containerd_dir, "top-tool")
      File.write(top_exe, "#!/bin/sh\n")
      File.chmod(top_exe, 0o755)

      File.chmod(containerd_bin, 0o000)
      File.chmod(locked_dir, 0o000)
      begin
        runner = ArchiveInstaller::PrivilegedRunner.new(opt_root: opt_root, bin_dir: bin_dir)
        symlink_mgr = ArchiveInstaller::SymlinkManager.new(runner)
        # Should skip unreadable bin/ without raising and still find readable top-level executable
        symlink_mgr.discover_executables(containerd_dir).map(&.name).should eq(["top-tool"])
        symlink_mgr.discover_executables(locked_dir).should be_empty

        store = ArchiveInstaller::StateStore.new(data_dir)
        installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
        names = installer.discover_unmanaged_folders.map(&.folder_name)
        names.should contain("containerd")
        names.should_not contain("locked-root-app")
      ensure
        File.chmod(containerd_bin, 0o755)
        File.chmod(locked_dir, 0o755)
      end
    end
  end

  it "resolves launch commands from .desktop files and falls back to discovered executables" do
    ArchiveInstaller::AppLauncher.parse_exec_argv(%("/opt/my app/bin/run" --flag "a b" %U %%foo)).should eq([
      "/opt/my app/bin/run",
      "--flag",
      "a b",
      "%foo",
    ])

    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      data_dir = File.join(dir, "data")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      app_dir = File.join(opt_root, "launch-demo")
      [File.join(app_dir, "bin"), bin_dir, data_dir, apps_dir, icons_dir].each { |d| Dir.mkdir_p(d) }

      exe = File.join(app_dir, "bin", "launch-demo")
      File.write(exe, "#!/bin/sh\necho hi\n")
      File.chmod(exe, 0o755)

      store = ArchiveInstaller::StateStore.new(data_dir)
      installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
      desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
      symlink_mgr = ArchiveInstaller::SymlinkManager.new(installer.runner)

      rec = installer.adopt_existing(app_dir, desktop_mgr, symlink_mgr)
      cmd = ArchiveInstaller::AppLauncher.resolve_launch_command(rec, desktop_mgr, symlink_mgr).not_nil!
      cmd.argv.should eq([exe])
      cmd.working_dir.should eq(app_dir)
      cmd.terminal.should be_false

      desktop_path = File.join(apps_dir, "archive-installer-launch-demo.desktop")
      File.write(desktop_path, <<-DESKTOP)
        [Desktop Entry]
        Type=Application
        Name=Launch Demo
        Path=#{app_dir}
        Exec=./bin/launch-demo --start %U
        Terminal=true
      DESKTOP
      rec2 = store.update_integration(rec.folder_name, desktop_file_path: desktop_path, update_desktop: true).not_nil!
      cmd2 = ArchiveInstaller::AppLauncher.resolve_launch_command(rec2, desktop_mgr, symlink_mgr).not_nil!
      cmd2.argv.should eq([exe, "--start"])
      cmd2.working_dir.should eq(app_dir)
      cmd2.terminal.should be_true
    end
  end

  it "filters out +x text/config/backup files (like Blockstein) and emits Path= on created and included launchers" do
    SpecHelpers.with_temp_dir do |dir|
      opt_root = File.join(dir, "opt")
      bin_dir = File.join(dir, "bin")
      apps_dir = File.join(dir, "applications")
      icons_dir = File.join(dir, "icons")
      app_dir = File.join(opt_root, "blockstein")
      [app_dir, bin_dir, apps_dir, icons_dir].each { |d| Dir.mkdir_p(d) }

      # Simulate an archive where every file carries +x permissions (e.g. FAT/Windows packed)
      elf_exe = File.join(app_dir, "blockstein_linux")
      File.write(elf_exe, Bytes[0x7f, 'E'.ord.to_u8, 'L'.ord.to_u8, 'F'.ord.to_u8, 2, 1, 1, 0])
      File.chmod(elf_exe, 0o755)

      {
        "blockstein.dll~"      => "old backup stub\n",
        "blockstein.dll"       => "MZdummy\n",
        "einstellungen.konfig" => "vollbild=0\n",
        "stg.konfig"           => "keys=wasd\n",
        "liesmich.txt"         => "readme\n",
        "unknown_no_ext"       => "plain text without shebang\n",
      }.each do |fname, content|
        p = File.join(app_dir, fname)
        File.write(p, content)
        File.chmod(p, 0o755)
      end

      runner = ArchiveInstaller::PrivilegedRunner.new(opt_root, bin_dir)
      sm = ArchiveInstaller::SymlinkManager.new(runner)
      candidates = sm.discover_executables(app_dir)
      candidates.map(&.name).should eq(["blockstein_linux"])

      dm = ArchiveInstaller::DesktopEntryManager.new(apps_dir, icons_dir)
      cfg = ArchiveInstaller::DesktopEntryConfig.new(
        display_name: "Blockstein",
        exec_path: elf_exe,
        icon_path: nil,
        categories: ["Game"]
      )
      desktop = dm.create_desktop_entry("blockstein", app_dir, cfg)
      content = File.read(desktop)
      content.should contain("Exec=#{elf_exe}")
      content.should contain("Path=#{app_dir}")

      # Included .desktop without Path= also receives Path=<install_dir>
      src_desktop = File.join(app_dir, "included.desktop")
      File.write(src_desktop, "[Desktop Entry]\nType=Application\nName=Blockstein\nExec=blockstein_linux\n")
      installed_desktop = dm.install_included_desktop("blockstein-inc", app_dir, src_desktop, fallback_exec: elf_exe)
      File.read(installed_desktop).should contain("Path=#{app_dir}")
    end
  end
end
