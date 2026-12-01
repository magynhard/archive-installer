require "file_utils"
require "libadwaita"
require "../src/i18n"
require "../src/metadata"
require "../src/app"

def descendants(widget : Gtk::Widget) : Array(Gtk::Widget)
  result = [widget] of Gtk::Widget
  child = widget.first_child
  while child
    result.concat(descendants(child))
    child = child.next_sibling
  end
  result
end

def check(condition : Bool, message : String)
  raise message unless condition
  puts "PASS: #{message}"
end

def screenshot(window : Gtk::Window, name : String)
  return unless window.width > 0 && window.height > 0
  snapshot = Gtk::Snapshot.new
  Gtk::WidgetPaintable.new(window).snapshot(snapshot, window.width.to_f64, window.height.to_f64)
  node = snapshot.to_node
  return unless node
  texture = window.renderer.not_nil!.render_texture(node, nil)
  check(texture.save_to_png("build/#{name}.png"), "screenshot #{name}")
end

def create_sample_archive(archive_path : String, version : String) : String
  tmp = File.tempname("archive-ui-src")
  root = File.join(tmp, "sampleapp-#{version}-linux-x86_64")
  Dir.mkdir_p(File.join(root, "bin"))
  Dir.mkdir_p(File.join(root, "share", "icons"))

  exe = File.join(root, "bin", "sampleapp")
  File.write(exe, "#!/bin/sh\necho #{version}\n")
  File.chmod(exe, 0o755)

  cli = File.join(root, "sample-cli")
  File.write(cli, "#!/bin/sh\necho cli-#{version}\n")
  File.chmod(cli, 0o755)

  icon = File.join(root, "share", "icons", "sampleapp.svg")
  File.write(icon, "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"64\" height=\"64\"><rect width=\"64\" height=\"64\" rx=\"12\" fill=\"#3584e4\"/></svg>")

  tar = Process.find_executable("tar") || "/usr/bin/tar"
  Process.run(tar, ["-czf", archive_path, "-C", tmp, "."])
  FileUtils.rm_rf(tmp)
  archive_path
end

temp_root = File.tempname("archive-installer-ui-smoke")
opt_root = File.join(temp_root, "opt")
bin_dir = File.join(temp_root, "bin")
data_dir = File.join(temp_root, "data")
apps_dir = File.join(temp_root, "applications")
icons_dir = File.join(temp_root, "icons")
Dir.mkdir_p(opt_root)
Dir.mkdir_p(bin_dir)
Dir.mkdir_p(data_dir)
Dir.mkdir_p(apps_dir)
Dir.mkdir_p(icons_dir)

