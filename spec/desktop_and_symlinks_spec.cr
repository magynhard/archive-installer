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
end
