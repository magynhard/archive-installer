require "libadwaita"
require "./i18n"
require "./desktop_entry"
require "./symlink_manager"
require "./state_store"
require "./gtk_async"

module ArchiveInstaller
  record PostInstallScanData,
    existing_desktop : String?,
    included_desktops : Array(ParsedDesktopFile),
    discovered_icons : Array(String),
    executables : Array(ExecutableCandidate) do
    def self.scan(
      record : InstalledAppRecord,
      desktop_manager : DesktopEntryManager,
      symlink_manager : SymlinkManager,
    ) : PostInstallScanData
      PostInstallScanData.new(
        existing_desktop: desktop_manager.existing_desktop_file(record.folder_name, record.desktop_file_path),
        included_desktops: desktop_manager.find_included_desktop_files(record.target_path),
        discovered_icons: desktop_manager.find_icons(record.target_path, record.folder_name),
        executables: symlink_manager.discover_executables(record.target_path)
      )
    end
  end

  class PostInstallDialog < Adw::Dialog
    include I18n

    @desktop_manager : DesktopEntryManager
    @symlink_manager : SymlinkManager
    @store : StateStore
    @record : InstalledAppRecord
    @is_update : Bool
    @on_saved : Proc(String, Nil)
    @on_error : Proc(String, Nil)

    @existing_desktop : String?
    @included_desktops : Array(ParsedDesktopFile)
    @discovered_icons : Array(String)
    @executables : Array(ExecutableCandidate)

    @skip_btn : Gtk::Button? = nil
    @apply_btn : Gtk::Button? = nil
    @applying = false
    @dialog_closed = false

    @desktop_enabled_switch : Adw::SwitchRow? = nil
    @mode_included_check : Gtk::CheckButton? = nil
    @mode_custom_check : Gtk::CheckButton? = nil
    @included_combo : Adw::ComboRow? = nil
    @custom_form_group : Adw::PreferencesGroup? = nil
    @name_entry : Adw::EntryRow? = nil
    @exec_combo : Adw::ComboRow? = nil
    @exec_manual_entry : Adw::EntryRow? = nil
    @comment_entry : Adw::EntryRow? = nil
    @wm_class_entry : Adw::EntryRow? = nil
    @wm_class_edited = false
    @terminal_switch : Adw::SwitchRow? = nil
    @category_buttons = {} of String => Gtk::ToggleButton
    @selected_icon_path : String? = nil
    @icon_preview_image : Gtk::Image? = nil
    @icon_path_label : Gtk::Label? = nil
    @icon_tiles = {} of String => Gtk::ToggleButton

    @select_all_check : Gtk::CheckButton? = nil
    @symlink_checks = [] of {ExecutableCandidate, Gtk::CheckButton}
    @syncing_checks = false

    def initialize(
      @record : InstalledAppRecord,
      @desktop_manager : DesktopEntryManager,
      @symlink_manager : SymlinkManager,
      @store : StateStore,
      @is_update : Bool,
      @on_saved : Proc(String, Nil),
      @on_error : Proc(String, Nil),
      preloaded : PostInstallScanData? = nil,
    )
      super(
        title: translate("Desktop & CLI Integration"),
        content_width: 620,
        content_height: 680
      )

      scan = preloaded || PostInstallScanData.scan(@record, @desktop_manager, @symlink_manager)
      @existing_desktop = scan.existing_desktop
      @included_desktops = scan.included_desktops
      @discovered_icons = scan.discovered_icons
      @executables = scan.executables

      # Pre-select best icon candidate (existing record/launcher icon or first discovered icon)
      @selected_icon_path = if (rec_icon = @record.icon_path) && !rec_icon.empty?
                              rec_icon
                            elsif (desk = @existing_desktop) && (parsed = @desktop_manager.parse_desktop_file(desk)) && !parsed.icon.empty?
                              @desktop_manager.resolve_desktop_icon(parsed.icon, @record.target_path) || @discovered_icons.first?
                            else
                              @discovered_icons.first?
                            end

      closed_signal.connect { @dialog_closed = true }
      build_ui
    end

    private def build_ui : Nil
      toolbar = Adw::ToolbarView.new
      header = Adw::HeaderBar.new
      header.show_start_title_buttons = false
      header.show_end_title_buttons = false

      skip_btn = Gtk::Button.new(label: translate("Skip"))
      skip_btn.name = "post-install-skip"
      skip_btn.clicked_signal.connect { close }
      @skip_btn = skip_btn
      header.pack_start(skip_btn)

      apply_btn = Gtk::Button.new(label: translate("Apply"))
      apply_btn.name = "post-install-apply"
      apply_btn.add_css_class("suggested-action")
      apply_btn.clicked_signal.connect { apply_changes }
      @apply_btn = apply_btn
      header.pack_end(apply_btn)

      toolbar.add_top_bar(header)

      scroll = Gtk::ScrolledWindow.new
      scroll.hscrollbar_policy = :never
      scroll.vexpand = true

      clamp = Adw::Clamp.new
      clamp.maximum_size = 640
      clamp.margin_top = 18
      clamp.margin_bottom = 24
      clamp.margin_start = 16
      clamp.margin_end = 16

      body = Gtk::Box.new(:vertical, 20)
      body.append(build_desktop_section)
      body.append(build_symlink_section)

      clamp.child = body
      scroll.child = clamp
      toolbar.content = scroll
      self.child = toolbar
    end

    private def build_desktop_section : Gtk::Box
      container = Gtk::Box.new(:vertical, 12)

      group = Adw::PreferencesGroup.new
      group.title = translate("Application Launcher")
      group.description = translate("Make %{name} available in your application menu.", name: @record.display_name)

      desktop_switch = Adw::SwitchRow.new(use_markup: false)
      desktop_switch.name = "desktop-enable-switch"
      if @is_update && @existing_desktop
        desktop_switch.title = translate("Replace existing application launcher")
        desktop_switch.subtitle = translate("An existing launcher was found and will be kept unchanged unless enabled.")
        desktop_switch.active = false
      elsif !@included_desktops.empty?
        desktop_switch.title = translate("Install application launcher")
        desktop_switch.subtitle = translate("This archive includes a .desktop launcher file.")
        desktop_switch.active = true
      else
        desktop_switch.title = translate("Create application launcher")
        desktop_switch.subtitle = translate("Generate a .desktop entry in your user applications folder.")
        desktop_switch.active = !@executables.empty?
      end
      @desktop_enabled_switch = desktop_switch
      group.add(desktop_switch)

      # Mode selector when archive includes .desktop files
      mode_box = Gtk::Box.new(:vertical, 12)
      if !@included_desktops.empty?
        included_check = Gtk::CheckButton.new
        included_check.active = true
        custom_check = Gtk::CheckButton.new
        custom_check.group = included_check
        @mode_included_check = included_check
        @mode_custom_check = custom_check

        included_row = Adw::ActionRow.new(use_markup: false)
        included_row.title = translate("Use included .desktop file")
        included_row.subtitle = File.basename(@included_desktops.first.source_path)
        included_row.add_prefix(included_check)
        included_row.activatable_widget = included_check
        group.add(included_row)

        if @included_desktops.size > 1
          inc_combo = Adw::ComboRow.new(use_markup: false)
          inc_combo.title = translate("Included launcher file")
          strings = @included_desktops.map { |d| File.basename(d.source_path) }
          inc_combo.model = Gtk::StringList.new(strings)
          @included_combo = inc_combo
          group.add(inc_combo)
        end

        custom_row = Adw::ActionRow.new(use_markup: false)
        custom_row.title = translate("Create custom launcher instead")
        custom_row.subtitle = translate("Customize display name, executable, categories, and icon.")
        custom_row.add_prefix(custom_check)
        custom_row.activatable_widget = custom_check
        group.add(custom_row)
      end

      container.append(group)

      # Custom desktop entry form
      custom_group = build_custom_desktop_form
      @custom_form_group = custom_group
      mode_box.append(custom_group)
      container.append(mode_box)

      update_visibility = -> do
        enabled = desktop_switch.active?
        use_custom = @mode_custom_check ? @mode_custom_check.not_nil!.active? : true
        if combo = @included_combo
          combo.visible = enabled && !use_custom
        end
        if inc = @mode_included_check
          inc.sensitive = enabled
        end
        if cust = @mode_custom_check
          cust.sensitive = enabled
        end
        custom_group.visible = enabled && use_custom
      end

      desktop_switch.notify_signal["active"].connect { update_visibility.call }
      @mode_included_check.try(&.toggled_signal.connect { update_visibility.call })
      @mode_custom_check.try(&.toggled_signal.connect { update_visibility.call })
      update_visibility.call

      container
    end

    private def build_custom_desktop_form : Adw::PreferencesGroup
      form = Adw::PreferencesGroup.new
      form.title = translate("Launcher Details")

      existing_parsed = @existing_desktop.try { |p| @desktop_manager.parse_desktop_file(p) } || @included_desktops.first?

      name_entry = Adw::EntryRow.new
      name_entry.name = "desktop-name-entry"
      name_entry.title = translate("Display Name")
      name_entry.text = (existing_parsed && !existing_parsed.name.empty?) ? existing_parsed.name : @record.display_name
      @name_entry = name_entry
      form.add(name_entry)

      detected_wm = @desktop_manager.detect_startup_wm_class(
        @record.target_path,
        nil,
        @record.folder_name,
        existing_parsed,
        @included_desktops
      )

      if !@executables.empty?
        exec_combo = Adw::ComboRow.new(use_markup: false)
        exec_combo.title = translate("Executable")
        exec_labels = @executables.map(&.relative_path)
        exec_combo.model = Gtk::StringList.new(exec_labels)

        # Prefer existing launcher binary, then exact/prefix match on folder or WM class
        existing_exec_base = existing_parsed.try do |p|
          cmd = p.exec_line.strip.split(/\s+/, 2).first?.try(&.strip('"').strip('\''))
          cmd && !cmd.empty? ? File.basename(cmd).downcase : nil
        end
        folder_lc = @record.folder_name.downcase
        wm_lc = detected_wm.try(&.downcase)

        preferred_idx = (existing_exec_base ? @executables.index { |e| e.name.downcase == existing_exec_base } : nil) ||
                        @executables.index { |e| e.name.downcase == folder_lc } ||
                        (wm_lc ? @executables.index { |e| e.name.downcase == wm_lc } : nil) ||
                        @executables.index { |e| e.name.downcase.starts_with?(folder_lc) || folder_lc.starts_with?(e.name.downcase) } ||
                        @executables.index { |e| e.name.downcase.includes?(folder_lc) } ||
                        0
        exec_combo.selected = preferred_idx.to_u32
        @exec_combo = exec_combo
        form.add(exec_combo)
      else
        manual = Adw::EntryRow.new(use_markup: false)
        manual.title = translate("Executable Path")
        manual.text = File.join(@record.target_path, @record.folder_name)
        @exec_manual_entry = manual
        form.add(manual)
      end

      initial_exec = if combo = @exec_combo
                       (@executables[combo.selected.to_i]? || @executables.first).full_path
                     else
                       @exec_manual_entry.try(&.text)
                     end
      initial_wm = @desktop_manager.detect_startup_wm_class(
        @record.target_path,
        initial_exec,
        @record.folder_name,
        existing_parsed,
        @included_desktops
      ) || ""

      wm_class_entry = Adw::EntryRow.new(use_markup: false)
      wm_class_entry.name = "desktop-wm-class-entry"
      wm_class_entry.title = translate("Window Class (StartupWMClass)")
      wm_class_entry.tooltip_text = translate("Matches running windows to this launcher icon in the taskbar and dock.")
      wm_class_entry.text = initial_wm
      @wm_class_entry = wm_class_entry
      wm_class_entry.changed_signal.connect do
        @wm_class_edited = true
      end
      if combo = @exec_combo
        combo.notify_signal["selected"].connect do
          next if @wm_class_edited
          selected_exec = (@executables[combo.selected.to_i]? || @executables.first).full_path
          updated_wm = @desktop_manager.detect_startup_wm_class(@record.target_path, selected_exec, @record.folder_name, existing_parsed, @included_desktops) || ""
          wm_class_entry.text = updated_wm
          @wm_class_edited = false
        end
      end
      form.add(wm_class_entry)

      comment_entry = Adw::EntryRow.new(use_markup: false)
      comment_entry.title = translate("Description (optional)")
      comment_entry.text = existing_parsed ? existing_parsed.comment : ""
      @comment_entry = comment_entry
      form.add(comment_entry)

      terminal_switch = Adw::SwitchRow.new
      terminal_switch.title = translate("Run in Terminal")
      terminal_switch.active = existing_parsed ? existing_parsed.terminal : false
      @terminal_switch = terminal_switch
      form.add(terminal_switch)

      # Categories selector row
      cat_box = Gtk::Box.new(:vertical, 8)
      cat_box.margin_top = 10
      cat_box.margin_bottom = 10
      cat_box.margin_start = 12
      cat_box.margin_end = 12

      cat_label = Gtk::Label.new(translate("Categories"))
      cat_label.halign = :start
      cat_label.add_css_class("heading")
      cat_box.append(cat_label)

      cat_flow = Gtk::FlowBox.new
      cat_flow.selection_mode = :none
      cat_flow.row_spacing = 6
      cat_flow.column_spacing = 6
      cat_flow.homogeneous = false

      initial_cats = if existing_parsed && !existing_parsed.categories.empty?
                       existing_parsed.categories.to_set
                     else
                       Set{"Utility"}
                     end

      DesktopEntryManager::STANDARD_CATEGORIES.each do |cat|
        btn = Gtk::ToggleButton.new(label: localized_category(cat))
        btn.add_css_class("pill")
        btn.active = initial_cats.includes?(cat)
        @category_buttons[cat] = btn
        cat_flow.insert(btn, -1)
      end

      cat_box.append(cat_flow)
      cat_row = Adw::PreferencesRow.new
      cat_row.activatable = false
      cat_row.child = cat_box
      form.add(cat_row)

      # Icon picker & drop zone row
      form.add(build_icon_picker_row)

      form
    end

    private def build_icon_picker_row : Adw::PreferencesRow
      icon_container = Gtk::Box.new(:vertical, 10)
      icon_container.margin_top = 12
      icon_container.margin_bottom = 12
      icon_container.margin_start = 12
      icon_container.margin_end = 12

      header_box = Gtk::Box.new(:horizontal, 12)
      preview_frame = Gtk::Box.new(:horizontal, 8)
      preview_frame.add_css_class("icon-drop-zone")
      preview_frame.margin_end = 4

      preview_img = Gtk::Image.new
      preview_img.pixel_size = 48
      @icon_preview_image = preview_img
      preview_frame.append(preview_img)

      # Allow drag & drop of a custom icon file onto the icon preview box
      icon_drop = Gtk::DropTarget.new(Gdk::FileList.g_type, Gdk::DragAction::Copy)
      icon_drop.gtypes = [Gdk::FileList.g_type, Gio::File.g_type]
      icon_drop.enter_signal.connect do |_x, _y|
        preview_frame.add_css_class("drop-active")
        Gdk::DragAction::Copy
      end
      icon_drop.leave_signal.connect do
        preview_frame.remove_css_class("drop-active")
      end
      icon_drop.drop_signal.connect do |value, _x, _y|
        preview_frame.remove_css_class("drop-active")
        if path = extract_dropped_file_path(value)
          select_icon(path)
          true
        else
          false
        end
      end
      preview_frame.add_controller(icon_drop)

      info_box = Gtk::Box.new(:vertical, 4)
      info_box.hexpand = true
      info_box.valign = :center

      title_lbl = Gtk::Label.new(translate("Icon"))
      title_lbl.halign = :start
      title_lbl.add_css_class("heading")
      info_box.append(title_lbl)

      path_lbl = Gtk::Label.new
      path_lbl.halign = :start
      path_lbl.ellipsize = Pango::EllipsizeMode::Start
      path_lbl.add_css_class("dim-label")
      path_lbl.add_css_class("caption")
      @icon_path_label = path_lbl
      info_box.append(path_lbl)

      drop_hint = Gtk::Label.new(translate("Choose a detected icon below, browse, or drag & drop an image onto the preview."))
      drop_hint.halign = :start
      drop_hint.wrap = true
      drop_hint.add_css_class("dim-label")
      drop_hint.add_css_class("caption")
      info_box.append(drop_hint)

      btn_box = Gtk::Box.new(:horizontal, 6)
      btn_box.valign = :center

      browse_btn = Gtk::Button.new(label: translate("Browse…"))
      browse_btn.clicked_signal.connect { open_icon_file_dialog }
      btn_box.append(browse_btn)

      clear_btn = Gtk::Button.new(icon_name: "archive-installer-delete-symbolic")
      clear_btn.tooltip_text = translate("Clear icon")
      clear_btn.add_css_class("flat")
      clear_btn.clicked_signal.connect { select_icon(nil) }
      btn_box.append(clear_btn)

      header_box.append(preview_frame)
      header_box.append(info_box)
      header_box.append(btn_box)
      icon_container.append(header_box)

      if !@discovered_icons.empty?
        flow = Gtk::FlowBox.new
        flow.selection_mode = :none
        flow.row_spacing = 6
        flow.column_spacing = 6
        flow.max_children_per_line = 6

        @discovered_icons.each do |icon_file|
          tile = Gtk::ToggleButton.new
          tile.add_css_class("flat")
          tile.add_css_class("icon-tile")
          tile.tooltip_text = icon_file.sub("#{@record.target_path}/", "")
          img = Gtk::Image.new_from_file(icon_file)
          img.pixel_size = 36
          tile.child = img
          @icon_tiles[icon_file] = tile
          tile.toggled_signal.connect do
            if tile.active? && @selected_icon_path != icon_file
              select_icon(icon_file)
            end
          end
          flow.insert(tile, -1)
        end
        icon_container.append(flow)
      end

      update_icon_preview

      row = Adw::PreferencesRow.new
      row.activatable = false
      row.child = icon_container
      row
    end

    private def build_symlink_section : Adw::PreferencesGroup
      group = Adw::PreferencesGroup.new
      group.title = translate("Command-Line Symlinks")
      group.description = translate("Create symlinks in %{dir} for executables in the main folder or bin/.", dir: @symlink_manager.bin_dir)

      if @executables.empty?
        empty_row = Adw::ActionRow.new
        empty_row.title = translate("No executables detected")
        empty_row.subtitle = translate("No executable files were found directly in the install directory or bin/.")
        group.add(empty_row)
        return group
      end

      select_all = Gtk::CheckButton.new
      select_all.name = "symlink-select-all"
      @select_all_check = select_all

      all_row = Adw::ActionRow.new
      all_row.title = translate("Select all executables")
      all_row.subtitle = translate("Toggle all available command-line binaries at once.")
      all_row.add_prefix(select_all)
      all_row.activatable_widget = select_all
      group.add(all_row)

      @executables.each do |candidate|
        check = Gtk::CheckButton.new
        check.name = "symlink-check-#{candidate.name}"
        check.active = candidate.already_linked || @record.symlinks.includes?(candidate.symlink_path)
        check.sensitive = !candidate.blocked_by_other

        row = Adw::ActionRow.new(use_markup: false)
        row.title = candidate.name
        if candidate.blocked_by_other
          row.subtitle = translate("%{rel} — blocked by an existing file at %{link}", rel: candidate.relative_path, link: candidate.symlink_path)
          row.sensitive = false
        else
          row.subtitle = "#{candidate.relative_path} → #{candidate.symlink_path}"
        end
        row.add_prefix(check)
        row.activatable_widget = check unless candidate.blocked_by_other
        group.add(row)

        @symlink_checks << {candidate, check}
        check.toggled_signal.connect { refresh_select_all_state }
      end

      select_all.toggled_signal.connect do
        next if @syncing_checks
        @syncing_checks = true
        target_state = select_all.active?
        select_all.inconsistent = false
        @symlink_checks.each do |candidate, check|
          next if candidate.blocked_by_other
          check.active = target_state
        end
        @syncing_checks = false
      end

      refresh_select_all_state
      group
    end

    private def refresh_select_all_state : Nil
      return if @syncing_checks
      parent = @select_all_check
      return unless parent

      selectable = @symlink_checks.reject { |cand, _| cand.blocked_by_other }
      return if selectable.empty?

      checked_count = selectable.count { |_, check| check.active? }
      @syncing_checks = true
      if checked_count == 0
        parent.inconsistent = false
        parent.active = false
      elsif checked_count == selectable.size
        parent.inconsistent = false
        parent.active = true
      else
        parent.inconsistent = true
      end
      @syncing_checks = false
    end

    private def select_icon(path : String?) : Nil
      @selected_icon_path = path
      update_icon_preview
    end

    private def update_icon_preview : Nil
      if img = @icon_preview_image
        if (path = @selected_icon_path) && !path.empty?
          if File.file?(path)
            img.from_file = path
          elsif !path.includes?("/")
            img.icon_name = path
          else
            img.icon_name = "archive-installer-launcher-symbolic"
          end
        else
          img.icon_name = "archive-installer-launcher-symbolic"
        end
      end

      if lbl = @icon_path_label
        if (path = @selected_icon_path) && !path.empty?
          lbl.text = path
        else
          lbl.text = translate("No icon selected")
        end
      end

      @icon_tiles.each do |tile_path, tile|
        desired = (tile_path == @selected_icon_path)
        tile.active = desired if tile.active? != desired
      end
    end

    private def open_icon_file_dialog : Nil
      dialog = Gtk::FileDialog.new
      dialog.title = translate("Choose Icon Image")
      filter = Gtk::FileFilter.new
      filter.name = translate("Image files")
      filter.add_suffix("svg")
      filter.add_suffix("png")
      filter.add_suffix("ico")
      filter.add_suffix("xpm")
      dialog.default_filter = filter

      parent_win = root.as?(Gtk::Window)
      GtkAsync.open_file(dialog, parent_win) do |_source, result|
        begin
          file = dialog.open_finish(result)
          if path = file.try(&.path).try(&.to_s)
            select_icon(path)
          end
        rescue
          # User cancelled file dialog
        end
      end
    end

    private def apply_changes : Nil
      return if @applying
      @applying = true
      @apply_btn.try(&.sensitive = false)
      @skip_btn.try(&.sensitive = false)
      self.can_close = false

      # Capture all widget state on the GTK main thread before running I/O and
      # pkexec off-thread so the UI never freezes during authorization.
      record = @record
      desktop_mgr = @desktop_manager
      symlink_mgr = @symlink_manager
      store = @store

      desktop_enabled = @desktop_enabled_switch.try(&.active?) == true
      use_included = !@included_desktops.empty? && (@mode_included_check.try(&.active?) == true)
      chosen_included = if use_included
                          idx = @included_combo ? @included_combo.not_nil!.selected.to_i : 0
                          @included_desktops[idx]? || @included_desktops.first
                        end
      fallback_exec = @executables.first?.try(&.full_path)
      fallback_icon = @discovered_icons.first?

      custom_config : DesktopEntryConfig? = nil
      custom_display : String? = nil
      selected_icon_path = @selected_icon_path
      if desktop_enabled && !use_included
        display = @name_entry.try(&.text.strip) || record.display_name
        display = record.display_name if display.empty?
        exec_path = if combo = @exec_combo
                      (@executables[combo.selected.to_i]? || @executables.first).full_path
                    else
                      @exec_manual_entry.try(&.text.strip) || File.join(record.target_path, record.folder_name)
                    end
        comment = @comment_entry.try(&.text.strip) || ""
        wm_class = @wm_class_entry.try(&.text.strip)
        wm_class = nil if wm_class && wm_class.empty?
        terminal = @terminal_switch.try(&.active?) || false
        cats = @category_buttons.compact_map { |cat, btn| btn.active? ? cat : nil }
        cats = ["Utility"] if cats.empty?

        custom_display = display
        custom_config = DesktopEntryConfig.new(
          display_name: display,
          exec_path: exec_path,
          icon_path: selected_icon_path,
          categories: cats,
          comment: comment,
          terminal: terminal,
          startup_wm_class: wm_class
        )
      end

      selected_candidates = @symlink_checks.compact_map do |cand, check|
        (!cand.blocked_by_other && check.active?) ? cand : nil
      end
      desired_paths = selected_candidates.map(&.symlink_path).sort
      symlinks_changed = desired_paths != record.symlinks.sort
      needs_symlink_sync = symlinks_changed || (!selected_candidates.empty? && selected_candidates.any? { |c| !c.already_linked })

      cancelled_msg = translate("Authorization was cancelled.")
      fallback_err = translate("Could not apply integration settings.")
      result_ch = Channel({String?, String?}).new(1)
      Fiber::ExecutionContext::Isolated.new("apply-integration") do
        begin
          desktop_path : String? = record.desktop_file_path
          desktop_changed = false
          final_icon = record.icon_path
          icon_changed = false
          final_display_name : String? = nil

          if desktop_enabled
            if chosen = chosen_included
              desktop_path = desktop_mgr.install_included_desktop(
                folder_name: record.folder_name,
                install_dir: record.target_path,
                source_desktop_path: chosen.source_path,
                fallback_exec: fallback_exec,
                fallback_icon: fallback_icon
              )
              parsed_new = desktop_mgr.parse_desktop_file(desktop_path)
              if parsed_new
                final_display_name = parsed_new.name unless parsed_new.name.empty?
                if !parsed_new.icon.empty?
                  if resolved = desktop_mgr.resolve_desktop_icon(parsed_new.icon, record.target_path)
                    final_icon = resolved
                    icon_changed = true
                  end
                end
              end
              desktop_changed = true
            elsif config = custom_config
              desktop_path = desktop_mgr.create_desktop_entry(record.folder_name, record.target_path, config)
              parsed_new = desktop_mgr.parse_desktop_file(desktop_path)
              if parsed_new && !parsed_new.icon.empty?
                if resolved = desktop_mgr.resolve_desktop_icon(parsed_new.icon, record.target_path)
                  final_icon = resolved
                  icon_changed = true
                end
              elsif selected_icon_path.nil?
                final_icon = nil
                icon_changed = true
              end
              final_display_name = custom_display
              desktop_changed = true
            end
          end

          new_symlinks : Array(String)? = nil
          if needs_symlink_sync
            new_symlinks = symlink_mgr.sync(selected_candidates, record.symlinks)
          end

          if desktop_changed || icon_changed || new_symlinks
            store.update_integration(
              folder_name: record.folder_name,
              desktop_file_path: desktop_path,
              update_desktop: desktop_changed,
              icon_path: final_icon,
              update_icon: icon_changed,
              display_name: final_display_name,
              symlinks: new_symlinks
            )
          end

          result_ch.send({final_display_name || record.display_name, nil})
        rescue ex : PrivilegedError
          msg = ex.cancelled? ? cancelled_msg : (ex.message || fallback_err)
          result_ch.send({nil, msg})
        rescue ex
          result_ch.send({nil, ex.message || fallback_err})
        end
      end

      GLib.timeout(40.milliseconds) do
        select
        when outcome = result_ch.receive
          @applying = false
          self.can_close = true
          saved_name, err_msg = outcome
          if err = err_msg
            @apply_btn.try(&.sensitive = true)
            @skip_btn.try(&.sensitive = true)
            @on_error.call(err)
          else
            close unless @dialog_closed
            @on_saved.call(translate("Integration settings applied for %{name}.", name: saved_name || record.display_name))
          end
          false
        else
          true
        end
      end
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

    private def localized_category(cat : String) : String
      case cat
      when "Utility"     then translate("Utility")
      when "Development" then translate("Development")
      when "Graphics"    then translate("Graphics")
      when "Network"     then translate("Network")
      when "AudioVideo"  then translate("Audio & Video")
      when "Office"      then translate("Office")
      when "System"      then translate("System")
      when "Game"        then translate("Games")
      when "Education"   then translate("Education")
      when "Science"     then translate("Science")
      else                    cat
      end
    end
  end
end
