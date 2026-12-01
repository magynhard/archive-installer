require "libadwaita"
require "./i18n"
require "./metadata"
require "./normalizer"
require "./archive_inspector"
require "./state_store"
require "./installer"
require "./desktop_entry"
require "./symlink_manager"
require "./health_and_usage"
require "./app_launcher"
require "./gtk_async"
require "./post_install_dialog"
require "./updater"

module ArchiveInstaller
  class Window < Adw::ApplicationWindow
    include I18n

    APP_CSS = <<-CSS
      .drop-zone {
        border: 2px dashed alpha(@borders, 0.9);
        border-radius: 16px;
        background-color: alpha(@card_bg_color, 0.55);
        padding: 32px 28px;
        transition: background-color 150ms ease, border-color 150ms ease;
      }
      .drop-zone:hover,
      .drop-zone.drop-active {
        border-color: @accent_bg_color;
        background-color: alpha(@accent_bg_color, 0.12);
      }
      .icon-drop-zone {
        border: 2px dashed alpha(@borders, 0.8);
        border-radius: 12px;
        padding: 8px;
        background-color: alpha(@card_bg_color, 0.45);
      }
      .icon-drop-zone.drop-active {
        border-color: @accent_bg_color;
        background-color: alpha(@accent_bg_color, 0.16);
      }
      .icon-tile {
        padding: 6px;
        border-radius: 10px;
        border: 2px solid transparent;
      }
      .icon-tile:checked {
        border-color: @accent_bg_color;
        background-color: alpha(@accent_bg_color, 0.14);
      }
      .status-pill {
        padding: 2px 10px;
        border-radius: 999px;
        font-size: 0.85em;
        font-weight: 600;
      }
      .status-pill.ok {
        background-color: alpha(@success_bg_color, 0.18);
        color: @success_color;
      }
      .status-pill.manual {
        background-color: alpha(@accent_bg_color, 0.16);
        color: @accent_color;
      }
      .status-pill.warn {
        background-color: alpha(@warning_bg_color, 0.22);
        color: @warning_color;
      }
      .status-pill.missing {
        background-color: alpha(@error_bg_color, 0.18);
        color: @error_color;
      }
      .build-log-view {
        padding: 12px;
        border-radius: 10px;
        background-color: alpha(@card_bg_color, 0.75);
        border: 1px solid alpha(@borders, 0.7);
        font-size: 0.9em;
      }
      .build-hints-card {
        padding: 12px 14px;
        border-radius: 10px;
        background-color: alpha(@warning_bg_color, 0.16);
        border: 1px solid alpha(@warning_color, 0.35);
      }
      .build-error-card {
        padding: 12px 14px;
        border-radius: 10px;
        background-color: alpha(@error_bg_color, 0.16);
        border: 1px solid alpha(@error_color, 0.4);
      }
    CSS

    @toast_overlay = Adw::ToastOverlay.new
    @view_stack = Adw::ViewStack.new
    @switcher = Adw::ViewSwitcher.new
    @switcher_bar = Adw::ViewSwitcherBar.new
    @window_title = Adw::WindowTitle.new(APP_NAME, "")
    @header = Adw::HeaderBar.new
    @update_banner = Adw::Banner.new(title: "", use_markup: false)

    @install_nav = Adw::NavigationView.new
    @drop_zone_stack = Gtk::Stack.new
    @drop_loading_spinner = Gtk::Spinner.new
    @drop_loading_file_label = Gtk::Label.new("")
    @installed_nav = Adw::NavigationView.new
    @installed_banner = Adw::Banner.new("")
    @installed_search = Gtk::SearchEntry.new
    @installed_search_clamp = Adw::Clamp.new
    @installed_list_box = Gtk::Box.new(:vertical, 18)
    @log_list_box = Gtk::Box.new(:vertical, 12)
    @log_search = Gtk::SearchEntry.new
    @log_filter = Gtk::DropDown.new(Gtk::StringList.new([] of String), nil)
    @log_filter_keys = ["all", "installed", "overwritten", "rolled_back", "uninstalled", "backups", "integration"]

    @store : StateStore
    @installer : Installer
    @desktop_manager : DesktopEntryManager
    @symlink_manager : SymlinkManager
    @folder_opener : Proc(String, Nil)
    @app_launcher : Proc(InstalledAppRecord, Nil)
    @tool_checker : Proc(String, Bool)? = nil
    @update_runtime : RuntimeKind
    @software_center : SoftwareCenterInfo?
    @update_checker : Proc(Gio::Cancellable?, UpdateCheckResult)
    @update_installer : Proc(UpdateReleaseInfo, String, Gio::Cancellable?, Proc(UpdateProgress, Nil), String)
    @app_relauncher : Proc(String, Bool)
    @software_center_launcher : Proc(SoftwareCenterInfo, Bool)
    @auto_check_updates : Bool

    private record UnmanagedFolderPreview,
      folder : UnmanagedFolderInfo,
      display_name : String,
      exec_count : Int32,
      has_launcher : Bool,
      icon_path : String?,
      fallback_icon_path : String? = nil

    @current_archive : ArchiveInfo? = nil
    @current_install_busy = false
    @inspecting_archive = false
    @inspect_gen = 0_i64
    @inspect_cancellable : Gio::Cancellable? = nil
    @build_cancellable : Gio::Cancellable? = nil
    @update_check_cancellable : Gio::Cancellable? = nil
    @update_install_cancellable : Gio::Cancellable? = nil
    @checking_updates = false
    @pending_update : UpdateCheckResult? = nil
    @pending_build_workspace : String? = nil
    @adopting_existing = false
    @opening_integration_dialog = false
    @busy_privileged_op = false
    @selected_detail_folder : String? = nil
    @detail_size_row : Adw::ActionRow? = nil
    @storage_summary : StorageSummary? = nil
    @storage_scan_gen = 0_i64
    @closed = false

    def initialize(
      app : Gtk::Application,
      @store : StateStore = StateStore.new,
      installer : Installer? = nil,
      @desktop_manager : DesktopEntryManager = DesktopEntryManager.new,
      symlink_manager : SymlinkManager? = nil,
      folder_opener : Proc(String, Nil)? = nil,
      app_launcher : Proc(InstalledAppRecord, Nil)? = nil,
      @tool_checker : Proc(String, Bool)? = nil,
      update_runtime : RuntimeKind? = nil,
      software_center : SoftwareCenterInfo? = nil,
      software_center_override : Bool = false,
      update_checker : Proc(Gio::Cancellable?, UpdateCheckResult)? = nil,
      update_installer : Proc(UpdateReleaseInfo, String, Gio::Cancellable?, Proc(UpdateProgress, Nil), String)? = nil,
      app_relauncher : Proc(String, Bool)? = nil,
      software_center_launcher : Proc(SoftwareCenterInfo, Bool)? = nil,
      @auto_check_updates : Bool = true,
    )
      super(application: app, title: APP_NAME, default_width: 900, default_height: 700)
      set_size_request(380, 480)

      @installer = installer || Installer.new(@store)
      @symlink_manager = symlink_manager || SymlinkManager.new(@installer.runner)
      @folder_opener = folder_opener || ->(path : String) { default_open_folder(path) }
      @app_launcher = app_launcher || ->(rec : InstalledAppRecord) { launch_installed_app(rec) }
      @update_runtime = update_runtime || Updater.detect_runtime
      @software_center = if software_center_override
                           software_center
                         elsif @update_runtime.flatpak?
                           Updater.detect_software_center
                         else
                           nil
                         end
      runtime_for_check = @update_runtime
      runner_for_update = @installer.runner
      @update_checker = update_checker || ->(cancellable : Gio::Cancellable?) {
        Updater.check_for_update(runtime: runtime_for_check, cancellable: cancellable)
      }
      @update_installer = update_installer || ->(rel : UpdateReleaseInfo, target : String, cancellable : Gio::Cancellable?, on_progress : Proc(UpdateProgress, Nil)) {
        Updater.install_appimage_update(rel, target, runner: runner_for_update, cancellable: cancellable) do |prog|
          on_progress.call(prog)
        end
      }
      @app_relauncher = app_relauncher || ->(path : String) { Updater.relaunch_appimage(path) }
      @software_center_launcher = software_center_launcher || ->(sc : SoftwareCenterInfo) { Updater.launch_software_center(sc) }

      install_css
      setup_actions(app)
      build_layout
      close_request_signal.connect do
        @closed = true
        @inspect_cancellable.try(&.cancel)
        @build_cancellable.try(&.cancel)
        @update_check_cancellable.try(&.cancel)
        @update_install_cancellable.try(&.cancel)
        SourceBuilder.cleanup_workspace(@pending_build_workspace)
        @pending_build_workspace = nil
        false
      end
      refresh_installed_view
      refresh_log_view
      schedule_storage_scan
      schedule_daily_update_check
    end

    def open_archive(path : String) : Nil
      return if @current_install_busy

      @view_stack.visible_child_name = "install"
      @install_nav.pop_to_tag("drop")

      @inspect_cancellable.try(&.cancel)
      @inspect_gen += 1
      gen = @inspect_gen
      cancellable = Gio::Cancellable.new
      @inspect_cancellable = cancellable
      @inspecting_archive = true
      @drop_loading_file_label.text = File.basename(path)
      @drop_loading_spinner.spinning = true
      @drop_zone_stack.visible_child_name = "loading"

      results = Channel(ArchiveInfo | Exception).new(1)
      Fiber::ExecutionContext::Isolated.new("inspect-archive-#{gen}") do
        outcome : ArchiveInfo | Exception = begin
          ArchiveInspector.inspect(path, cancellable: cancellable)
        rescue ex : Exception
          ex
        end
        results.send(outcome)
      end

      GLib.timeout(40.milliseconds) do
        next false if @closed || gen != @inspect_gen
        select
        when outcome = results.receive
          @inspecting_archive = false
          @inspect_cancellable = nil
          @drop_loading_spinner.spinning = false
          @drop_zone_stack.visible_child_name = "idle"

          case outcome
          when ArchiveInfo
            @current_archive = outcome
            show_preview_page(outcome)
          when UnsafeArchiveError
            show_toast(translate("Unsafe archive rejected: %{reason}", reason: outcome.message || ""))
          when ArchiveError
            show_toast(translate("Could not open archive: %{reason}", reason: outcome.message || ""))
          else
            show_toast(translate("Could not open archive: %{reason}", reason: outcome.message || ""))
          end
          false
        else
          true
        end
      end
    end

    private def cancel_archive_inspection : Nil
      return unless @inspecting_archive
      @inspect_gen += 1
      @inspect_cancellable.try(&.cancel)
      @inspect_cancellable = nil
      @inspecting_archive = false
      @drop_loading_spinner.spinning = false
      @drop_zone_stack.visible_child_name = "idle"
    end

    def switch_to_tab(name : String) : Nil
      @view_stack.visible_child_name = name
    end

    def refresh_all : Nil
      @store.reload
      refresh_installed_view
      refresh_log_view
      schedule_storage_scan
      if folder = @selected_detail_folder
        if app_rec = @store.app(folder)
          show_app_detail_page(app_rec, replace: true)
        else
          @selected_detail_folder = nil
          @installed_nav.pop_to_tag("installed-list")
        end
      end
    end

    private def schedule_storage_scan : Nil
      @storage_scan_gen += 1
      gen = @storage_scan_gen
      apps = @store.apps
      backups = @installer.list_backups

      if apps.empty? && backups.empty?
        @storage_summary = StorageSummary.new({} of String => UInt64, {} of String => UInt64, 0_u64, 0_u64)
        return
      end

      ch = Channel(StorageSummary).new(1)
      Fiber::ExecutionContext::Isolated.new("storage-scan-#{gen}") do
        summary = begin
          DiskUsage.measure_all(apps, backups)
        rescue
          StorageSummary.new({} of String => UInt64, {} of String => UInt64, 0_u64, 0_u64)
        end
        ch.send(summary)
      end

      GLib.timeout(40.milliseconds) do
        next false if @closed || gen != @storage_scan_gen
        select
        when summary = ch.receive
          @storage_summary = summary
          refresh_installed_view
          if (folder = @selected_detail_folder) && (row = @detail_size_row)
            app_sz = summary.app_size(folder) || 0_u64
            bak_sz = summary.backups_size_for(@installer.list_backups(folder))
            row.subtitle = format_disk_usage_subtitle(app_sz, bak_sz)
          end
          false
        else
          true
        end
      end
    end

    private def format_disk_usage_subtitle(app_bytes : UInt64, backup_bytes : UInt64) : String
      if backup_bytes > 0
        translate(
          "%{app_size} (plus %{backup_size} in backups)",
          app_size: ArchiveInspector.format_bytes(app_bytes),
          backup_size: ArchiveInspector.format_bytes(backup_bytes)
        )
      else
        ArchiveInspector.format_bytes(app_bytes)
      end
    end

    private def install_css : Nil
      display = Gdk::Display.default
      return unless display
      provider = Gtk::CssProvider.new
      provider.load_from_string(APP_CSS)
      Gtk::StyleContext.add_provider_for_display(display, provider, Gtk::STYLE_PROVIDER_PRIORITY_APPLICATION.to_u32)
    end

    private def setup_actions(app : Gtk::Application) : Nil
      refresh_action = Gio::SimpleAction.new("refresh", nil)
      refresh_action.activate_signal.connect { refresh_all }
      add_action(refresh_action)
      app.set_accels_for_action("win.refresh", ["<Primary>r"])

      cleanup_action = Gio::SimpleAction.new("cleanup-backups", nil)
      cleanup_action.activate_signal.connect { run_expired_backup_cleanup }
      add_action(cleanup_action)

      check_updates_action = Gio::SimpleAction.new("check-updates", nil)
      check_updates_action.activate_signal.connect { handle_check_updates_action }
      add_action(check_updates_action)

      search_action = Gio::SimpleAction.new("search", nil)
      search_action.activate_signal.connect do
        case @view_stack.visible_child_name
        when "installed"
          @installed_nav.pop_to_tag("installed-list")
          @installed_search.grab_focus if @installed_search_clamp.visible?
        when "log"
          @log_search.grab_focus
        end
      end
      add_action(search_action)
      app.set_accels_for_action("win.search", ["<Primary>f"])

      about_action = Gio::SimpleAction.new("about", nil)
      about_action.activate_signal.connect { show_about_dialog }
      add_action(about_action)
      app.set_accels_for_action("win.about", ["F1"])

      close_action = Gio::SimpleAction.new("close", nil)
      close_action.activate_signal.connect { close }
      add_action(close_action)
      app.set_accels_for_action("win.close", ["<Primary>w"])
    end

    private def build_layout : Nil
      @switcher.stack = @view_stack
      @switcher.policy = :wide
      @switcher_bar.stack = @view_stack
      @switcher_bar.reveal = false

      @header.title_widget = @switcher

      menu_btn = Gtk::MenuButton.new
      menu_btn.icon_name = "archive-installer-menu-symbolic"
      menu_btn.tooltip_text = translate("Main menu")
      menu_btn.primary = true
      menu_model = Gio::Menu.new
      maintenance_section = Gio::Menu.new
      maintenance_section.append(translate("Clean Up Expired Backups"), "win.cleanup-backups")
      menu_model.append_section(nil, maintenance_section)

      app_section = Gio::Menu.new
      if !@update_runtime.flatpak? || !@software_center.nil?
        app_section.append(translate("Check for Updates"), "win.check-updates")
      end
      app_section.append(translate("About Archive Installer"), "win.about")
      app_section.append(translate("Close"), "win.close")
      menu_model.append_section(nil, app_section)
      menu_btn.menu_model = menu_model
      @header.pack_end(menu_btn)

      refresh_btn = Gtk::Button.new(icon_name: "archive-installer-refresh-symbolic")
      refresh_btn.name = "header-refresh-button"
      refresh_btn.tooltip_text = translate("Refresh View")
      refresh_btn.action_name = "win.refresh"
      @header.pack_end(refresh_btn)

      # Responsive header switcher <-> bottom bar.
      # Avoid Adw::Breakpoint.new(cond): gi-crystal calls transfer-full
      # adw_breakpoint_new without copying the boxed condition, causing a
      # double-free when BreakpointCondition#finalize runs on GC.
      breakpoint = Adw::Breakpoint.new
      breakpoint.condition = Adw::BreakpointCondition.new_length(:max_width, 600.0, :sp)
      breakpoint.apply_signal.connect do
        @header.title_widget = @window_title
        @switcher_bar.reveal = true
      end
      breakpoint.unapply_signal.connect do
        @header.title_widget = @switcher
        @switcher_bar.reveal = false
      end
      add_breakpoint(breakpoint)

      # Tab 1: Install
      @install_nav.add(build_drop_page)
      @view_stack.add_titled_with_icon(@install_nav, "install", translate("Install"), "archive-installer-install-symbolic")

      # Tab 2: Installed
      @installed_nav.add(build_installed_list_page)
      @installed_nav.popped_signal.connect do |_page|
        if @installed_nav.visible_page.try(&.tag) == "installed-list"
          @selected_detail_folder = nil
          @detail_size_row = nil
        end
      end
      @view_stack.add_titled_with_icon(@installed_nav, "installed", translate("Installed"), "archive-installer-installed-symbolic")

      # Tab 3: Log
      @view_stack.add_titled_with_icon(build_log_page, "log", translate("Log"), "archive-installer-log-symbolic")

      @update_banner.name = "update-available-banner"
      @update_banner.revealed = false
      @update_banner.button_clicked_signal.connect do
        if res = @pending_update
          open_update_dialog(res)
        end
      end

      toolbar = Adw::ToolbarView.new
      toolbar.add_top_bar(@header)
      toolbar.add_top_bar(@update_banner)
      toolbar.content = @view_stack
      toolbar.add_bottom_bar(@switcher_bar)

      @toast_overlay.child = toolbar
      self.content = @toast_overlay
    end

    # --- Tab 1: Install (Drop -> Preview -> Progress) ---

    private def build_drop_page : Adw::NavigationPage
      scroll = Gtk::ScrolledWindow.new
      scroll.hscrollbar_policy = :never

      clamp = Adw::Clamp.new
      clamp.maximum_size = 640
      clamp.margin_top = 0
      clamp.margin_bottom = 0
      clamp.margin_start = 24
      clamp.margin_end = 24
      clamp.vexpand = true
      clamp.valign = :fill

      outer = Gtk::Box.new(:vertical, 0)
      outer.valign = :fill
      outer.vexpand = true

      logo_slot = Gtk::Box.new(:vertical, 0)
      logo_slot.vexpand = true
      logo_slot.valign = :fill

      app_logo = Gtk::Image.new_from_icon_name(APP_ID)
      app_logo.name = "app-logo"
      app_logo.pixel_size = 84
      app_logo.halign = :center
      app_logo.valign = :center
      app_logo.vexpand = true
      app_logo.margin_top = 16
      app_logo.margin_bottom = 16
      app_logo.add_css_class("icon-dropshadow")
      logo_slot.append(app_logo)
      outer.append(logo_slot)

      drop_box = Gtk::Box.new(:vertical, 0)
      drop_box.name = "archive-drop-zone"
      drop_box.add_css_class("drop-zone")
      drop_box.halign = :fill
      drop_box.valign = :center
      drop_box.vexpand = false

      @drop_zone_stack.transition_type = Gtk::StackTransitionType::Crossfade
      @drop_zone_stack.transition_duration = 150_u32
      @drop_zone_stack.vhomogeneous = true

      idle_box = Gtk::Box.new(:vertical, 14)
      idle_box.valign = :center

      icon = Gtk::Image.new_from_icon_name("archive-installer-drop-symbolic")
      icon.pixel_size = 64
      icon.add_css_class("dim-label")
      idle_box.append(icon)

      title_lbl = Gtk::Label.new(translate("Drop a Linux archive here"))
      title_lbl.add_css_class("title-2")
      title_lbl.wrap = true
      title_lbl.justify = :center
      idle_box.append(title_lbl)

      desc_lbl = Gtk::Label.new(translate("Click anywhere in this area to choose a file, or right-click an archive and select Open With Archive Installer."))
      desc_lbl.add_css_class("dim-label")
      desc_lbl.wrap = true
      desc_lbl.justify = :center
      idle_box.append(desc_lbl)

      formats_lbl = Gtk::Label.new(".tar.gz · .tgz · .tar.xz · .tar.zst · .tar.bz2 · .tar · .zip")
      formats_lbl.add_css_class("caption")
      formats_lbl.add_css_class("dim-label")
      idle_box.append(formats_lbl)

      choose_btn = Gtk::Button.new(label: translate("Choose Archive…"))
      choose_btn.name = "choose-archive-button"
      choose_btn.add_css_class("suggested-action")
      choose_btn.add_css_class("pill")
      choose_btn.halign = :center
      choose_btn.margin_top = 8
      choose_btn.clicked_signal.connect { open_archive_file_dialog }
      idle_box.append(choose_btn)

      loading_box = Gtk::Box.new(:vertical, 12)
      loading_box.name = "archive-drop-loading"
      loading_box.valign = :center

      @drop_loading_spinner.set_size_request(48, 48)
      @drop_loading_spinner.halign = :center
      loading_box.append(@drop_loading_spinner)

      loading_title = Gtk::Label.new(translate("Analyzing Archive…"))
      loading_title.add_css_class("title-2")
      loading_title.wrap = true
      loading_title.justify = :center
      loading_box.append(loading_title)

      @drop_loading_file_label.add_css_class("heading")
      @drop_loading_file_label.ellipsize = Pango::EllipsizeMode::Middle
      @drop_loading_file_label.halign = :center
      loading_box.append(@drop_loading_file_label)

      loading_desc = Gtk::Label.new(translate("Reading archive contents and checking safety…"))
      loading_desc.add_css_class("dim-label")
      loading_desc.wrap = true
      loading_desc.justify = :center
      loading_box.append(loading_desc)

      cancel_inspect_btn = Gtk::Button.new(label: translate("Cancel"))
      cancel_inspect_btn.name = "cancel-inspect-button"
      cancel_inspect_btn.add_css_class("pill")
      cancel_inspect_btn.halign = :center
      cancel_inspect_btn.margin_top = 4
      cancel_inspect_btn.clicked_signal.connect { cancel_archive_inspection }
      loading_box.append(cancel_inspect_btn)

      @drop_zone_stack.add_named(idle_box, "idle")
      @drop_zone_stack.add_named(loading_box, "loading")
      @drop_zone_stack.visible_child_name = "idle"
      drop_box.append(@drop_zone_stack)

      # Click anywhere on drop area opens file dialog when idle
      click = Gtk::GestureClick.new
      click.released_signal.connect do |_n_press, _x, _y|
        next if @inspecting_archive
        open_archive_file_dialog
      end
      drop_box.add_controller(click)

      # Drag & Drop target for archives
      drop_target = Gtk::DropTarget.new(Gdk::FileList.g_type, Gdk::DragAction::Copy)
      drop_target.gtypes = [Gdk::FileList.g_type, Gio::File.g_type]
      drop_target.enter_signal.connect do |_x, _y|
        drop_box.add_css_class("drop-active")
        Gdk::DragAction::Copy
      end
      drop_target.leave_signal.connect do
        drop_box.remove_css_class("drop-active")
      end
      drop_target.drop_signal.connect do |value, _x, _y|
        drop_box.remove_css_class("drop-active")
        if path = extract_dropped_file_path(value)
          open_archive(path)
          true
        else
          false
        end
      end
      drop_box.add_controller(drop_target)

      outer.append(drop_box)

      bottom_slot = Gtk::Box.new(:vertical, 0)
      bottom_slot.vexpand = true
      bottom_slot.valign = :fill

      hint = Gtk::Label.new(translate("Archives are safely unpacked into %{root} with automatic timestamped backups on overwrite.", root: @installer.not_nil!.opt_root))
      hint.add_css_class("dim-label")
      hint.wrap = true
      hint.justify = :center
      hint.valign = :start
      hint.margin_top = 18
      hint.margin_bottom = 16
      bottom_slot.append(hint)
      outer.append(bottom_slot)

      clamp.child = outer
      scroll.child = clamp

      Adw::NavigationPage.new(child: scroll, title: translate("Install"), tag: "drop")
    end

    private def show_preview_page(info : ArchiveInfo) : Nil
      @install_nav.pop_to_tag("drop")

      installer = @installer.not_nil!
      suggested_folder = @store.suggested_folder_name(info.normalized_name)
      used_mapping = suggested_folder != info.normalized_name

      scroll = Gtk::ScrolledWindow.new
      scroll.hscrollbar_policy = :never

      clamp = Adw::Clamp.new
      clamp.maximum_size = 680
      clamp.margin_top = 20
      clamp.margin_bottom = 28
      clamp.margin_start = 20
      clamp.margin_end = 20

      body = Gtk::Box.new(:vertical, 20)

      # Conflict / info banner
      conflict_banner = Adw::Banner.new("")
      conflict_banner.revealed = false
      body.append(conflict_banner)

      # Package info group
      info_group = Adw::PreferencesGroup.new
      info_group.title = translate("Archive Information")

      file_row = Adw::ActionRow.new(use_markup: false)
      file_row.title = translate("Archive")
      file_row.subtitle = info.archive_name
      file_row.add_prefix(Gtk::Image.new_from_icon_name("archive-installer-archive-symbolic"))
      info_group.add(file_row)

      format_row = Adw::ActionRow.new(use_markup: false)
      format_row.title = translate("Format & Size")
      size_detail = "#{info.format_label} · #{ArchiveInspector.format_bytes(info.compressed_size)} → #{ArchiveInspector.format_bytes(info.uncompressed_size)}"
      if free_bytes = installer.free_space_bytes
        size_detail += " · " + translate("%{free} free", free: ArchiveInspector.format_bytes(free_bytes))
      end
      format_row.subtitle = size_detail
      info_group.add(format_row)

      if ver = info.detected_version
        ver_row = Adw::ActionRow.new(use_markup: false)
        ver_row.title = translate("Detected Version")
        ver_row.subtitle = ver
        info_group.add(ver_row)
      end

      struct_row = Adw::ActionRow.new(use_markup: false)
      struct_row.title = translate("Archive Structure")
      if root_dir = info.single_root_dir
        struct_row.subtitle = translate("Single top-level folder (%{dir}) — contents will be extracted cleanly into target", dir: root_dir)
      else
        struct_row.subtitle = translate("Flat archive (%{count} files) — target directory will be created", count: info.file_count)
      end
      info_group.add(struct_row)

      body.append(info_group)

      # Optional source-code build section when build files are detected
      build_switch : Adw::SwitchRow? = nil
      build_commands_view : Gtk::TextView? = nil
      tools_checked = true
      missing_build_tools = [] of String
      missing_tools_card : Gtk::Box? = nil
      run_tool_check : Proc(Nil)? = nil
      update_target_state_ref : Proc(Nil)? = nil

      if (src = info.source_project) && src.buildable?
        tools_checked = false
        if src.likely_source? && !src.auto_build_supported?
          warn_card = Gtk::Box.new(:vertical, 4)
          warn_card.name = "source-no-auto-build-warning"
          warn_card.add_css_class("build-hints-card")

          warn_title = Gtk::Label.new(translate("Source Code Archive Without Automatic Build"))
          warn_title.halign = :start
          warn_title.add_css_class("heading")
          warn_card.append(warn_title)

          warn_lbl = Gtk::Label.new(
            translate(
              "This archive appears to be a %{system} source-code repository with no ready-to-run Linux executables. Look for a prebuilt Linux release on the project's download page, or review the build instructions and enter custom build commands below.",
              system: src.build_system.display_name
            )
          )
          warn_lbl.halign = :start
          warn_lbl.wrap = true
          warn_lbl.selectable = true
          warn_card.append(warn_lbl)
          body.append(warn_card)
        end

        if src.has_git_lfs?
          lfs_card = Gtk::Box.new(:vertical, 4)
          lfs_card.name = "git-lfs-warning"
          lfs_card.add_css_class("build-hints-card")

          lfs_title = Gtk::Label.new(translate("Incomplete Git LFS Repository Snapshot"))
          lfs_title.halign = :start
          lfs_title.add_css_class("heading")
          lfs_card.append(lfs_title)

          lfs_lbl = Gtk::Label.new(
            translate("This archive references Git LFS files that are usually missing from downloaded repository archives. Building from source may fail — download an official release archive instead.")
          )
          lfs_lbl.halign = :start
          lfs_lbl.wrap = true
          lfs_lbl.selectable = true
          lfs_card.append(lfs_lbl)
          body.append(lfs_card)
        end

        build_group = Adw::PreferencesGroup.new
        build_group.title = translate("Source Code Build")
        build_group.description = if src.likely_source? && src.auto_build_supported?
                                    translate("This archive appears to contain source code (%{system}) rather than prebuilt binaries.", system: src.build_system.display_name)
                                  elsif src.likely_source?
                                    translate("Source code (%{system}) was detected, but this project type has no automatic /opt build recipe.", system: src.build_system.display_name)
                                  else
                                    translate("Build files (%{system}) were detected alongside existing executables. You can extract as-is or build from source.", system: src.build_system.display_name)
                                  end

        sw = Adw::SwitchRow.new(use_markup: false)
        sw.name = "build-from-source-switch"
        sw.title = translate("Build from source before installing")
        signal_parts = src.pro_reasons.dup
        unless src.contra_reasons.empty?
          signal_parts << src.contra_reasons.join(", ")
        end
        sw.subtitle = "#{src.build_system.display_name} · #{signal_parts.join(" · ")}"
        sw.active = src.likely_source? && src.auto_build_supported?
        build_switch = sw
        build_group.add(sw)

        tools_row = Adw::ActionRow.new(use_markup: false)
        tools_row.name = "build-tools-row"
        tools_row.title = translate("Build Tools")
        tools_row.subtitle = translate("Checking installed build tools…")
        tools_row.visible = sw.active?

        tools_warn_icon = Gtk::Image.new_from_icon_name("archive-installer-warning-symbolic")
        tools_warn_icon.visible = false
        tools_row.add_prefix(tools_warn_icon)

        recheck_btn = Gtk::Button.new(icon_name: "archive-installer-refresh-symbolic")
        recheck_btn.name = "recheck-build-tools-button"
        recheck_btn.tooltip_text = translate("Re-check build tools")
        recheck_btn.valign = :center
        recheck_btn.add_css_class("flat")
        tools_row.add_suffix(recheck_btn)
        build_group.add(tools_row)

        err_card = Gtk::Box.new(:vertical, 4)
        err_card.name = "missing-build-tools-error"
        err_card.add_css_class("build-error-card")
        err_card.visible = false

        err_title = Gtk::Label.new(translate("Required Build Tools Missing"))
        err_title.halign = :start
        err_title.add_css_class("heading")
        err_card.append(err_title)

        err_lbl = Gtk::Label.new("")
        err_lbl.halign = :start
        err_lbl.wrap = true
        err_lbl.selectable = true
        err_card.append(err_lbl)
        missing_tools_card = err_card

        src_info = src
        checker = @tool_checker
        check_gen = 0_i64

        do_tool_check = -> do
          check_gen += 1
          my_gen = check_gen
          tools_checked = false
          missing_build_tools = [] of String
          tools_warn_icon.visible = false
          err_card.visible = false
          tools_row.subtitle = translate("Checking installed build tools…")
          recheck_btn.sensitive = false
          update_target_state_ref.try(&.call)

          tool_ch = Channel(ToolCheckResult).new(1)
          Fiber::ExecutionContext::Isolated.new("check-build-tools-#{my_gen}") do
            res = begin
              SourceBuilder.check_tools(src_info, checker)
            rescue
              ToolCheckResult.new([] of String, [] of String)
            end
            tool_ch.send(res)
          end

          GLib.timeout(40.milliseconds) do
            next false if @closed || my_gen != check_gen
            select
            when res = tool_ch.receive
              tools_checked = true
              missing_build_tools = res.missing
              recheck_btn.sensitive = true
              if res.all_available?
                tools_warn_icon.visible = false
                err_card.visible = false
                tools_row.subtitle = translate("Available: %{tools}", tools: res.available.join(", "))
              else
                tools_warn_icon.visible = true
                tools_row.subtitle = translate("Missing required tools: %{tools}", tools: res.missing.join(", "))
                err_lbl.text = translate(
                  "Install %{tools} using your system package manager and click Re-check, or disable source building to extract the archive as-is.",
                  tools: res.missing.join(", ")
                )
                err_card.visible = sw.active?
              end
              update_target_state_ref.try(&.call)
              false
            else
              true
            end
          end
          nil
        end

        run_tool_check = do_tool_check
        recheck_btn.clicked_signal.connect { do_tool_check.call }

        unless src.readme_files.empty?
          readme_row = Adw::ActionRow.new(use_markup: false)
          readme_row.name = "view-source-readme-row"
          readme_row.title = translate("View Build Instructions")
          readme_row.subtitle = src.readme_files.first(2).join(" · ")
          readme_row.activatable = true
          readme_row.add_suffix(Gtk::Image.new_from_icon_name("go-next-symbolic"))
          readmes = src.readme_files
          readme_row.activated_signal.connect { open_source_doc_dialog(info, readmes) }
          build_group.add(readme_row)
        end

        cmd_expander = Adw::ExpanderRow.new(use_markup: false)
        cmd_expander.name = "build-commands-expander"
        cmd_expander.title = translate("Customize Build Commands")
        cmd_expander.subtitle = translate("Runs unprivileged with $PREFIX set to target folder and $STAGE for staging")
        cmd_expander.visible = sw.active?

        cmd_box = Gtk::Box.new(:vertical, 8)
        cmd_box.margin_top = 10
        cmd_box.margin_bottom = 10
        cmd_box.margin_start = 12
        cmd_box.margin_end = 12

        cmd_scroll = Gtk::ScrolledWindow.new
        cmd_scroll.set_size_request(-1, 110)

        cmd_view = Gtk::TextView.new
        cmd_view.name = "build-commands-view"
        cmd_view.editable = true
        cmd_view.monospace = true
        cmd_view.wrap_mode = Gtk::WrapMode::None
        cmd_view.add_css_class("build-log-view")
        cmd_view.buffer.text = src.default_commands
        build_commands_view = cmd_view

        cmd_scroll.child = cmd_view
        cmd_box.append(cmd_scroll)

        cmd_row = Adw::PreferencesRow.new
        cmd_row.activatable = false
        cmd_row.child = cmd_box
        cmd_expander.add_row(cmd_row)
        build_group.add(cmd_expander)

        sw.notify_signal["active"].connect do
          active = sw.active?
          tools_row.visible = active
          cmd_expander.visible = active
          err_card.visible = active && tools_checked && !missing_build_tools.empty?
        end

        body.append(build_group)
        body.append(err_card)
      elsif info.executable_candidates.empty?
        no_exec_card = Gtk::Box.new(:vertical, 4)
        no_exec_card.name = "no-executables-warning"
        no_exec_card.add_css_class("build-hints-card")

        no_exec_title = Gtk::Label.new(translate("No Linux Executables Detected"))
        no_exec_title.halign = :start
        no_exec_title.add_css_class("heading")
        no_exec_card.append(no_exec_title)

        no_exec_lbl = Gtk::Label.new(
          translate("No runnable Linux binaries were found in the root folder or bin/. This archive may contain source code, data files, or binaries for another operating system.")
        )
        no_exec_lbl.halign = :start
        no_exec_lbl.wrap = true
        no_exec_lbl.selectable = true
        no_exec_card.append(no_exec_lbl)
        body.append(no_exec_card)
      end

      # Target installation group
      target_group = Adw::PreferencesGroup.new
      target_group.title = translate("Installation Target")
      if used_mapping
        target_group.description = translate("Restored your previously customized folder name for %{norm}.", norm: info.normalized_name)
      end

      folder_entry = Adw::EntryRow.new(use_markup: false)
      folder_entry.name = "target-folder-entry"
      folder_entry.title = translate("Folder Name")
      folder_entry.text = suggested_folder
      target_group.add(folder_entry)

      path_row = Adw::ActionRow.new(use_markup: false)
      path_row.name = "target-path-row"
      path_row.title = translate("Target Directory")
      path_row.add_prefix(Gtk::Image.new_from_icon_name("archive-installer-folder-symbolic"))
      target_group.add(path_row)

      status_row = Adw::ActionRow.new(use_markup: false)
      status_row.name = "target-status-row"
      status_row.title = translate("Action")
      target_group.add(status_row)

      body.append(target_group)

      # Expandable contents preview
      contents_group = Adw::PreferencesGroup.new
      expander = Adw::ExpanderRow.new(use_markup: false)
      expander.title = translate("Archive Contents")
      expander.subtitle = translate("%{files} files in %{dirs} folders", files: info.file_count, dirs: info.dir_count)

      if !info.desktop_files.empty?
        d_row = Adw::ActionRow.new(use_markup: false)
        d_row.title = translate("Included .desktop files")
        d_row.subtitle = info.desktop_files.join(", ")
        expander.add_row(d_row)
      end

      if !info.executable_candidates.empty?
        e_row = Adw::ActionRow.new(use_markup: false)
        e_row.title = translate("Detected executables")
        e_row.subtitle = info.executable_candidates.first(10).join(", ")
        expander.add_row(e_row)
      end

      info.top_level_entries.first(15).each do |entry|
        item_row = Adw::ActionRow.new(use_markup: false)
        item_row.title = entry
        expander.add_row(item_row)
      end
      if info.top_level_entries.size > 15
        more_row = Adw::ActionRow.new(use_markup: false)
        more_row.title = translate("… and %{more} more entries", more: info.top_level_entries.size - 15)
        expander.add_row(more_row)
      end
      contents_group.add(expander)
      body.append(contents_group)

      # Action buttons
      actions_box = Gtk::Box.new(:horizontal, 12)
      actions_box.halign = :end

      cancel_btn = Gtk::Button.new(label: translate("Back"))
      cancel_btn.clicked_signal.connect { @install_nav.pop_to_tag("drop") }
      actions_box.append(cancel_btn)

      install_btn = Gtk::Button.new(label: translate("Install"))
      install_btn.name = "confirm-install-button"
      install_btn.add_css_class("suggested-action")
      install_btn.add_css_class("pill")
      actions_box.append(install_btn)

      body.append(actions_box)

      update_target_state = -> do
        raw_name = folder_entry.text.strip
        valid = Normalizer.valid_folder_name?(raw_name)
        build_mode = build_switch.try(&.active?) == true
        tools_blocked = build_mode && (!tools_checked || !missing_build_tools.empty?)
        source_extract_only = !build_mode && info.executable_candidates.empty? && (info.source_project.try(&.likely_source?) == true)
        if source_extract_only
          install_btn.remove_css_class("suggested-action")
        else
          install_btn.add_css_class("suggested-action")
        end

        if !valid
          path_row.subtitle = translate("Invalid folder name")
          status_row.subtitle = translate("Use letters, numbers, hyphens, underscores, or dots (not starting with a dot).")
          conflict_banner.revealed = false
          install_btn.sensitive = false
          install_btn.tooltip_text = nil
          install_btn.label = build_mode ? translate("Build & Install") : (source_extract_only ? translate("Extract Anyway") : translate("Install"))
        else
          target_path = installer.target_path_for(raw_name)
          path_row.subtitle = target_path
          exists = installer.target_exists?(raw_name)
          install_btn.sensitive = !@current_install_busy && !tools_blocked
          install_btn.tooltip_text = if build_mode && tools_checked && !missing_build_tools.empty?
                                       translate("Install the missing build tools before building from source.")
                                     else
                                       nil
                                     end
          if exists
            bak_name = File.basename(installer.backup_path_for(raw_name))
            status_row.subtitle = translate("Overwrite existing installation (previous version backed up to %{bak})", bak: bak_name)
            conflict_banner.title = translate("%{path} already exists — will be moved to %{bak}", path: target_path, bak: bak_name)
            conflict_banner.revealed = true
            install_btn.label = build_mode ? translate("Build & Overwrite") : translate("Overwrite")
          else
            status_row.subtitle = translate("Fresh installation into %{path}", path: target_path)
            conflict_banner.revealed = false
            install_btn.label = build_mode ? translate("Build & Install") : (source_extract_only ? translate("Extract Anyway") : translate("Install"))
          end
        end
        nil
      end

      update_target_state_ref = update_target_state
      folder_entry.notify_signal["text"].connect { update_target_state.call }
      build_switch.try(&.notify_signal["active"].connect { update_target_state.call })
      update_target_state.call
      run_tool_check.try(&.call)

      install_btn.clicked_signal.connect do
        chosen = folder_entry.text.strip
        next unless Normalizer.valid_folder_name?(chosen)
        if build_switch.try(&.active?) == true
          next if !tools_checked || !missing_build_tools.empty?
          commands_text = build_commands_view.try(&.buffer.text.strip) || ""
          start_source_build(info, chosen, commands_text)
        else
          start_installation(info, chosen)
        end
      end

      clamp.child = body
      scroll.child = clamp

      page_toolbar = Adw::ToolbarView.new
      page_header = Adw::HeaderBar.new
      page_header.show_end_title_buttons = false
      page_header.show_start_title_buttons = false
      page_toolbar.add_top_bar(page_header)
      page_toolbar.content = scroll

      page = Adw::NavigationPage.new(child: page_toolbar, title: info.display_name, tag: "preview")
      @install_nav.push(page)
    end

    private def open_source_doc_dialog(info : ArchiveInfo, readme_files : Array(String)) : Nil
      dialog = Adw::Dialog.new(
        title: translate("Build Instructions"),
        content_width: 640,
        content_height: 540
      )
      dialog_closed = false
      dialog.closed_signal.connect { dialog_closed = true }

      toolbar = Adw::ToolbarView.new
      header = Adw::HeaderBar.new
      header.show_start_title_buttons = false
      header.show_end_title_buttons = false

      close_btn = Gtk::Button.new(label: translate("Close"))
      close_btn.clicked_signal.connect { dialog.close }
      header.pack_end(close_btn)
      toolbar.add_top_bar(header)

      scroll = Gtk::ScrolledWindow.new
      scroll.vexpand = true

      text_view = Gtk::TextView.new
      text_view.editable = false
      text_view.cursor_visible = false
      text_view.monospace = true
      text_view.wrap_mode = Gtk::WrapMode::WordChar
      text_view.margin_top = 14
      text_view.margin_bottom = 14
      text_view.margin_start = 16
      text_view.margin_end = 16
      text_view.buffer.text = translate("Loading documentation…")

      scroll.child = text_view
      toolbar.content = scroll
      dialog.child = toolbar
      dialog.present(self)

      ch = Channel(String).new(1)
      archive_path = info.archive_path
      single_root = info.single_root_dir
      files = readme_files.first(2)
      Fiber::ExecutionContext::Isolated.new("read-source-docs") do
        sections = [] of String
        files.each do |rel|
          if content = SourceBuilder.extract_doc_file(archive_path, single_root, rel)
            sections << "=== #{rel} ===\n\n#{content.strip}"
          end
        end
        ch.send(sections.join("\n\n"))
      end

      GLib.timeout(40.milliseconds) do
        next false if @closed || dialog_closed
        select
        when content = ch.receive
          text_view.buffer.text = content.empty? ? translate("Could not read documentation files from archive.") : content
          false
        else
          true
        end
      end
    end

    private def start_source_build(info : ArchiveInfo, folder_name : String, commands : String, replace_page : Bool = false) : Nil
      return if @current_install_busy
      @current_install_busy = true

      SourceBuilder.cleanup_workspace(@pending_build_workspace)
      @pending_build_workspace = nil

      installer = @installer
      target_path = installer.target_path_for(folder_name)
      cancellable = Gio::Cancellable.new
      @build_cancellable = cancellable

      outer = Gtk::Box.new(:vertical, 14)
      outer.margin_top = 18
      outer.margin_bottom = 22
      outer.margin_start = 20
      outer.margin_end = 20
      outer.vexpand = true

      header_box = Gtk::Box.new(:horizontal, 14)
      header_box.valign = :center

      spinner = Gtk::Spinner.new
      spinner.spinning = true
      spinner.set_size_request(36, 36)
      spinner.valign = :center
      header_box.append(spinner)

      warn_icon = Gtk::Image.new_from_icon_name("archive-installer-warning-symbolic")
      warn_icon.pixel_size = 36
      warn_icon.valign = :center
      warn_icon.visible = false
      header_box.append(warn_icon)

      title_box = Gtk::Box.new(:vertical, 4)
      title_box.hexpand = true

      status_title = Gtk::Label.new(translate("Building %{name}…", name: folder_name))
      status_title.halign = :start
      status_title.add_css_class("title-2")
      title_box.append(status_title)

      status_subtitle = Gtk::Label.new(translate("Extracting source archive and compiling unprivileged…"))
      status_subtitle.halign = :start
      status_subtitle.wrap = true
      status_subtitle.add_css_class("dim-label")
      title_box.append(status_subtitle)

      header_box.append(title_box)
      outer.append(header_box)

      # Failure diagnostic summary (revealed only if build or install fails)
      hints_box = Gtk::Box.new(:vertical, 6)
      hints_box.name = "build-failure-hints"
      hints_box.add_css_class("build-hints-card")
      hints_box.visible = false

      failure_summary_lbl = Gtk::Label.new(
        translate("The build failed. Required build tools, development libraries/headers, or custom flags may be missing — inspect the build log below for details.")
      )
      failure_summary_lbl.halign = :start
      failure_summary_lbl.wrap = true
      failure_summary_lbl.selectable = true
      hints_box.append(failure_summary_lbl)

      hints_detail_lbl = Gtk::Label.new("")
      hints_detail_lbl.name = "build-failure-hints-detail"
      hints_detail_lbl.halign = :start
      hints_detail_lbl.wrap = true
      hints_detail_lbl.selectable = true
      hints_detail_lbl.add_css_class("caption")
      hints_detail_lbl.visible = false
      hints_box.append(hints_detail_lbl)
      outer.append(hints_box)

      # Live scrolling monospace build output
      log_scroll = Gtk::ScrolledWindow.new
      log_scroll.vexpand = true
      log_scroll.set_size_request(-1, 260)

      log_view = Gtk::TextView.new
      log_view.name = "build-output-view"
      log_view.editable = false
      log_view.cursor_visible = false
      log_view.monospace = true
      log_view.wrap_mode = Gtk::WrapMode::WordChar
      log_view.add_css_class("build-log-view")
      log_buffer = log_view.buffer
      end_mark = log_buffer.create_mark("end", log_buffer.end_iter, false)

      log_scroll.child = log_view
      outer.append(log_scroll)

      actions_box = Gtk::Box.new(:horizontal, 10)
      actions_box.halign = :end

      copy_log_btn = Gtk::Button.new(label: translate("Copy Log"))
      copy_log_btn.name = "build-copy-log-button"
      copy_log_btn.add_css_class("pill")
      copy_log_btn.clicked_signal.connect do
        if display = Gdk::Display.default
          display.clipboard.set(log_buffer.text)
          show_toast(translate("Build log copied to clipboard."))
        end
      end
      actions_box.append(copy_log_btn)

      cancel_btn = Gtk::Button.new(label: translate("Cancel"))
      cancel_btn.name = "cancel-build-button"
      cancel_btn.add_css_class("destructive-action")
      cancel_btn.add_css_class("pill")
      cancel_btn.clicked_signal.connect do
        cancel_btn.sensitive = false
        status_subtitle.text = translate("Cancelling build…")
        cancellable.cancel
      end
      actions_box.append(cancel_btn)

      outer.append(actions_box)

      clamp = Adw::Clamp.new
      clamp.maximum_size = 780
      clamp.child = outer

      page_toolbar = Adw::ToolbarView.new
      page_header = Adw::HeaderBar.new
      page_header.show_end_title_buttons = false
      page_header.show_start_title_buttons = false
      page_toolbar.add_top_bar(page_header)
      page_toolbar.content = clamp

      @install_nav.pop if replace_page
      progress_page = Adw::NavigationPage.new(child: page_toolbar, title: translate("Building"))
      progress_page.can_pop = false
      @install_nav.push(progress_page)

      chunk_ch = Channel(String).new(256)
      outcome_ch = Channel({SourceBuildOutcome, InstallResult?, Exception?}).new(1)

      Fiber::ExecutionContext::Isolated.new("source-build") do
        build_outcome = SourceBuilder.build(
          archive_path: info.archive_path,
          single_root: info.single_root_dir,
          folder_name: folder_name,
          target_path: target_path,
          commands: commands,
          cancellable: cancellable
        ) do |chunk|
          chunk_ch.send(chunk)
        end

        install_res : InstallResult? = nil
        install_err : Exception? = nil

        if build_outcome.succeeded && (src_to_install = build_outcome.install_source_dir)
          chunk_ch.send("\n==> Installing into #{target_path}...\n")
          begin
            install_res = installer.install_built_directory(info, folder_name, src_to_install)
            SourceBuilder.cleanup_workspace(build_outcome.workspace_dir)
          rescue ex : Exception
            install_err = ex
            chunk_ch.send("\n==> Installation error: #{ex.message || ex.class.name}\n")
          end
        end

        outcome_ch.send({build_outcome, install_res, install_err})
      end

      drain_chunks = -> do
        pending = String::Builder.new
        loop do
          select
          when chunk = chunk_ch.receive
            pending << chunk
          else
            break
          end
        end
        text = SourceBuilder.strip_ansi(pending.to_s)
        unless text.empty?
          iter = log_buffer.end_iter
          log_buffer.insert(iter, text, text.bytesize)
          log_view.scroll_to_mark(end_mark, 0.0, false, 0.0, 1.0)
        end
      end

      GLib.timeout(40.milliseconds) do
        drain_chunks.call
        if @closed
          cancellable.cancel
          next false
        end

        select
        when finished = outcome_ch.receive
          drain_chunks.call
          @current_install_busy = false
          @build_cancellable = nil
          progress_page.can_pop = true
          spinner.spinning = false
          spinner.visible = false

          build_outcome, install_res, install_err = finished

          if install_res
            refresh_all
            complete_page = Adw::StatusPage.new
            page_toolbar.content = complete_page
            show_install_complete_page(complete_page, install_res)
            open_post_install_dialog(install_res.app_record, is_update: install_res.overwritten)
          else
            @pending_build_workspace = build_outcome.workspace_dir unless build_outcome.workspace_dir.empty?
            warn_icon.visible = true
            cancel_btn.visible = false

            if build_outcome.cancelled
              status_title.text = translate("Build Cancelled")
              status_subtitle.text = translate("The source build was cancelled before completion.")
            elsif install_err
              was_auth_cancel = install_err.is_a?(PrivilegedError) && install_err.cancelled?
              status_title.text = was_auth_cancel ? translate("Installation Cancelled") : translate("Installation Failed")
              status_subtitle.text = install_err.message || translate("Installation failed.")
            else
              status_title.text = translate("Build Failed")
              status_subtitle.text = translate("Build exited with status %{code}.", code: build_outcome.exit_status)
              hints_box.visible = true
              unless build_outcome.hints.empty?
                hints_detail_lbl.text = build_outcome.hints.map { |h| "• #{h}" }.join("\n")
                hints_detail_lbl.visible = true
              end
            end

            retry_btn = Gtk::Button.new(label: translate("Retry Build"))
            retry_btn.name = "build-retry-button"
            retry_btn.add_css_class("pill")
            retry_btn.clicked_signal.connect do
              start_source_build(info, folder_name, commands, replace_page: true)
            end
            actions_box.append(retry_btn)

            cleanup_btn = Gtk::Button.new(label: translate("Clean Up"))
            cleanup_btn.name = "build-cleanup-button"
            cleanup_btn.add_css_class("pill")
            cleanup_btn.clicked_signal.connect do
              SourceBuilder.cleanup_workspace(@pending_build_workspace)
              @pending_build_workspace = nil
              @install_nav.pop
              show_toast(translate("Temporary build files cleaned up."))
            end
            actions_box.append(cleanup_btn)

            keep_src = build_outcome.install_source_dir || build_outcome.src_dir
            if !keep_src.empty? && Dir.exists?(keep_src)
              root_display = installer.opt_root.size <= 16 ? installer.opt_root : "/#{File.basename(installer.opt_root)}"
              keep_btn = Gtk::Button.new(label: translate("Keep in %{root}", root: root_display))
              keep_btn.name = "build-keep-in-opt-button"
              keep_btn.add_css_class("suggested-action")
              keep_btn.add_css_class("pill")
              keep_btn.tooltip_text = translate("Copy the unpacked source directory into %{path} so you can fix and finish building manually.", path: target_path)
              keep_btn.clicked_signal.connect do
                keep_btn.sensitive = false
                cleanup_btn.sensitive = false
                retry_btn.sensitive = false
                ws_to_clean = @pending_build_workspace
                kept_res : InstallResult? = nil

                run_privileged_background(
                  "keep-failed-build-#{folder_name}",
                  translate("Could not copy build directory."),
                  -> {
                    SourceBuilder.cleanup_workspace(ws_to_clean)
                    @pending_build_workspace = nil
                    refresh_all
                    if res = kept_res
                      show_kept_source_page(page_toolbar, res)
                    end
                    show_toast(translate("Saved source folder to %{path}.", path: target_path))
                  }
                ) do
                  kept_res = installer.install_built_directory(info, folder_name, keep_src)
                end

                # Re-enable buttons if privileged authorization fails or is cancelled
                GLib.timeout(200.milliseconds) do
                  next false if @closed || !@pending_build_workspace
                  unless @busy_privileged_op
                    keep_btn.sensitive = true
                    cleanup_btn.sensitive = true
                    retry_btn.sensitive = true
                    next false
                  end
                  true
                end
              end
              actions_box.append(keep_btn)
            end
          end

          false
        else
          true
        end
      end
    end

    private def show_kept_source_page(page_toolbar : Adw::ToolbarView, res : InstallResult) : Nil
      kept_page = Adw::StatusPage.new
      kept_page.icon_name = "archive-installer-folder-symbolic"
      kept_page.title = translate("Kept in %{path}", path: res.target_path)
      kept_page.description = translate("The source files were placed in %{path} so you can inspect dependencies and finish building manually.", path: res.target_path)

      kept_btns = Gtk::Box.new(:horizontal, 12)
      kept_btns.halign = :center

      open_btn = Gtk::Button.new(label: translate("Open Folder"))
      open_btn.add_css_class("suggested-action")
      open_btn.add_css_class("pill")
      open_btn.clicked_signal.connect { @folder_opener.call(res.target_path) }
      kept_btns.append(open_btn)

      done_btn = Gtk::Button.new(label: translate("Done"))
      done_btn.add_css_class("pill")
      done_btn.clicked_signal.connect { @install_nav.pop_to_tag("drop") }
      kept_btns.append(done_btn)

      kept_page.child = kept_btns
      page_toolbar.content = kept_page
    end

    private def start_installation(info : ArchiveInfo, folder_name : String) : Nil
      return if @current_install_busy
      @current_install_busy = true

      status_page = Adw::StatusPage.new
      status_page.title = translate("Installing %{name}…", name: folder_name)
      status_page.description = translate("Extracting archive safely and preparing target directory.")
      spinner = Gtk::Spinner.new
      spinner.spinning = true
      spinner.set_size_request(36, 36)
      spinner.halign = :center
      status_page.child = spinner

      page_toolbar = Adw::ToolbarView.new
      page_header = Adw::HeaderBar.new
      page_header.show_end_title_buttons = false
      page_header.show_start_title_buttons = false
      page_toolbar.add_top_bar(page_header)
      page_toolbar.content = status_page

      progress_page = Adw::NavigationPage.new(child: page_toolbar, title: translate("Installing"), tag: "progress")
      progress_page.can_pop = false
      @install_nav.push(progress_page)

      installer = @installer
      results = Channel(InstallResult | Exception).new(1)
      # Filesystem I/O needs a Crystal execution context isolated from the GTK
      # main loop thread so extraction and pkexec never block the UI.
      Fiber::ExecutionContext::Isolated.new("archive-install") do
        begin
          results.send(installer.install(info, folder_name))
        rescue ex : Exception
          results.send(ex)
        end
      end

      GLib.timeout(50.milliseconds) do
        if @closed
          false
        else
          select
          when outcome = results.receive
            @current_install_busy = false
            progress_page.can_pop = true

            if outcome.is_a?(InstallResult)
              refresh_installed_view
              refresh_log_view
              show_install_complete_page(status_page, outcome)
              open_post_install_dialog(outcome.app_record, is_update: outcome.overwritten)
            else
              was_cancelled = outcome.is_a?(PrivilegedError) && outcome.cancelled?
              error_msg = outcome.message || translate("Installation failed.")
              status_page.icon_name = "archive-installer-warning-symbolic"
              status_page.title = was_cancelled ? translate("Installation Cancelled") : translate("Installation Failed")
              status_page.description = error_msg
              back_btn = Gtk::Button.new(label: translate("Back to Archive Details"))
              back_btn.add_css_class("pill")
              back_btn.halign = :center
              back_btn.clicked_signal.connect { @install_nav.pop }
              status_page.child = back_btn
            end
            false
          else
            true
          end
        end
      end
    end

    private def show_install_complete_page(status_page : Adw::StatusPage, res : InstallResult) : Nil
      status_page.icon_name = "archive-installer-installed-symbolic"
      status_page.title = res.overwritten ? translate("Updated %{name}", name: res.app_record.display_name) : translate("Installed %{name}", name: res.app_record.display_name)

      details = [translate("Installed to %{path}", path: res.target_path)]
      if bak = res.backup_path
        details << translate("Previous version backed up to %{bak}", bak: bak)
      end
      if !res.cleaned_backups.empty?
        details << translate("Cleaned up %{count} expired backup(s) older than 7 days.", count: res.cleaned_backups.size)
      end
      status_page.description = details.join("\n")

      btn_box = Gtk::Box.new(:horizontal, 12)
      btn_box.halign = :center

      open_btn = Gtk::Button.new(label: translate("Open Folder"))
      open_btn.add_css_class("pill")
      open_btn.clicked_signal.connect { @folder_opener.not_nil!.call(res.target_path) }
      btn_box.append(open_btn)

      integrate_btn = Gtk::Button.new(label: translate("Launcher & Symlinks"))
      integrate_btn.name = "reopen-integration-button"
      integrate_btn.add_css_class("pill")
      integrate_btn.clicked_signal.connect do
        latest = @store.app(res.folder_name) || res.app_record
        open_post_install_dialog(latest, is_update: res.overwritten)
      end
      btn_box.append(integrate_btn)

      another_btn = Gtk::Button.new(label: translate("Install Another"))
      another_btn.name = "install-another-button"
      another_btn.add_css_class("suggested-action")
      another_btn.add_css_class("pill")
      another_btn.clicked_signal.connect { @install_nav.pop_to_tag("drop") }
      btn_box.append(another_btn)

      status_page.child = btn_box
    end

    private def open_post_install_dialog(
      record : InstalledAppRecord,
      is_update : Bool,
      preloaded : PostInstallScanData? = nil,
    ) : Nil
      if preloaded
        present_post_install_dialog(record, is_update, preloaded)
        return
      end

      return if @opening_integration_dialog
      @opening_integration_dialog = true

      desktop_mgr = @desktop_manager
      symlink_mgr = @symlink_manager.not_nil!
      scan_ch = Channel(PostInstallScanData?).new(1)
      Fiber::ExecutionContext::Isolated.new("scan-post-install") do
        data = begin
          PostInstallScanData.scan(record, desktop_mgr, symlink_mgr)
        rescue
          nil
        end
        scan_ch.send(data)
      end

      GLib.timeout(40.milliseconds) do
        next false if @closed
        select
        when data = scan_ch.receive
          @opening_integration_dialog = false
          if data
            present_post_install_dialog(record, is_update, data)
          else
            show_toast(translate("Could not apply integration settings."))
          end
          false
        else
          true
        end
      end
    end

    private def present_post_install_dialog(
      record : InstalledAppRecord,
      is_update : Bool,
      scan_data : PostInstallScanData,
    ) : Nil
      dialog = PostInstallDialog.new(
        record: record,
        desktop_manager: @desktop_manager,
        symlink_manager: @symlink_manager.not_nil!,
        store: @store,
        is_update: is_update,
        on_saved: ->(msg : String) {
          refresh_all
          show_toast(msg)
        },
        on_error: ->(err : String) {
          show_toast(err)
        },
        preloaded: scan_data
      )
      dialog.present(self)
    end

    # --- Tab 2: Installed Programs & Per-App History ---

    private def build_installed_list_page : Adw::NavigationPage
      outer = Gtk::Box.new(:vertical, 0)

      @installed_banner.button_label = translate("Clean Up")
      @installed_banner.revealed = false
      @installed_banner.button_clicked_signal.connect { run_expired_backup_cleanup }
      outer.append(@installed_banner)

      search_box = Gtk::Box.new(:horizontal, 10)
      search_box.margin_top = 14
      search_box.margin_bottom = 6
      search_box.margin_start = 20
      search_box.margin_end = 20

      @installed_search.name = "installed-search-entry"
      @installed_search.hexpand = true
      @installed_search.placeholder_text = translate("Search installed programs by name, folder, or version…")
      @installed_search.changed_signal.connect { refresh_installed_view }
      search_box.append(@installed_search)

      add_existing_btn = Gtk::Button.new(label: translate("Add Existing…"))
      add_existing_btn.name = "add-existing-button"
      add_existing_btn.tooltip_text = translate("Add an already installed program from disk")
      add_existing_btn.clicked_signal.connect { open_add_existing_dialog }
      search_box.append(add_existing_btn)

      @installed_search_clamp.maximum_size = 760
      @installed_search_clamp.child = search_box
      @installed_search_clamp.visible = false
      outer.append(@installed_search_clamp)

      scroll = Gtk::ScrolledWindow.new
      scroll.hscrollbar_policy = :never
      scroll.vexpand = true

      clamp = Adw::Clamp.new
      clamp.maximum_size = 760
      clamp.margin_top = 12
      clamp.margin_bottom = 28
      clamp.margin_start = 20
      clamp.margin_end = 20

      clamp.child = @installed_list_box
      scroll.child = clamp
      outer.append(scroll)

      Adw::NavigationPage.new(child: outer, title: translate("Installed"), tag: "installed-list")
    end

    private def refresh_installed_view : Nil
      clear_box(@installed_list_box)
      installer = @installer.not_nil!

      expired = installer.expired_backups
      if expired.empty?
        @installed_banner.revealed = false
      else
        @installed_banner.title = translate("%{count} backup(s) are older than 7 days and can be removed to free disk space.", count: expired.size)
        @installed_banner.revealed = true
      end

      apps = @store.apps
      @installed_search_clamp.visible = !apps.empty?

      if apps.empty?
        empty = Adw::StatusPage.new
        empty.icon_name = "archive-installer-installed-symbolic"
        empty.title = translate("No Installed Programs Yet")
        empty.description = translate("Programs you install with Archive Installer will appear here with their history and backups.")

        btn_box = Gtk::Box.new(:horizontal, 12)
        btn_box.halign = :center

        go_btn = Gtk::Button.new(label: translate("Install an Archive"))
        go_btn.add_css_class("suggested-action")
        go_btn.add_css_class("pill")
        go_btn.clicked_signal.connect { switch_to_tab("install") }
        btn_box.append(go_btn)

        add_btn = Gtk::Button.new(label: translate("Add Existing…"))
        add_btn.name = "empty-add-existing-button"
        add_btn.add_css_class("pill")
        add_btn.clicked_signal.connect { open_add_existing_dialog }
        btn_box.append(add_btn)

        empty.child = btn_box
        @installed_list_box.append(empty)
        return
      end

      query = @installed_search.text.strip.downcase
      filtered = if query.empty?
                   apps
                 else
                   apps.select do |rec|
                     haystack = [
                       rec.display_name,
                       rec.folder_name,
                       rec.normalized_name,
                       rec.target_path,
                       rec.current_version,
                       rec.last_archive,
                       rec.symlinks.join(" "),
                     ].compact.join(" ").downcase
                     haystack.includes?(query)
                   end
                 end

      if filtered.empty?
        no_match = Adw::StatusPage.new
        no_match.icon_name = "archive-installer-installed-symbolic"
        no_match.title = translate("No Matching Programs")
        no_match.description = translate("No installed programs match “%{query}”.", query: @installed_search.text.strip)
        clear_btn = Gtk::Button.new(label: translate("Clear Search"))
        clear_btn.add_css_class("pill")
        clear_btn.halign = :center
        clear_btn.clicked_signal.connect { @installed_search.text = "" }
        no_match.child = clear_btn
        @installed_list_box.append(no_match)
        return
      end

      group = Adw::PreferencesGroup.new
      group.title = translate("Installed Programs")
      if summary = @storage_summary
        if summary.total_backups_bytes > 0
          group.description = translate(
            "%{count} program(s) · %{apps_size} installed · %{backups_size} in backups",
            count: apps.size,
            apps_size: ArchiveInspector.format_bytes(summary.total_apps_bytes),
            backups_size: ArchiveInspector.format_bytes(summary.total_backups_bytes)
          )
        else
          group.description = translate(
            "%{count} program(s) · %{apps_size} installed",
            count: apps.size,
            apps_size: ArchiveInspector.format_bytes(summary.total_apps_bytes)
          )
        end
      else
        group.description = translate("Click a program to view its history, manage backups, or configure launchers and symlinks.")
      end

      filtered.each do |rec|
        health = HealthChecker.check(rec, @desktop_manager)
        backups = installer.list_backups(rec.folder_name)

        row = Adw::ActionRow.new(use_markup: false)
        row.name = "installed-app-#{rec.folder_name}"
        row.title = rec.display_name
        row.activatable = true

        subtitle_parts = [rec.target_path]
        if ver = rec.current_version
          subtitle_parts << "v#{ver}"
        end
        if (sz = @storage_summary.try(&.app_size(rec.folder_name))) && sz > 0
          subtitle_parts << ArchiveInspector.format_bytes(sz)
        end
        subtitle_parts << format_timestamp(rec.updated_at)
        row.subtitle = subtitle_parts.join(" · ")

        row.add_prefix(build_app_icon_widget(rec, 32))

        if rec.last_archive.empty?
          manual_badge = Gtk::Label.new(translate("Manual"))
          manual_badge.name = "installed-badge-manual-#{rec.folder_name}"
          manual_badge.valign = :center
          manual_badge.add_css_class("status-pill")
          manual_badge.add_css_class("manual")
          row.add_suffix(manual_badge)
        end

        if health.missing_directory?
          badge = Gtk::Label.new(translate("Missing"))
          badge.valign = :center
          badge.add_css_class("status-pill")
          badge.add_css_class("missing")
          row.add_suffix(badge)
        elsif !health.healthy?
          badge = Gtk::Label.new(translate("%{count} issue(s)", count: health.issues.size))
          badge.valign = :center
          badge.add_css_class("status-pill")
          badge.add_css_class("warn")
          row.add_suffix(badge)
        elsif !backups.empty?
          badge = Gtk::Label.new(translate("%{count} backup(s)", count: backups.size))
          badge.valign = :center
          badge.add_css_class("status-pill")
          badge.add_css_class("warn")
          row.add_suffix(badge)
        end

        chevron = Gtk::Image.new_from_icon_name("go-next-symbolic")
        chevron.valign = :center
        row.add_suffix(chevron)

        row.activated_signal.connect do
          show_app_detail_page(rec)
        end
        group.add(row)
      end

      @installed_list_box.append(group)
    end

    private def show_app_detail_page(rec : InstalledAppRecord, replace : Bool = false) : Nil
      @selected_detail_folder = rec.folder_name
      installer = @installer.not_nil!
      health = HealthChecker.check(rec, @desktop_manager)
      exists = !health.missing_directory?
      backups = installer.list_backups(rec.folder_name)
      events = @store.events_for(rec.folder_name)
      cached_app_bytes = @storage_summary.try(&.app_size(rec.folder_name))
      backup_sizes = {} of String => UInt64
      backups.each do |bak|
        if sz = @storage_summary.try(&.backup_size(bak.path))
          backup_sizes[bak.path] = sz
        end
      end
      total_bak_bytes = backup_sizes.values.sum(0_u64)

      scroll = Gtk::ScrolledWindow.new
      scroll.hscrollbar_policy = :never

      clamp = Adw::Clamp.new
      clamp.maximum_size = 760
      clamp.margin_top = 20
      clamp.margin_bottom = 28
      clamp.margin_start = 20
      clamp.margin_end = 20

      body = Gtk::Box.new(:vertical, 20)

      # Health Check section when issues are detected
      unless health.healthy?
        health_group = Adw::PreferencesGroup.new
        health_group.name = "detail-health-group"
        health_group.title = translate("Health Check")
        health_group.description = translate("Issues were detected with this installation.")

        if health.auto_repairable?
          repair_btn = Gtk::Button.new(label: translate("Repair Issues"))
          repair_btn.name = "detail-repair-health-button"
          repair_btn.valign = :center
          repair_btn.add_css_class("suggested-action")
          repair_btn.add_css_class("pill")
          repair_btn.clicked_signal.connect { repair_app_health(rec) }
          health_group.header_suffix = repair_btn
        elsif health.broken_desktop_exec? && exists
          fix_btn = Gtk::Button.new(label: translate("Fix Launcher"))
          fix_btn.name = "detail-fix-launcher-button"
          fix_btn.valign = :center
          fix_btn.add_css_class("suggested-action")
          fix_btn.add_css_class("pill")
          fix_btn.clicked_signal.connect { open_post_install_dialog(rec, is_update: true) }
          health_group.header_suffix = fix_btn
        end

        health.issues.each do |issue|
          issue_row = Adw::ActionRow.new(use_markup: false)
          issue_row.title = localized_health_issue(issue.kind)
          issue_row.subtitle = issue.target
          warn_icon = Gtk::Image.new_from_icon_name("archive-installer-warning-symbolic")
          warn_icon.add_css_class(issue.kind.missing_directory? ? "error" : "warning")
          issue_row.add_prefix(warn_icon)
          health_group.add(issue_row)
        end

        body.append(health_group)
      end

      # Header summary card
      summary_group = Adw::PreferencesGroup.new
      summary_group.title = translate("Overview")

      path_row = Adw::ActionRow.new(use_markup: false)
      path_row.title = translate("Installation Folder")
      path_row.subtitle = exists ? rec.target_path : translate("%{path} (removed externally)", path: rec.target_path)
      path_row.add_prefix(build_app_icon_widget(rec, 32))
      if exists
        open_btn = Gtk::Button.new(icon_name: "archive-installer-folder-symbolic")
        open_btn.tooltip_text = translate("Open folder")
        open_btn.valign = :center
        open_btn.add_css_class("flat")
        open_btn.clicked_signal.connect { @folder_opener.not_nil!.call(rec.target_path) }
        path_row.add_suffix(open_btn)
      end
      summary_group.add(path_row)

      if ver = rec.current_version
        ver_row = Adw::ActionRow.new(use_markup: false)
        ver_row.title = translate("Current Version")
        ver_row.subtitle = ver
        summary_group.add(ver_row)
      end

      archive_row = Adw::ActionRow.new(use_markup: false)
      archive_row.title = translate("Last Installed Archive")
      archive_row.subtitle = rec.last_archive.empty? ? translate("Added manually") : rec.last_archive
      summary_group.add(archive_row)

      dates_row = Adw::ActionRow.new(use_markup: false)
      dates_row.title = translate("Installed / Updated")
      dates_row.subtitle = "#{format_timestamp(rec.installed_at)} · #{format_timestamp(rec.updated_at)}"
      summary_group.add(dates_row)

      size_row = Adw::ActionRow.new(use_markup: false)
      size_row.name = "detail-disk-usage-row"
      size_row.title = translate("Disk Usage")
      size_row.subtitle = if app_sz = cached_app_bytes
                            format_disk_usage_subtitle(app_sz, total_bak_bytes)
                          else
                            translate("Calculating…")
                          end
      @detail_size_row = size_row
      summary_group.add(size_row)

      desktop_row = Adw::ActionRow.new(use_markup: false)
      desktop_row.title = translate("Application Launcher")
      existing_desktop = @desktop_manager.existing_desktop_file(rec.folder_name, rec.desktop_file_path)
      desktop_row.subtitle = existing_desktop || translate("Not configured")
      summary_group.add(desktop_row)

      symlink_row = Adw::ActionRow.new(use_markup: false)
      symlink_row.title = translate("CLI Symlinks")
      symlink_row.subtitle = rec.symlinks.empty? ? translate("None") : rec.symlinks.join(", ")
      summary_group.add(symlink_row)

      body.append(summary_group)

      in_opt = installer.managed_in_opt_root?(rec.target_path)

      # Actions group
      if exists
        actions_group = Adw::PreferencesGroup.new
        actions_group.title = translate("Actions")

        config_row = Adw::ActionRow.new(use_markup: false)
        config_row.name = "detail-configure-integration"
        config_row.title = translate("Configure Launcher & Symlinks")
        config_row.subtitle = translate("Edit the desktop shortcut or toggle command-line symlinks.")
        config_row.activatable = true
        config_row.add_prefix(Gtk::Image.new_from_icon_name("archive-installer-launcher-symbolic"))
        config_row.add_suffix(Gtk::Image.new_from_icon_name("go-next-symbolic"))
        config_row.activated_signal.connect { open_post_install_dialog(rec, is_update: true) }
        actions_group.add(config_row)

        body.append(actions_group)
      end

      # Backups group
      if in_opt || !backups.empty?
        backups_group = Adw::PreferencesGroup.new
        backups_group.title = translate("Backups")
        backups_group.description = if total_bak_bytes > 0
                                      translate(
                                        "Total backup size: %{size}. Backups older than 7 days are cleaned up automatically during installations.",
                                        size: ArchiveInspector.format_bytes(total_bak_bytes)
                                      )
                                    else
                                      translate("Backups older than 7 days are cleaned up automatically during installations.")
                                    end

        if backups.empty?
          no_bak = Adw::ActionRow.new(use_markup: false)
          no_bak.title = translate("No backups stored")
          no_bak.subtitle = translate("A timestamped backup will be created automatically the next time this program is overwritten.")
          backups_group.add(no_bak)
        else
          backups.each do |bak|
            b_row = Adw::ActionRow.new(use_markup: false)
            b_row.title = bak.name
            status_txt = bak.expired ? translate("Older than 7 days") : translate("Created %{date}", date: bak.created_at.to_local.to_s("%Y-%m-%d %H:%M"))
            if b_size = backup_sizes[bak.path]?
              b_row.subtitle = "#{bak.path} · #{ArchiveInspector.format_bytes(b_size)} · #{status_txt}"
            else
              b_row.subtitle = "#{bak.path} · #{status_txt}"
            end

            rollback_btn = Gtk::Button.new(icon_name: "archive-installer-rollback-symbolic")
            rollback_btn.name = "rollback-backup-#{bak.name}"
            rollback_btn.tooltip_text = translate("Restore this backup (Rollback)")
            rollback_btn.valign = :center
            rollback_btn.add_css_class("flat")
            rollback_btn.clicked_signal.connect { confirm_rollback(rec, bak) }
            b_row.add_suffix(rollback_btn)

            del_btn = Gtk::Button.new(icon_name: "archive-installer-delete-symbolic")
            del_btn.tooltip_text = translate("Delete backup")
            del_btn.valign = :center
            del_btn.add_css_class("flat")
            del_btn.clicked_signal.connect { delete_single_backup(rec, bak) }
            b_row.add_suffix(del_btn)

            backups_group.add(b_row)
          end
        end
        body.append(backups_group)
      end

      # Per-App History group
      history_group = Adw::PreferencesGroup.new
      history_group.title = translate("Program History")
      if events.empty?
        empty_ev = Adw::ActionRow.new
        empty_ev.title = translate("No history entries")
        history_group.add(empty_ev)
      else
        events.each do |ev|
          history_group.add(build_event_row(ev, show_app_name: false))
        end
      end
      body.append(history_group)

      clamp.child = body
      scroll.child = clamp

      page_toolbar = Adw::ToolbarView.new
      page_header = Adw::HeaderBar.new
      page_header.show_end_title_buttons = false
      page_header.show_start_title_buttons = false

      header_actions = Gtk::Box.new(:horizontal, 8)
      header_actions.valign = :center

      remove_btn = Gtk::Button.new
      remove_btn.name = "detail-remove-from-list-button"
      remove_btn.child = Adw::ButtonContent.new(
        icon_name: "archive-installer-unlink-symbolic",
        label: translate("Remove")
      )
      remove_btn.tooltip_text = translate("Stop tracking in Archive Installer without deleting program files, launcher, or symlinks.")
      remove_btn.add_css_class("raised")
      remove_btn.clicked_signal.connect { confirm_remove_from_list(rec) }
      header_actions.append(remove_btn)

      is_manual = rec.last_archive.empty?

      if !is_manual && in_opt
        uninstall_btn = Gtk::Button.new
        uninstall_btn.name = "detail-uninstall-button"
        uninstall_btn.child = Adw::ButtonContent.new(
          icon_name: "archive-installer-delete-symbolic",
          label: translate("Uninstall")
        )
        uninstall_btn.tooltip_text = translate("Remove installation folder, backups, desktop launcher, and symlinks.")
        uninstall_btn.add_css_class("destructive-action")
        uninstall_btn.clicked_signal.connect { confirm_uninstall(rec) }
        header_actions.append(uninstall_btn)
      elsif is_manual && installer.can_delete_manually?(rec.target_path)
        delete_btn = Gtk::Button.new
        delete_btn.name = "detail-delete-app-button"
        delete_btn.child = Adw::ButtonContent.new(
          icon_name: "archive-installer-delete-symbolic",
          label: translate("Delete App")
        )
        delete_btn.tooltip_text = translate("Delete this manually added program folder, detected launcher, and tracked symlinks.")
        delete_btn.add_css_class("destructive-action")
        delete_btn.clicked_signal.connect { confirm_manual_delete(rec) }
        header_actions.append(delete_btn)
      end

      if exists && !AppLauncher.resolve_launch_command(rec, @desktop_manager, @symlink_manager).nil?
        open_app_btn = Gtk::Button.new
        open_app_btn.name = "detail-open-button"
        open_app_btn.child = Adw::ButtonContent.new(
          icon_name: "archive-installer-open-symbolic",
          label: translate("Open")
        )
        open_app_btn.tooltip_text = translate("Launch %{name}", name: rec.display_name)
        open_app_btn.add_css_class("suggested-action")
        open_app_btn.clicked_signal.connect { @app_launcher.call(rec) }
        header_actions.append(open_app_btn)
      end

      page_header.pack_end(header_actions)
      page_toolbar.add_top_bar(page_header)
      page_toolbar.content = scroll

      page = Adw::NavigationPage.new(child: page_toolbar, title: rec.display_name)
      if @installed_nav.visible_page.try(&.tag) != "installed-list"
        @installed_nav.pop_to_tag("installed-list")
      end
      @installed_nav.push(page)
    end

    # --- Tab 3: Chronological Log ---

    private def build_log_page : Gtk::Widget
      outer = Gtk::Box.new(:vertical, 0)

      controls = Gtk::Box.new(:horizontal, 10)
      controls.margin_top = 14
      controls.margin_bottom = 8
      controls.margin_start = 20
      controls.margin_end = 20

      @log_search.hexpand = true
      @log_search.placeholder_text = translate("Filter log by program, archive, or path…")
      @log_search.changed_signal.connect { refresh_log_view }
      controls.append(@log_search)

      filter_labels = [
        translate("All Events"),
        translate("Installed"),
        translate("Overwritten"),
        translate("Rolled Back"),
        translate("Uninstalled"),
        translate("Backups"),
        translate("Integration"),
      ]
      @log_filter.model = Gtk::StringList.new(filter_labels)
      @log_filter.notify_signal["selected"].connect { refresh_log_view }
      controls.append(@log_filter)

      controls_clamp = Adw::Clamp.new
      controls_clamp.maximum_size = 760
      controls_clamp.child = controls
      outer.append(controls_clamp)

      scroll = Gtk::ScrolledWindow.new
      scroll.hscrollbar_policy = :never
      scroll.vexpand = true

      clamp = Adw::Clamp.new
      clamp.maximum_size = 760
      clamp.margin_top = 8
      clamp.margin_bottom = 28
      clamp.margin_start = 20
      clamp.margin_end = 20

      clamp.child = @log_list_box
      scroll.child = clamp
      outer.append(scroll)
      outer
    end

    private def refresh_log_view : Nil
      clear_box(@log_list_box)

      query = @log_search.text.strip.downcase
      selected_key = @log_filter_keys[@log_filter.selected.to_i]? || "all"

      events = @store.all_events.select do |ev|
        matches_filter = case selected_key
                         when "all"         then true
                         when "installed"   then ev.action == "installed" || ev.action == "added"
                         when "uninstalled" then ev.action == "uninstalled" || ev.action == "removed"
                         when "backups"     then ev.action == "backup_deleted" || ev.action == "backups_cleaned"
                         when "integration" then ev.action == "desktop_updated" || ev.action == "symlinks_updated"
                         else                    ev.action == selected_key
                         end
        next false unless matches_filter
        next true if query.empty?
        haystack = [ev.display_name, ev.folder_name, ev.target_path, ev.archive_name, ev.version, ev.details, ev.backup_path].compact.join(" ").downcase
        haystack.includes?(query)
      end

      if events.empty?
        empty = Adw::StatusPage.new
        empty.icon_name = "archive-installer-log-symbolic"
        empty.title = translate("No Log Entries")
        empty.description = query.empty? ? translate("All installations, updates, rollbacks, and removals will be logged here.") : translate("No log entries match your filter.")
        @log_list_box.append(empty)
        return
      end

      group = Adw::PreferencesGroup.new
      group.title = translate("Activity Log")
      events.each do |ev|
        group.add(build_event_row(ev, show_app_name: true))
      end
      @log_list_box.append(group)
    end

    # --- Action Helpers & Dialogs ---

    private def run_privileged_background(
      worker_name : String,
      fallback_error : String,
      on_success : Proc(Nil),
      &work : -> Nil
    ) : Nil
      return if @busy_privileged_op
      @busy_privileged_op = true

      cancelled_msg = translate("Authorization was cancelled.")
      result_ch = Channel(String?).new(1)
      Fiber::ExecutionContext::Isolated.new(worker_name) do
        err : String? = nil
        begin
          work.call
        rescue ex : PrivilegedError
          err = ex.cancelled? ? cancelled_msg : (ex.message || fallback_error)
        rescue ex
          err = ex.message || fallback_error
        end
        result_ch.send(err)
      end

      GLib.timeout(40.milliseconds) do
        next false if @closed
        select
        when err = result_ch.receive
          @busy_privileged_op = false
          if err
            show_toast(err)
          else
            on_success.call
          end
          false
        else
          true
        end
      end
    end

    private def confirm_rollback(rec : InstalledAppRecord, bak : BackupInfo) : Nil
      dialog = Adw::AlertDialog.new(
        heading: translate("Restore Backup?"),
        body: translate("Restore %{bak} to %{target}? The current version will be kept as a new backup.", bak: bak.name, target: rec.target_path)
      )
      dialog.add_response("cancel", translate("Cancel"))
      dialog.add_response("rollback", translate("Restore Backup"))
      dialog.set_response_appearance("rollback", :suggested)
      dialog.default_response = "cancel"
      dialog.close_response = "cancel"
      dialog.response_signal.connect do |response|
        next unless response == "rollback"
        installer = @installer.not_nil!
        run_privileged_background(
          "rollback-#{rec.folder_name}",
          translate("Rollback failed."),
          -> {
            refresh_all
            show_toast(translate("Restored backup %{bak} for %{name}.", bak: bak.name, name: rec.display_name))
          }
        ) do
          installer.rollback(rec.folder_name, bak)
        end
      end
      dialog.present(self)
    end

    private def delete_single_backup(rec : InstalledAppRecord, bak : BackupInfo) : Nil
      installer = @installer.not_nil!
      run_privileged_background(
        "delete-backup-#{rec.folder_name}",
        translate("Could not delete backup."),
        -> {
          refresh_all
          show_toast(translate("Deleted backup %{bak}.", bak: bak.name))
        }
      ) do
        installer.delete_backups([bak], rec.folder_name)
      end
    end

    private def run_expired_backup_cleanup : Nil
      installer = @installer.not_nil!
      expired = installer.expired_backups
      if expired.empty?
        show_toast(translate("No backups older than 7 days found."))
        return
      end

      removed_count = 0
      run_privileged_background(
        "cleanup-expired-backups",
        translate("Cleanup failed."),
        -> {
          refresh_all
          show_toast(translate("Removed %{count} expired backup(s).", count: removed_count))
        }
      ) do
        removed_count = installer.cleanup_expired_backups.size
      end
    end

    private def confirm_uninstall(rec : InstalledAppRecord) : Nil
      dialog = Adw::AlertDialog.new(
        heading: translate("Uninstall %{name}?", name: rec.display_name),
        body: translate("This removes %{path}, all associated backups, desktop launcher, and managed symlinks.", path: rec.target_path)
      )
      dialog.add_response("cancel", translate("Cancel"))
      dialog.add_response("uninstall", translate("Uninstall"))
      dialog.set_response_appearance("uninstall", :destructive)
      dialog.default_response = "cancel"
      dialog.close_response = "cancel"
      dialog.response_signal.connect do |response|
        next unless response == "uninstall"
        installer = @installer.not_nil!
        run_privileged_background(
          "uninstall-#{rec.folder_name}",
          translate("Uninstall failed."),
          -> {
            @selected_detail_folder = nil
            @installed_nav.pop_to_tag("installed-list")
            refresh_all
            show_toast(translate("Uninstalled %{name}.", name: rec.display_name))
          }
        ) do
          installer.uninstall(rec.folder_name, remove_backups: true)
        end
      end
      dialog.present(self)
    end

    private def confirm_manual_delete(rec : InstalledAppRecord) : Nil
      return if @busy_privileged_op
      @busy_privileged_op = true

      installer = @installer
      owner_ch = Channel(String?).new(1)
      Fiber::ExecutionContext::Isolated.new("check-pkg-owner") do
        owner = begin
          installer.package_manager_owner(rec.target_path)
        rescue
          nil
        end
        owner_ch.send(owner)
      end

      GLib.timeout(40.milliseconds) do
        next false if @closed
        select
        when pkg_owner = owner_ch.receive
          @busy_privileged_op = false
          present_manual_delete_dialog(rec, pkg_owner)
          false
        else
          true
        end
      end
    end

    private def present_manual_delete_dialog(rec : InstalledAppRecord, pkg_owner : String?) : Nil
      base_body = translate(
        "This program was added manually. Deleting it removes %{path}, tracked CLI symlinks, and user-writable desktop launchers. Files stored elsewhere (such as configuration, cache, or system files) may remain on disk.",
        path: rec.target_path
      )
      body = if pkg_owner
               translate(
                 "Warning: This folder appears to be managed by your system package manager (%{pkg}). Removing it via your package manager is recommended instead.",
                 pkg: pkg_owner
               ) + "\n\n" + base_body
             else
               base_body
             end

      dialog = Adw::AlertDialog.new(
        heading: translate("Delete %{name} Manually?", name: rec.display_name),
        body: body
      )
      dialog.add_response("cancel", translate("Cancel"))
      dialog.add_response("delete", translate("Delete App"))
      dialog.set_response_appearance("delete", :destructive)
      dialog.default_response = "cancel"
      dialog.close_response = "cancel"
      dialog.response_signal.connect do |response|
        next unless response == "delete"
        installer = @installer
        run_privileged_background(
          "manual-delete-#{rec.folder_name}",
          translate("Uninstall failed."),
          -> {
            @selected_detail_folder = nil
            @installed_nav.pop_to_tag("installed-list")
            refresh_all
            show_toast(translate("Deleted %{name}.", name: rec.display_name))
          }
        ) do
          installer.uninstall(rec.folder_name, remove_backups: true, remove_files: true, allow_manual_delete: true)
        end
      end
      dialog.present(self)
    end

    private def confirm_remove_from_list(rec : InstalledAppRecord) : Nil
      dialog = Adw::AlertDialog.new(
        heading: translate("Remove %{name} from List?", name: rec.display_name),
        body: translate("This removes %{name} from Archive Installer only. Program files in %{path}, desktop launchers, and CLI symlinks will not be deleted.", name: rec.display_name, path: rec.target_path)
      )
      dialog.add_response("cancel", translate("Cancel"))
      dialog.add_response("remove", translate("Remove"))
      dialog.default_response = "cancel"
      dialog.close_response = "cancel"
      dialog.response_signal.connect do |response|
        next unless response == "remove"
        begin
          @installer.not_nil!.remove_from_list(rec.folder_name)
          @selected_detail_folder = nil
          @installed_nav.pop_to_tag("installed-list")
          refresh_all
          show_toast(translate("Removed %{name} from Installed Programs.", name: rec.display_name))
        rescue ex
          show_toast(ex.message || translate("Could not remove program."))
        end
      end
      dialog.present(self)
    end

    private def open_add_existing_dialog : Nil
      installer = @installer
      symlink_mgr = @symlink_manager
      desktop_mgr = @desktop_manager

      dialog = Adw::Dialog.new(
        title: translate("Add Existing Program"),
        content_width: 560,
        content_height: 520
      )
      dialog_closed = false
      dialog.closed_signal.connect { dialog_closed = true }

      toolbar = Adw::ToolbarView.new
      header = Adw::HeaderBar.new
      header.show_start_title_buttons = false
      header.show_end_title_buttons = false

      cancel_btn = Gtk::Button.new(label: translate("Cancel"))
      cancel_btn.clicked_signal.connect { dialog.close }
      header.pack_start(cancel_btn)

      browse_btn = Gtk::Button.new(label: translate("Browse Folder…"))
      browse_btn.name = "add-existing-browse-button"
      browse_btn.add_css_class("suggested-action")
      browse_btn.clicked_signal.connect { open_existing_folder_dialog(dialog) }
      header.pack_end(browse_btn)

      toolbar.add_top_bar(header)

      scroll = Gtk::ScrolledWindow.new
      scroll.hscrollbar_policy = :never
      scroll.vexpand = true

      clamp = Adw::Clamp.new
      clamp.maximum_size = 540
      clamp.margin_top = 18
      clamp.margin_bottom = 24
      clamp.margin_start = 16
      clamp.margin_end = 16

      body = Gtk::Box.new(:vertical, 20)

      found_group = Adw::PreferencesGroup.new
      found_group.title = translate("Found in %{root}", root: installer.opt_root)
      found_group.description = translate("Select a previously installed program to add it to Archive Installer, link executables, or create a desktop launcher.")

      loading_row = Adw::ActionRow.new(use_markup: false)
      loading_row.title = translate("Scanning %{root}…", root: installer.opt_root)
      loading_spinner = Gtk::Spinner.new
      loading_spinner.spinning = true
      loading_spinner.valign = :center
      loading_row.add_prefix(loading_spinner)
      found_group.add(loading_row)
      body.append(found_group)

      other_group = Adw::PreferencesGroup.new
      other_group.title = translate("Other Location")

      browse_row = Adw::ActionRow.new(use_markup: false)
      browse_row.name = "browse-existing-folder-row"
      browse_row.title = translate("Choose Another Folder…")
      browse_row.subtitle = translate("Pick any existing program directory to track, link CLI binaries, or create a desktop launcher.")
      browse_row.activatable = true
      browse_row.add_prefix(Gtk::Image.new_from_icon_name("archive-installer-folder-symbolic"))
      browse_row.add_suffix(Gtk::Image.new_from_icon_name("go-next-symbolic"))
      browse_row.activated_signal.connect { open_existing_folder_dialog(dialog) }
      other_group.add(browse_row)
      body.append(other_group)

      clamp.child = body
      scroll.child = clamp
      toolbar.content = scroll
      dialog.child = toolbar
      dialog.present(self)

      # Scan /opt off the GTK main thread so large /opt trees never block the UI.
      results = Channel(Array(UnmanagedFolderPreview)).new(1)
      Fiber::ExecutionContext::Isolated.new("scan-unmanaged-opt") do
        previews = [] of UnmanagedFolderPreview
        begin
          unmanaged = installer.discover_unmanaged_folders(symlink_mgr)
          launcher_map = desktop_mgr.find_existing_launchers(
            unmanaged.map { |f| {f.target_path, f.folder_name} }
          )
          unmanaged.each do |folder|
            launcher_path = launcher_map[folder.target_path]?
            parsed_launcher = launcher_path ? desktop_mgr.parse_desktop_file(launcher_path) : nil
            display_name = if parsed_launcher && !parsed_launcher.name.strip.empty?
                             parsed_launcher.name.strip
                           else
                             folder.display_name
                           end
            launcher_icon = if parsed_launcher && !parsed_launcher.icon.empty?
                              desktop_mgr.resolve_desktop_icon(parsed_launcher.icon, folder.target_path)
                            end
            discovered_icon = if launcher_icon && launcher_icon.starts_with?("/")
                                nil
                              else
                                desktop_mgr.find_icons(
                                  folder.target_path,
                                  folder.folder_name,
                                  max_depth: 3,
                                  max_entries: 400
                                ).first?
                              end
            previews << UnmanagedFolderPreview.new(
              folder: folder,
              display_name: display_name,
              exec_count: folder.executable_count,
              has_launcher: !launcher_path.nil?,
              icon_path: launcher_icon || discovered_icon,
              fallback_icon_path: launcher_icon ? discovered_icon : nil
            )
          end
        rescue
        end
        results.send(previews)
      end

      GLib.timeout(40.milliseconds) do
        next false if @closed || dialog_closed
        select
        when previews = results.receive
          loading_spinner.spinning = false
          found_group.remove(loading_row)

          if previews.empty?
            empty_row = Adw::ActionRow.new(use_markup: false)
            empty_row.title = translate("No unmanaged folders found in %{root}", root: installer.opt_root)
            empty_row.subtitle = translate("Use Browse Folder to add a program from another directory.")
            found_group.add(empty_row)
          else
            previews.each do |item|
              folder = item.folder
              row = Adw::ActionRow.new(use_markup: false)
              row.name = "unmanaged-folder-#{folder.folder_name}"
              row.title = item.display_name
              row.activatable = true

              parts = [folder.target_path]
              if item.exec_count > 0
                parts << translate("%{count} executable(s)", count: item.exec_count)
              end
              if item.has_launcher
                parts << translate("Launcher found")
              end
              row.subtitle = parts.join(" · ")

              icon_img = create_icon_widget(item.icon_path, "archive-installer-folder-symbolic", 32, item.fallback_icon_path)
              row.add_prefix(icon_img)

              add_btn = Gtk::Button.new(label: translate("Add"))
              add_btn.name = "adopt-folder-#{folder.folder_name}"
              add_btn.valign = :center
              add_btn.add_css_class("pill")
              add_btn.clicked_signal.connect { adopt_existing_folder(folder.target_path, dialog) }
              row.add_suffix(add_btn)

              row.activated_signal.connect { adopt_existing_folder(folder.target_path, dialog) }
              found_group.add(row)
            end
          end
          false
        else
          true
        end
      end
    end

    private def open_existing_folder_dialog(parent_dialog : Adw::Dialog) : Nil
      file_dialog = Gtk::FileDialog.new
      file_dialog.title = translate("Choose Installed Program Folder")
      opt_root = @installer.not_nil!.opt_root
      opt_exists = begin
        Dir.exists?(opt_root)
      rescue File::Error
        false
      end
      if opt_exists
        file_dialog.initial_folder = Gio::File.new_for_path(opt_root)
      end

      GtkAsync.select_folder(file_dialog, self) do |_source, result|
        begin
          folder = file_dialog.select_folder_finish(result)
          if path = folder.try(&.path).try(&.to_s)
            adopt_existing_folder(path, parent_dialog)
          end
        rescue
          # User cancelled folder chooser
        end
      end
    end

    private def adopt_existing_folder(path : String, parent_dialog : Adw::Dialog? = nil) : Nil
      return if @adopting_existing
      @adopting_existing = true
      parent_dialog.try(&.close)

      installer = @installer.not_nil!
      desktop_mgr = @desktop_manager
      symlink_mgr = @symlink_manager.not_nil!
      fallback_error = translate("Could not add folder.")

      result_ch = Channel({InstalledAppRecord?, PostInstallScanData?, String?}).new(1)
      Fiber::ExecutionContext::Isolated.new("adopt-existing") do
        begin
          resolved_path = PrivilegedRunner.resolve_portal_host_path(path) || path
          record = installer.adopt_existing(resolved_path, desktop_mgr, symlink_mgr)
          scan_data = PostInstallScanData.scan(record, desktop_mgr, symlink_mgr)
          result_ch.send({record, scan_data, nil})
        rescue ex : ArchiveError
          result_ch.send({nil, nil, ex.message || fallback_error})
        rescue ex
          result_ch.send({nil, nil, ex.message || fallback_error})
        end
      end

      GLib.timeout(40.milliseconds) do
        next false if @closed
        select
        when outcome = result_ch.receive
          @adopting_existing = false
          record, scan_data, err = outcome
          if err
            show_toast(err)
          elsif record && scan_data
            refresh_all
            show_toast(translate("Added %{name} to Installed Programs.", name: record.display_name))
            open_post_install_dialog(record, is_update: true, preloaded: scan_data)
          end
          false
        else
          true
        end
      end
    end

    private def launch_installed_app(rec : InstalledAppRecord) : Nil
      AppLauncher.launch(rec, @desktop_manager, @symlink_manager)
      show_toast(translate("Launched %{name}.", name: rec.display_name))
    rescue ex : ArchiveError
      show_toast(translate("No executable or launcher found for %{name}.", name: rec.display_name))
    rescue ex
      show_toast(translate("Could not launch %{name}: %{reason}", name: rec.display_name, reason: ex.message || ""))
    end

    private def repair_app_health(rec : InstalledAppRecord) : Nil
      store = @store
      installer = @installer
      desktop_mgr = @desktop_manager
      repair_result : RepairResult? = nil

      run_privileged_background(
        "repair-#{rec.folder_name}",
        translate("Could not repair issues."),
        -> {
          refresh_all
          if (res = repair_result) && (!res.removed_symlinks.empty? || res.cleared_missing_desktop)
            show_toast(translate("Repaired issues for %{name}.", name: rec.display_name))
          else
            show_toast(translate("No automatically repairable issues found."))
          end
        }
      ) do
        repair_result = HealthChecker.repair(rec, store, installer, desktop_mgr)
      end
    end

    private def localized_health_issue(kind : HealthIssueKind) : String
      case kind
      when .missing_directory?    then translate("Installation folder is missing")
      when .broken_symlink?       then translate("Broken CLI symlink")
      when .missing_desktop_file? then translate("Desktop launcher file is missing")
      when .broken_desktop_exec?  then translate("Desktop launcher target is missing")
      else                             translate("Installation issue")
      end
    end

    private def open_archive_file_dialog : Nil
      dialog = Gtk::FileDialog.new
      dialog.title = translate("Choose Archive to Install")
      filter = Gtk::FileFilter.new
      filter.name = translate("Supported archives")
      Normalizer::SUPPORTED_EXTENSIONS.each do |ext|
        filter.add_pattern("*#{ext}")
      end
      dialog.default_filter = filter

      GtkAsync.open_file(dialog, self) do |_source, result|
        begin
          file = dialog.open_finish(result)
          if path = file.try(&.path).try(&.to_s)
            open_archive(path)
          end
        rescue
          # User cancelled file dialog
        end
      end
    end

    private def show_about_dialog : Nil
      about = Adw::AboutDialog.new
      about.application_name = APP_NAME
      about.application_icon = APP_ID
      about.version = VERSION
      about.developer_name = AUTHOR
      about.copyright = "© 2026 #{AUTHOR}"
      about.license_type = Gtk::License::MitX11
      about.website = "https://github.com/magynhard/archive-installer.cr"
      about.issue_url = "https://github.com/magynhard/archive-installer.cr/issues"
      about.comments = translate("Install, update, and manage Linux tar archives cleanly in /opt.")
      about.present(self)
    end

    private def show_toast(message : String) : Nil
      toast = Adw::Toast.new(message)
      toast.timeout = 4_u32
      @toast_overlay.add_toast(toast)
    end

    private def build_event_row(ev : HistoryEvent, show_app_name : Bool) : Adw::ActionRow
      row = Adw::ActionRow.new(use_markup: false)
      action_label = localized_action(ev.action)
      row.title = show_app_name ? "#{ev.display_name} — #{action_label}" : action_label

      parts = [format_timestamp(ev.timestamp), ev.target_path]
      if arc = ev.archive_name
        parts << arc
      end
      if ver = ev.version
        parts << "v#{ver}"
      end
      if bak = ev.backup_path
        parts << translate("Backup: %{name}", name: File.basename(bak))
      end
      if det = ev.details
        parts << det unless det.empty? || det == ev.target_path
      end
      row.subtitle = parts.join(" · ")
      row.add_prefix(Gtk::Image.new_from_icon_name(icon_for_action(ev.action)))
      row
    end

    private def localized_action(action : String) : String
      case action
      when "installed"        then translate("Installed")
      when "added"            then translate("Added Existing")
      when "overwritten"      then translate("Overwritten")
      when "rolled_back"      then translate("Rolled Back")
      when "uninstalled"      then translate("Uninstalled")
      when "removed"          then translate("Removed from List")
      when "backup_deleted"   then translate("Backup Deleted")
      when "backups_cleaned"  then translate("Expired Backups Cleaned")
      when "desktop_updated"  then translate("Launcher Updated")
      when "symlinks_updated" then translate("Symlinks Updated")
      else                         action
      end
    end

    private def icon_for_action(action : String) : String
      case action
      when "installed", "overwritten" then "archive-installer-install-symbolic"
      when "added"                    then "archive-installer-folder-symbolic"
      when "rolled_back"              then "archive-installer-rollback-symbolic"
      when "uninstalled", "backup_deleted", "backups_cleaned"
        "archive-installer-delete-symbolic"
      when "removed"          then "archive-installer-unlink-symbolic"
      when "desktop_updated"  then "archive-installer-launcher-symbolic"
      when "symlinks_updated" then "archive-installer-symlink-symbolic"
      else                         "archive-installer-log-symbolic"
      end
    end

    private def build_app_icon_widget(rec : InstalledAppRecord, size : Int32) : Gtk::Image
      create_icon_widget(rec.icon_path, "archive-installer-archive-symbolic", size)
    end

    private def create_icon_widget(
      icon_path : String?,
      fallback_icon : String,
      size : Int32,
      secondary_icon_path : String? = nil,
    ) : Gtk::Image
      img = resolve_image_widget(icon_path) ||
            resolve_image_widget(secondary_icon_path) ||
            Gtk::Image.new_from_icon_name(fallback_icon)
      img.pixel_size = size
      img
    end

    private def resolve_image_widget(icon_path : String?) : Gtk::Image?
      return nil unless icon_path && !icon_path.empty?
      readable_file = begin
        File.file?(icon_path) && File::Info.readable?(icon_path)
      rescue File::Error
        false
      end
      return Gtk::Image.new_from_file(icon_path) if readable_file

      if !icon_path.includes?("/") &&
         (display = Gdk::Display.default) &&
         Gtk::IconTheme.for_display(display).has_icon(icon_path)
        return Gtk::Image.new_from_icon_name(icon_path)
      end

      nil
    end

    private def extract_dropped_file_path(value : GObject::Value) : String?
      if value.g_type == Gdk::FileList.g_type
        boxed = LibGObject.g_value_get_boxed(value)
        return nil if boxed.null?
        list = Gdk::FileList.new(boxed, :none)
        list.files.each do |file|
          if path = file.path.try(&.to_s)
            return path
          end
        end
      elsif value.g_type == Gio::File.g_type
        obj = LibGObject.g_value_get_object(value)
        return nil if obj.null?
        return Gio::AbstractFile.new(obj, :none).path.try(&.to_s)
      end
      nil
    end

    private def format_timestamp(iso : String) : String
      Time.parse_rfc3339(iso).to_local.to_s("%Y-%m-%d %H:%M")
    rescue
      iso
    end

    private def default_open_folder(path : String) : Nil
      launcher = Gtk::FileLauncher.new(file: Gio::File.new_for_path(path))
      GtkAsync.launch_file(launcher, self) do |_source, result|
        begin
          launcher.launch_finish(result)
        rescue
          show_toast(translate("Could not open folder %{path}.", path: path))
        end
      end
    end

    private def schedule_daily_update_check : Nil
      return unless @auto_check_updates && @update_runtime.app_image?
      return unless Updater.check_due?(@store.last_update_check_at)
      trigger_update_check(manual: false)
    end

    def handle_check_updates_action : Nil
      if @update_runtime.flatpak?
        if sc = @software_center
          unless @software_center_launcher.call(sc)
            show_toast(translate("Could not open %{app}.", app: sc.name))
          end
        end
        return
      end

      trigger_update_check(manual: true)
    end

    def trigger_update_check(manual : Bool) : Nil
      if @checking_updates
        show_toast(translate("Checking for updates…")) if manual
        return
      end

      @checking_updates = true
      @update_check_cancellable.try(&.cancel)
      cancellable = Gio::Cancellable.new
      @update_check_cancellable = cancellable
      show_toast(translate("Checking for updates…")) if manual

      checker = @update_checker
      ch = Channel(UpdateCheckResult | Exception).new(1)
      Fiber::ExecutionContext::Isolated.new("check-updates") do
        outcome : UpdateCheckResult | Exception = begin
          checker.call(cancellable)
        rescue ex : Exception
          ex
        end
        ch.send(outcome)
      end

      GLib.timeout(40.milliseconds) do
        next false if @closed
        select
        when outcome = ch.receive
          @checking_updates = false
          @update_check_cancellable = nil
          case outcome
          when UpdateCheckResult
            @store.record_update_check rescue nil
            if outcome.update_available && (rel = outcome.release)
              @pending_update = outcome
              @update_banner.title = translate("Version %{version} is available", version: rel.version)
              @update_banner.button_label = translate("Update…")
              @update_banner.revealed = true
              open_update_dialog(outcome) if manual
            else
              @pending_update = nil
              @update_banner.revealed = false
              if manual
                show_toast(translate("Archive Installer is up to date (%{version}).", version: outcome.current_version))
              end
            end
          when Exception
            if manual && !cancellable.is_cancelled
              show_toast(translate("Could not check for updates: %{reason}", reason: outcome.message || ""))
            end
          end
          false
        else
          true
        end
      end
    end

    private def open_update_dialog(result : UpdateCheckResult) : Nil
      rel = result.release
      return unless rel

      dialog = Adw::Dialog.new
      dialog.title = translate("Update Available")
      dialog.content_width = 500
      dialog.content_height = 440

      toolbar = Adw::ToolbarView.new
      header = Adw::HeaderBar.new
      toolbar.add_top_bar(header)

      body = Gtk::Box.new(:vertical, 14)
      body.margin_top = 12
      body.margin_bottom = 18
      body.margin_start = 18
      body.margin_end = 18

      info_group = Adw::PreferencesGroup.new
      ver_row = Adw::ActionRow.new(use_markup: false)
      ver_row.title = translate("New Version")
      ver_row.subtitle = "#{result.current_version} → #{rel.version}"
      info_group.add(ver_row)

      if result.can_self_update? && (asset_name = rel.asset_name)
        pkg_row = Adw::ActionRow.new(use_markup: false)
        pkg_row.title = translate("Package")
        pkg_row.subtitle = rel.asset_size > 0 ? "#{asset_name} (#{ArchiveInspector.format_bytes(rel.asset_size)})" : asset_name
        info_group.add(pkg_row)
      end
      body.append(info_group)

      unless rel.notes.empty?
        notes_heading = Gtk::Label.new(translate("What's New"))
        notes_heading.halign = :start
        notes_heading.add_css_class("heading")
        body.append(notes_heading)

        notes_scroll = Gtk::ScrolledWindow.new
        notes_scroll.hscrollbar_policy = :never
        notes_scroll.vexpand = true
        notes_scroll.min_content_height = 130

        notes_view = Gtk::TextView.new
        notes_view.editable = false
        notes_view.cursor_visible = false
        notes_view.wrap_mode = :word_char
        notes_view.add_css_class("build-log-view")
        notes_view.buffer.text = rel.notes
        notes_scroll.child = notes_view
        body.append(notes_scroll)
      end

      progress_box = Gtk::Box.new(:vertical, 6)
      progress_box.visible = false

      status_lbl = Gtk::Label.new("")
      status_lbl.name = "update-status-label"
      status_lbl.halign = :start
      status_lbl.wrap = true
      status_lbl.add_css_class("dim-label")
      progress_box.append(status_lbl)

      progress_bar = Gtk::ProgressBar.new
      progress_bar.name = "update-progress-bar"
      progress_bar.show_text = true
      progress_box.append(progress_bar)
      body.append(progress_box)

      err_card = Gtk::Box.new(:vertical, 4)
      err_card.name = "update-error-card"
      err_card.add_css_class("build-error-card")
      err_card.visible = false
      err_lbl = Gtk::Label.new("")
      err_lbl.halign = :start
      err_lbl.wrap = true
      err_lbl.selectable = true
      err_card.append(err_lbl)
      body.append(err_card)

      btn_box = Gtk::Box.new(:horizontal, 10)
      btn_box.halign = :end
      btn_box.margin_top = 4

      if result.can_self_update? && result.appimage_path
        resolved_appimage = result.appimage_path.not_nil!
        updating = false
        updated_path : String? = nil

        cancel_btn = Gtk::Button.new(label: translate("Later"))
        cancel_btn.name = "update-cancel-button"
        cancel_btn.add_css_class("pill")

        install_btn = Gtk::Button.new(label: translate("Download & Install"))
        install_btn.name = "update-install-button"
        install_btn.add_css_class("suggested-action")
        install_btn.add_css_class("pill")

        restart_btn = Gtk::Button.new(label: translate("Restart Now"))
        restart_btn.name = "update-restart-button"
        restart_btn.add_css_class("suggested-action")
        restart_btn.add_css_class("pill")
        restart_btn.visible = false

        cancel_btn.clicked_signal.connect do
          if updating
            @update_install_cancellable.try(&.cancel)
            status_lbl.text = translate("Cancelling update…")
            cancel_btn.sensitive = false
          else
            dialog.close
          end
        end

        restart_btn.clicked_signal.connect do
          path_to_launch = (up = updated_path) ? up : resolved_appimage
          dialog.close
          @app_relauncher.call(path_to_launch)
          self.close
        end

        install_btn.clicked_signal.connect do
          next if updating
          updating = true
          dialog.can_close = false
          err_card.visible = false
          progress_box.visible = true
          progress_bar.fraction = 0.0
          progress_bar.text = "0%"
          status_lbl.text = translate("Downloading update…")
          install_btn.sensitive = false
          cancel_btn.label = translate("Cancel")

          cancellable = Gio::Cancellable.new
          @update_install_cancellable = cancellable
          installer_fn = @update_installer
          prog_ch = Channel(UpdateProgress).new(32)
          done_ch = Channel(String | Exception).new(1)

          Fiber::ExecutionContext::Isolated.new("install-appimage-update") do
            res : String | Exception = begin
              installer_fn.call(
                rel,
                resolved_appimage,
                cancellable,
                ->(prog : UpdateProgress) { prog_ch.send(prog) }
              )
            rescue ex : Exception
              ex
            end
            done_ch.send(res)
          end

          GLib.timeout(40.milliseconds) do
            next false if @closed

            loop do
              select
              when prog = prog_ch.receive
                progress_bar.fraction = prog.fraction.clamp(0.0, 1.0)
                progress_bar.text = "#{(prog.fraction.clamp(0.0, 1.0) * 100.0).round(0).to_i}%"
                status_lbl.text = case prog.stage
                                  when "downloading" then translate("Downloading update…")
                                  when "verifying"   then translate("Verifying SHA-256 checksum…")
                                  when "installing"  then translate("Installing update…")
                                  else                    prog.detail
                                  end
              else
                break
              end
            end

            select
            when outcome = done_ch.receive
              updating = false
              dialog.can_close = true
              @update_install_cancellable = nil
              cancel_btn.sensitive = true
              cancel_btn.label = translate("Later")

              case outcome
              when String
                updated_path = outcome
                @pending_update = nil
                @update_banner.revealed = false
                progress_bar.fraction = 1.0
                progress_bar.text = "100%"
                status_lbl.text = translate("Update installed. Restart Archive Installer to use version %{version}.", version: rel.version)
                install_btn.visible = false
                restart_btn.visible = true
              when Exception
                if cancellable.is_cancelled
                  progress_box.visible = false
                  install_btn.sensitive = true
                else
                  progress_box.visible = false
                  err_lbl.text = outcome.message || translate("Update failed.")
                  err_card.visible = true
                  install_btn.sensitive = true
                end
              end
              false
            else
              true
            end
          end
        end

        btn_box.append(cancel_btn)
        btn_box.append(install_btn)
        btn_box.append(restart_btn)
      else
        hint_lbl = Gtk::Label.new(translate("In-app updates are only available for the AppImage package."))
        hint_lbl.halign = :start
        hint_lbl.wrap = true
        hint_lbl.add_css_class("dim-label")
        body.append(hint_lbl)

        close_btn = Gtk::Button.new(label: translate("Close"))
        close_btn.add_css_class("pill")
        close_btn.clicked_signal.connect { dialog.close }

        open_btn = Gtk::Button.new(label: translate("Open Release Page"))
        open_btn.name = "update-open-release-button"
        open_btn.add_css_class("suggested-action")
        open_btn.add_css_class("pill")
        open_btn.clicked_signal.connect do
          open_release_uri(rel.release_url)
          dialog.close
        end

        btn_box.append(close_btn)
        btn_box.append(open_btn)
      end

      body.append(btn_box)
      toolbar.content = body
      dialog.child = toolbar
      dialog.present(self)
    end

    private def open_release_uri(url : String) : Nil
      launcher = Gtk::UriLauncher.new(url)
      GtkAsync.launch_uri(launcher, self) do |_source, result|
        begin
          launcher.launch_finish(result)
        rescue
          show_toast(translate("Could not open release page."))
        end
      end
    end

    private def clear_box(box : Gtk::Box) : Nil
      while child = box.first_child
        box.remove(child)
      end
    end
  end
end