# Pre-create a manually installed unmanaged app in opt_root to test "Add Existing…"
manual_dir = File.join(opt_root, "manual-tool")
Dir.mkdir_p(File.join(manual_dir, "bin"))
manual_exe = File.join(manual_dir, "bin", "manual-tool")
File.write(manual_exe, "#!/bin/sh\necho manual\n")
File.chmod(manual_exe, 0o755)
File.write(File.join(manual_dir, "manual-tool.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"64\" height=\"64\"><rect width=\"64\" height=\"64\" rx=\"12\" fill=\"#2ec27e\"/></svg>")

# Pre-create a vendor container (/opt/jetbrains/pycharm + non-app subdir)
vendor_app_dir = File.join(opt_root, "jetbrains", "pycharm")
Dir.mkdir_p(File.join(vendor_app_dir, "bin"))
pycharm_exe = File.join(vendor_app_dir, "bin", "pycharm.sh")
File.write(pycharm_exe, "#!/bin/sh\necho pycharm\n")
File.chmod(pycharm_exe, 0o755)
Dir.mkdir_p(File.join(opt_root, "jetbrains", "docs-only"))
File.write(File.join(opt_root, "jetbrains", "docs-only", "readme.txt"), "docs\n")

# Simulate root-restricted system dirs in /opt (e.g. /opt/containerd/bin mode 0700)
restricted_parent = File.join(opt_root, "containerd")
restricted_bin = File.join(restricted_parent, "bin")
locked_top = File.join(opt_root, "locked-system-dir")
Dir.mkdir_p(restricted_bin)
Dir.mkdir_p(locked_top)
File.chmod(restricted_bin, 0o000)
File.chmod(locked_top, 0o000)

at_exit do
  File.chmod(restricted_bin, 0o755) rescue nil
  File.chmod(locked_top, 0o755) rescue nil
  FileUtils.rm_rf(temp_root)
end

arc_v1 = create_sample_archive(File.join(temp_root, "sampleapp-1.0.0-linux-x86_64.tar.gz"), "1.0.0")
arc_v2 = create_sample_archive(File.join(temp_root, "sampleapp-2.0.0-linux-x86_64.tar.gz"), "2.0.0")

# Create a working source archive (Makefile + DESTDIR install) and a failing source archive
src_ok_stage = File.join(temp_root, "src_ok_stage", "srcdemo-1.0")
Dir.mkdir_p(File.join(src_ok_stage, "src"))
File.write(File.join(src_ok_stage, "src", "main.c"), "int main(void) { return 0; }\n")
File.write(File.join(src_ok_stage, "src", "util.c"), "void util(void) {}\n")
File.write(File.join(src_ok_stage, "src", "util.h"), "void util(void);\n")
File.write(File.join(src_ok_stage, "README.md"), "# Source Demo\nBuild with make && make install\n")
File.write(
  File.join(src_ok_stage, "Makefile"),
  [
    "PREFIX ?= /usr/local",
    "all:",
    "\t@echo 'Compiling srcdemo...'",
    "\tprintf '#!/bin/sh\\necho srcdemo\\n' > srcdemo",
    "\tchmod +x srcdemo",
    "install: all",
    "\tmkdir -p \"$(DESTDIR)$(PREFIX)/bin\"",
    "\tcp srcdemo \"$(DESTDIR)$(PREFIX)/bin/srcdemo\"",
    "\tchmod +x \"$(DESTDIR)$(PREFIX)/bin/srcdemo\"",
  ].join("\n") + "\n"
)
src_ok_arc = File.join(temp_root, "srcdemo-1.0.tar.gz")
Process.run("tar", ["-czf", src_ok_arc, "-C", File.join(temp_root, "src_ok_stage"), "srcdemo-1.0"])

src_fail_stage = File.join(temp_root, "src_fail_stage", "faildemo-1.0")
Dir.mkdir_p(File.join(src_fail_stage, "src"))
File.write(File.join(src_fail_stage, "src", "main.cpp"), "#include <SDL2/SDL.h>\n")
File.write(File.join(src_fail_stage, "src", "a.cpp"), "int a = 1;\n")
File.write(File.join(src_fail_stage, "src", "b.h"), "extern int a;\n")
File.write(
  File.join(src_fail_stage, "Makefile"),
  [
    "all:",
    "\t@echo 'src/main.cpp:1:10: fatal error: SDL2/SDL.h: No such file or directory' >&2",
    "\t@exit 2",
  ].join("\n") + "\n"
)
src_fail_arc = File.join(temp_root, "faildemo-1.0.tar.gz")
Process.run("tar", ["-czf", src_fail_arc, "-C", File.join(temp_root, "src_fail_stage"), "faildemo-1.0"])

ArchiveInstaller::I18n.setup
app = ArchiveInstaller::App.new

opened_folders = [] of String
launched_apps = [] of String
relaunched_paths = [] of String
simulate_missing_tools = false
fake_appimage_path = File.join(temp_root, "Archive_Installer-0.1.4-x86_64.AppImage")
File.write(fake_appimage_path, "old-appimage")
File.chmod(fake_appimage_path, 0o755)

fake_update_release = ArchiveInstaller::UpdateReleaseInfo.new(
  version: "9.9.9",
  tag_name: "9.9.9",
  release_url: "https://github.com/magynhard/archive-installer.cr/releases/tag/9.9.9",
  notes: "- Added in-app AppImage updater\n- Improved build recipes",
  asset_name: "Archive_Installer-9.9.9-x86_64.AppImage",
  asset_url: "https://github.com/magynhard/archive-installer.cr/releases/download/9.9.9/Archive_Installer-9.9.9-x86_64.AppImage",
  sha256_url: "https://github.com/magynhard/archive-installer.cr/releases/download/9.9.9/Archive_Installer-9.9.9-x86_64.AppImage.sha256",
  asset_size: 36_000_000_u64
)

app.window_factory = -> do
  store = ArchiveInstaller::StateStore.new(data_dir)
  installer = ArchiveInstaller::Installer.new(store, opt_root: opt_root, bin_dir: bin_dir)
  desktop_mgr = ArchiveInstaller::DesktopEntryManager.new(applications_dir: apps_dir, icons_dir: icons_dir)
  symlink_mgr = ArchiveInstaller::SymlinkManager.new(installer.runner)

  window = ArchiveInstaller::Window.new(
    app,
    store: store,
    installer: installer,
    desktop_manager: desktop_mgr,
    symlink_manager: symlink_mgr,
    folder_opener: ->(path : String) { opened_folders << path; nil },
    app_launcher: ->(rec : ArchiveInstaller::InstalledAppRecord) { launched_apps << rec.folder_name; nil },
    tool_checker: ->(cmd : String) { simulate_missing_tools ? false : ArchiveInstaller::SourceBuilder.tool_available?(cmd) },
    update_runtime: ArchiveInstaller::RuntimeKind::AppImage,
    update_checker: ->(_c : Gio::Cancellable?) {
      ArchiveInstaller::UpdateCheckResult.new(
        current_version: ArchiveInstaller::VERSION,
        update_available: true,
        release: fake_update_release,
        runtime: ArchiveInstaller::RuntimeKind::AppImage,
        appimage_path: fake_appimage_path
      )
    },
    update_installer: ->(_rel : ArchiveInstaller::UpdateReleaseInfo, target : String, _c : Gio::Cancellable?, on_progress : Proc(ArchiveInstaller::UpdateProgress, Nil)) {
      on_progress.call(ArchiveInstaller::UpdateProgress.new("downloading", 0.5, "50%"))
      on_progress.call(ArchiveInstaller::UpdateProgress.new("verifying", 0.9, "Verifying"))
      File.write(target, "updated-appimage-9.9.9")
      on_progress.call(ArchiveInstaller::UpdateProgress.new("done", 1.0, "Done"))
      target
    },
    app_relauncher: ->(path : String) { relaunched_paths << path; true }
  )

  phase = 0
  ticks = 0

  GLib.timeout(250.milliseconds) do
    begin
      ticks += 1
      raise "UI smoke test timed out at phase #{phase}" if ticks > 80
      widgets = descendants(window)

      case phase
      when 0
        # Verify icons load from GResource
        icon_theme = Gtk::IconTheme.for_display(Gdk::Display.default.not_nil!)
        %w(install installed log archive drop folder menu warning rollback delete launcher symlink unlink open refresh).each do |name|
          icon = icon_theme.lookup_icon("archive-installer-#{name}-symbolic", nil, 16, 1, Gtk::TextDirection::None, Gtk::IconLookupFlags::None)
          check(icon.file.try(&.uri).try(&.includes?("/icons/scalable/actions/archive-installer-#{name}-symbolic.svg")) == true,
            "#{name} symbolic icon loaded from GResource")
        end
        check(widgets.select(Gtk::Image).any? { |img| img.name == "app-logo" && img.icon_name == ArchiveInstaller::APP_ID },
          "app logo displayed on Install screen")
        refresh_btn = widgets.select(Gtk::Button).find { |b| b.name == "header-refresh-button" }
        check(!refresh_btn.nil? && refresh_btn.tooltip_text == "Refresh View",
          "header bar shows Refresh View icon button next to burger menu")
        screenshot(window, "archive-installer-drop")
        # Force GC + finalizer drain to catch boxed/GObject double-frees early
        GC.collect
        LibGC.invoke_finalizers
        window.open_archive(arc_v1)
        phase = 1
      when 1
        entry = widgets.select(Adw::EntryRow).find { |e| e.name == "target-folder-entry" }
        if entry
          check(entry.text == "sampleapp", "normalized folder name pre-filled")
          entry.text = "sample-custom"
          screenshot(window, "archive-installer-preview")
          install_btn = widgets.select(Gtk::Button).find { |b| b.name == "confirm-install-button" }.not_nil!
          check(install_btn.label == "Install", "fresh install shows Install button")
          install_btn.clicked_signal.emit
          phase = 2
        end
      when 2
        # Wait for installation completion & post-install dialog
        apply_btn = widgets.select(Gtk::Button).find { |b| b.name == "post-install-apply" }
        if apply_btn
          select_all = widgets.select(Gtk::CheckButton).find { |c| c.name == "symlink-select-all" }.not_nil!
          select_all.active = true
          screenshot(window, "archive-installer-post-install")
          apply_btn.clicked_signal.emit
          phase = 3
        end
      when 3
        # Wait for async apply_changes to finish and close PostInstallDialog
        next true if widgets.select(Gtk::Button).any? { |b| b.name == "post-install-apply" }
        # Verify desktop file and symlinks created
        desktop_file = File.join(apps_dir, "archive-installer-sample-custom.desktop")
        check(File.file?(desktop_file), "custom .desktop launcher created")
        check(File.read(desktop_file).includes?("StartupWMClass="), "custom .desktop launcher includes StartupWMClass")
        check(File.symlink?(File.join(bin_dir, "sampleapp")), "bin/sampleapp symlink created")
        check(File.symlink?(File.join(bin_dir, "sample-cli")), "sample-cli symlink created")

        # Open v2 archive -> should remember custom folder name and offer Overwrite
        window.open_archive(arc_v2)
        phase = 4
      when 4
        entry = widgets.select(Adw::EntryRow).find { |e| e.name == "target-folder-entry" }
        install_btn = widgets.select(Gtk::Button).find { |b| b.name == "confirm-install-button" }
        if entry && install_btn && entry.text == "sample-custom" && install_btn.label == "Overwrite"
          check(true, "custom folder mapping restored and Overwrite mode detected")
          screenshot(window, "archive-installer-overwrite-preview")
          install_btn.clicked_signal.emit
          phase = 5
        end
      when 5
        skip_btn = widgets.select(Gtk::Button).find { |b| b.name == "post-install-skip" }
        if skip_btn
          desktop_sw = widgets.select(Adw::SwitchRow).find { |s| s.name == "desktop-enable-switch" }.not_nil!
          check(!desktop_sw.active?, "existing .desktop launcher preserved by default on update")
          skip_btn.clicked_signal.emit
          phase = 6
        end
      when 6
        # Verify Installed tab and open program detail view
        window.switch_to_tab("installed")
        phase = 7
      when 7
        app_row = descendants(window).select(Adw::ActionRow).find { |r| r.name == "installed-app-sample-custom" }
        if app_row
          search = descendants(window).select(Gtk::SearchEntry).find { |s| s.name == "installed-search-entry" }.not_nil!
          search.text = "nonexistent-app-xyz"
          check(descendants(window).select(Adw::ActionRow).none? { |r| r.name == "installed-app-sample-custom" }, "installed search filters out non-matching apps")
          search.text = "sample"
          filtered_row = descendants(window).select(Adw::ActionRow).find { |r| r.name == "installed-app-sample-custom" }
          check(!filtered_row.nil?, "installed search matches program by name")
          search.text = ""
          screenshot(window, "archive-installer-installed")
          add_existing_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "add-existing-button" }.not_nil!
          add_existing_btn.clicked_signal.emit
          phase = 8
        end
      when 8
        adopt_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "adopt-folder-manual-tool" }
        if adopt_btn
          check(true, "Add Existing dialog discovered unmanaged /opt folder")
          check(descendants(window).select(Gtk::Button).any? { |b| b.name == "adopt-folder-pycharm" }, "Add Existing dialog expanded vendor container to propose pycharm")
          check(descendants(window).select(Gtk::Button).none? { |b| b.name == "adopt-folder-jetbrains" }, "Add Existing dialog did not propose vendor parent jetbrains")
          check(descendants(window).select(Gtk::Button).none? { |b| b.name == "adopt-folder-containerd" }, "Add Existing dialog ignored folder without executables")
          screenshot(window, "archive-installer-add-existing")
          adopt_btn.clicked_signal.emit
          phase = 9
        end
      when 9
        apply_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "post-install-apply" }
        if apply_btn
          desktop_sw = descendants(window).select(Adw::SwitchRow).find { |s| s.name == "desktop-enable-switch" }.not_nil!
          check(desktop_sw.active?, "new .desktop launcher enabled by default when adopted app has none")
          select_all = descendants(window).select(Gtk::CheckButton).find { |c| c.name == "symlink-select-all" }.not_nil!
          select_all.active = true
          apply_btn.clicked_signal.emit
          phase = 10
        end
      when 10
        next true if descendants(window).select(Gtk::Button).any? { |b| b.name == "post-install-apply" }
        manual_desktop = File.join(apps_dir, "archive-installer-manual-tool.desktop")
        check(File.file?(manual_desktop), "adopted program .desktop launcher created")
        check(File.symlink?(File.join(bin_dir, "manual-tool")), "adopted program CLI symlink created")
        check(descendants(window).select(Adw::ActionRow).any? { |r| r.name == "installed-app-manual-tool" }, "adopted program appears in Installed list")
        check(descendants(window).select(Gtk::Label).any? { |l| l.name == "installed-badge-manual-manual-tool" }, "manually added program displays Manual badge")
        check(descendants(window).select(Gtk::Label).none? { |l| l.has_css_class("status-pill") && l.text == "Installed" }, "redundant Installed badge is no longer shown")
        screenshot(window, "archive-installer-installed-manual")
        descendants(window).select(Adw::ActionRow).find { |r| r.name == "installed-app-sample-custom" }.not_nil!.activate
        phase = 11
      when 11
        check(descendants(window).select(Gtk::Button).any? { |b| b.name == "detail-remove-from-list-button" }, "detail header offers Remove button")
        check(descendants(window).select(Gtk::Button).any? { |b| b.name == "detail-uninstall-button" }, "detail header offers Uninstall button for /opt app")
        open_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "detail-open-button" }
        check(!open_btn.nil?, "detail header offers primary Open button")
        open_btn.not_nil!.clicked_signal.emit
        check(launched_apps == ["sample-custom"], "detail Open button launches the program")
        check(descendants(window).select(Adw::ActionRow).any? { |r| r.name == "detail-disk-usage-row" }, "detail view displays Disk Usage row")
        screenshot(window, "archive-installer-detail")
        # Return to list, simulate a missing .desktop launcher on manual-tool, test Health Check & Repair, then remove from list
        File.delete(File.join(apps_dir, "archive-installer-manual-tool.desktop"))
        descendants(window).select(Adw::NavigationView).find { |nv| !nv.find_page("installed-list").nil? }.not_nil!.pop_to_tag("installed-list")
        phase = 12
      when 12
        manual_row = descendants(window).select(Adw::ActionRow).find { |r| r.name == "installed-app-manual-tool" }
        if manual_row
          manual_row.activate
          phase = 13
        end
      when 13
        repair_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "detail-repair-health-button" }
        if repair_btn
          check(true, "detail view displays Health Check and Repair button for missing launcher")
          check(descendants(window).select(Gtk::Button).any? { |b| b.name == "detail-delete-app-button" }, "manually added program offers Delete App button instead of Uninstall")
          check(descendants(window).select(Gtk::Button).none? { |b| b.name == "detail-uninstall-button" }, "manually added program does not show Uninstall button")
          repair_btn.clicked_signal.emit
          phase = 14
        end
      when 14
        next true if descendants(window).select(Gtk::Button).any? { |b| b.name == "detail-repair-health-button" }
        check(true, "Health Check cleared after clicking Repair")
        remove_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "detail-remove-from-list-button" }
        if remove_btn
          remove_btn.clicked_signal.emit
          phase = 15
        end
      when 15
        confirm_btn = descendants(window).select(Gtk::Button).find { |b| b.label == "Remove" }
        if confirm_btn
          confirm_btn.clicked_signal.emit
          phase = 16
        end
      when 16
        check(store.app("manual-tool").nil?, "removed program untracked from state store")
        check(descendants(window).select(Adw::ActionRow).none? { |r| r.name == "installed-app-manual-tool" }, "removed program no longer appears in Installed list")
        check(Dir.exists?(manual_dir), "removed program files kept on disk")
        check(File.symlink?(File.join(bin_dir, "manual-tool")), "removed program CLI symlink kept intact")
        window.switch_to_tab("log")
        phase = 17
      when 17
        screenshot(window, "archive-installer-log")
        check(store.all_events.any? { |e| e.action == "added" }, "chronological log captured added existing program")
        check(store.all_events.any? { |e| e.action == "removed" }, "chronological log captured removed-from-list event")
        check(store.all_events.size >= 6, "chronological log captured all actions")
        simulate_missing_tools = true
        window.open_archive(src_ok_arc)
        phase = 18
      when 18
        err_card = descendants(window).select(Gtk::Box).find { |b| b.name == "missing-build-tools-error" }
        build_sw = descendants(window).select(Adw::SwitchRow).find { |s| s.name == "build-from-source-switch" }
        install_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "confirm-install-button" }
        recheck_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "recheck-build-tools-button" }
        if err_card && err_card.visible? && build_sw && install_btn && recheck_btn
          check(build_sw.active?, "source archive enables Build from source switch by default")
          check(install_btn.label == "Build & Install", "source archive preview shows Build & Install button")
          check(!install_btn.sensitive?, "Build & Install button is disabled when required build tools are missing")
          screenshot(window, "archive-installer-missing-tools")
          build_sw.active = false
          check(install_btn.sensitive? && install_btn.label == "Extract Anyway", "disabling source build re-enables Extract Anyway")
          build_sw.active = true
          check(!install_btn.sensitive?, "re-enabling source build blocks Build & Install again while tools are missing")
          simulate_missing_tools = false
          recheck_btn.clicked_signal.emit
          phase = 19
        end
      when 19
        err_card = descendants(window).select(Gtk::Box).find { |b| b.name == "missing-build-tools-error" }
        install_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "confirm-install-button" }
        if err_card && !err_card.visible? && install_btn && install_btn.sensitive?
          check(true, "Re-check build tools unlocks Build & Install once tools are available")
          check(descendants(window).select(Adw::ActionRow).any? { |r| r.name == "view-source-readme-row" }, "source archive preview offers View Build Instructions row")
          screenshot(window, "archive-installer-source-preview")
          install_btn.clicked_signal.emit
          phase = 20
        end
      when 20
        skip_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "post-install-skip" }
        if skip_btn
          check(File.file?(File.join(opt_root, "srcdemo", "bin", "srcdemo")), "built source archive installed cleanly via DESTDIR into opt_root")
          skip_btn.clicked_signal.emit
          window.open_archive(src_fail_arc)
          phase = 21
        end
      when 21
        entry = descendants(window).select(Adw::EntryRow).find { |e| e.name == "target-folder-entry" }
        install_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "confirm-install-button" }
        if entry && install_btn && entry.text == "faildemo" && install_btn.sensitive?
          install_btn.clicked_signal.emit
          phase = 22
        end
      when 22
        cleanup_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "build-cleanup-button" }
        keep_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "build-keep-in-opt-button" }
        if cleanup_btn && keep_btn
          hints_box = descendants(window).select(Gtk::Box).find { |b| b.name == "build-failure-hints" }
          check(!hints_box.nil? && hints_box.visible?, "failed source build shows failure diagnostic hints")
          hints_detail = descendants(window).select(Gtk::Label).find { |l| l.name == "build-failure-hints-detail" }
          check(!hints_detail.nil? && hints_detail.selectable?, "build failure diagnostic hints text is selectable")
          screenshot(window, "archive-installer-build-failed")
          cleanup_btn.clicked_signal.emit
          phase = 23
        end
      when 23
        banner = descendants(window).select(Adw::Banner).find { |b| b.name == "update-available-banner" }
        if banner && banner.revealed?
          check(banner.title.includes?("9.9.9"), "daily startup update check revealed update banner with version")
          banner.button_clicked_signal.emit
          phase = 24
        end
      when 24
        install_upd_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "update-install-button" }
        if install_upd_btn
          check(true, "update dialog opened from banner with Download & Install button")
          screenshot(window, "archive-installer-update-dialog")
          install_upd_btn.clicked_signal.emit
          phase = 25
        end
      when 25
        restart_btn = descendants(window).select(Gtk::Button).find { |b| b.name == "update-restart-button" && b.visible? }
        if restart_btn
          check(File.read(fake_appimage_path) == "updated-appimage-9.9.9", "in-app updater replaced AppImage file cleanly")
          banner = descendants(window).select(Adw::Banner).find { |b| b.name == "update-available-banner" }
          check(!banner.nil? && !banner.revealed?, "update banner hidden after update completes")
          restart_btn.clicked_signal.emit
          check(relaunched_paths == [fake_appimage_path], "Restart Now relaunched updated AppImage")
          next false
        end
      end
      true
    rescue ex
      STDERR.puts "FAIL: #{ex.message}"
      STDERR.puts ex.backtrace.join("\n")
      window.close
      exit 1
    end
  end

  window
end

exit(ArchiveInstaller::GtkRuntime.run(app))
