require "file_utils"
require "json"
require "./archive_inspector"
require "./asar_reader"
require "./normalizer"

module ArchiveInstaller
  record ParsedDesktopFile,
    source_path : String,
    name : String,
    comment : String,
    exec_line : String,
    icon : String,
    categories : Array(String),
    terminal : Bool,
    startup_wm_class : String = "",
    work_dir : String = "",
    no_display : Bool = false,
    hidden : Bool = false

  record DesktopEntryConfig,
    display_name : String,
    exec_path : String,
    icon_path : String?,
    categories : Array(String),
    comment : String = "",
    terminal : Bool = false,
    startup_wm_class : String? = nil,
    included_desktop_source : String? = nil

  class DesktopEntryManager
    STANDARD_CATEGORIES = [
      "Utility",
      "Development",
      "Graphics",
      "Network",
      "AudioVideo",
      "Office",
      "System",
      "Game",
      "Education",
      "Science",
    ]

    ICON_EXTENSIONS = Set{".svg", ".png", ".xpm", ".ico"}

    getter applications_dir : String
    getter icons_dir : String

    def self.default_applications_dir : String
      base = ENV["XDG_DATA_HOME"]?
      base = File.join(Path.home.to_s, ".local", "share") if base.nil? || base.empty?
      File.join(base, "applications")
    end

    def self.default_icons_dir : String
      base = ENV["XDG_DATA_HOME"]?
      base = File.join(Path.home.to_s, ".local", "share") if base.nil? || base.empty?
      File.join(base, "icons", "archive-installer")
    end

    def initialize(
      @applications_dir : String = DesktopEntryManager.default_applications_dir,
      @icons_dir : String = DesktopEntryManager.default_icons_dir,
    )
    end

    def desktop_file_path_for(folder_name : String) : String
      slug = Normalizer.sanitize_slug(folder_name)
      slug = "application" if slug.empty?
      File.join(@applications_dir, "archive-installer-#{slug}.desktop")
    end

    def existing_desktop_file(folder_name : String, tracked_path : String? = nil) : String?
      return tracked_path if tracked_path && File.file?(tracked_path)
      default = desktop_file_path_for(folder_name)
      File.file?(default) ? default : nil
    end

    def managed_desktop_file?(path : String) : Bool
      File.dirname(path) == @applications_dir && File.basename(path).starts_with?("archive-installer-")
    end

    # Finds an existing .desktop launcher referencing `install_dir` in the
    # user's (and, when using defaults, system) applications directories,
    # preferring Archive Installer's managed filename first.
    def find_existing_launcher_for(install_dir : String, folder_name : String) : String?
      find_existing_launchers([{install_dir, folder_name}])[install_dir]?
    end

    # Batch version of `find_existing_launcher_for` that parses application
    # directories only once for many target folders.
    def find_existing_launchers(folders : Array({String, String})) : Hash(String, String)
      results = {} of String => String
      remaining = [] of {String, String, Array(String)}

      folders.each do |install_dir, folder_name|
        if managed = existing_desktop_file(folder_name)
          results[install_dir] = managed
        else
          roots = [install_dir.rstrip('/')]
          begin
            real = File.realpath(install_dir).rstrip('/')
            roots << real unless roots.includes?(real)
          rescue File::Error
          end
          remaining << {install_dir, folder_name, roots}
        end
      end

      return results if remaining.empty?

      exec_target_cache = {} of String => {String?, String?}
      search_application_dirs.each do |apps_dir|
        break if remaining.empty?
        begin
          next unless Dir.exists?(apps_dir)

          Dir.children(apps_dir).sort.each do |entry|
            break if remaining.empty?
            next unless entry.downcase.ends_with?(".desktop")
            full = File.join(apps_dir, entry)
            next unless safe_file?(full)
            parsed = parse_desktop_file(full)
            next unless parsed
            next if parsed.no_display || parsed.hidden || pwa_desktop_entry?(parsed)
            next if parsed.exec_line.empty? && parsed.work_dir.empty?

            remaining.reject! do |install_dir, _folder_name, roots|
              if exec_references_dir?(parsed.exec_line, roots, exec_target_cache) || path_matches_dir?(parsed.work_dir, roots)
                results[install_dir] = full
                true
              else
                false
              end
            end
          end
        rescue File::Error
        end
      end

      results
    end

    # Returns true for browser-installed Progressive Web Apps (PWAs) / site-specific
    # browser shortcuts (Chrome, Chromium, Edge, Brave, Vivaldi, Opera, Firefox,
    # GNOME Web / Epiphany) so they are never mistaken for the browser itself.
    def pwa_desktop_entry?(parsed : ParsedDesktopFile) : Bool
      base = File.basename(parsed.source_path)
      return true if base =~ /\A(?:google-)?(?:chrome|chromium|msedge|brave|vivaldi|opera)-[a-z0-9]{16,}-.+\.desktop\z/i

      wm = parsed.startup_wm_class.strip.downcase
      return true if wm.starts_with?("crx_") || wm.starts_with?("webapp-")

      exec_lower = parsed.exec_line.downcase
      return true if exec_lower =~ /(?:^|\s)--app-id(?:=|\s)/
      return true if exec_lower =~ /(?:^|\s)--app(?:=|\s)/
      return true if exec_lower =~ /(?:^|\s)--application-mode(?:\s|$)/
      return true if exec_lower =~ /(?:^|\s)--ssb(?:\s|$)/
      return true if exec_lower =~ /(?:^|\s|\/)firefoxpwa(?:\s|$)/

      false
    end

    # Resolves an `Icon=` value from a `.desktop` file into a concrete image
    # file path when possible, or preserves a theme icon name so GTK can look
    # it up in the active icon theme.
    def resolve_desktop_icon(icon_value : String, install_dir : String) : String?
      cleaned = icon_value.strip.strip('"').strip('\'')
      return nil if cleaned.empty?

      if cleaned.starts_with?("~/")
        cleaned = File.join(Path.home.to_s, cleaned[2..])
      end

      return cleaned if cleaned.starts_with?("/") && safe_file?(cleaned)

      # Check relative to the program's installation directory (must have a valid icon extension)
      rel_base = cleaned.lstrip("./")
      rel_candidates = [] of String
      if ICON_EXTENSIONS.includes?(File.extname(rel_base).downcase)
        rel_candidates << File.join(install_dir, rel_base)
      elsif File.extname(rel_base).empty?
        {".svg", ".png", ".xpm", ".ico"}.each do |ext|
          rel_candidates << File.join(install_dir, "#{rel_base}#{ext}")
        end
      end
      if found = rel_candidates.find { |c| safe_file?(c) }
        return found
      end

      # Check standard icon directories for icon names (without path separators)
      unless cleaned.includes?("/")
        icon_search_roots = [@icons_dir]
        if @applications_dir == DesktopEntryManager.default_applications_dir
          home_icons = File.join(Path.home.to_s, ".local", "share", "icons")
          icon_search_roots << home_icons
          icon_search_roots << "/usr/share/pixmaps"
          icon_search_roots << "/usr/local/share/pixmaps"
          {"scalable", "512x512", "256x256", "128x128", "64x64", "48x48"}.each do |sz|
            icon_search_roots << File.join(home_icons, "hicolor", sz, "apps")
            icon_search_roots << File.join("/usr/share/icons/hicolor", sz, "apps")
          end
        end

        exts = File.extname(cleaned).empty? ? {".svg", ".png", ".xpm", ".ico"} : {""}
        icon_search_roots.each do |root|
          exts.each do |ext|
            candidate = File.join(root, "#{cleaned}#{ext}")
            return candidate if safe_file?(candidate)
          end
        end

        # Fall back to returning the theme icon name itself for Gtk::IconTheme
        return cleaned
      end

      nil
    end

    def find_included_desktop_files(install_dir : String) : Array(ParsedDesktopFile)
      return [] of ParsedDesktopFile unless Dir.exists?(install_dir)
      results = [] of ParsedDesktopFile
      walk_files(install_dir, max_depth: 4, max_entries: 2000) do |path, _size|
        next unless path.downcase.ends_with?(".desktop")
        if parsed = parse_desktop_file(path)
          results << parsed
        end
      end
      results.sort_by(&.source_path)
    rescue File::Error
      [] of ParsedDesktopFile
    end

    def find_icons(
      install_dir : String,
      folder_name : String,
      max_depth : Int32 = 5,
      max_entries : Int32 = 2500,
    ) : Array(String)
      return [] of String unless Dir.exists?(install_dir)
      relative_icons = [] of String
      prefix = install_dir.ends_with?("/") ? install_dir : "#{install_dir}/"

      walk_files(install_dir, max_depth: max_depth, max_entries: max_entries) do |path, size|
        next if size == 0_u64 || size > 1_048_576_u64
        ext = File.extname(path).downcase
        next unless ICON_EXTENSIONS.includes?(ext)
        readable = begin
          File::Info.readable?(path)
        rescue File::Error
          false
        end
        next unless readable
        # Skip tiny/irrelevant test or doc images when better candidates exist
        rel = path.starts_with?(prefix) ? path[prefix.size..] : path
        next if rel.downcase.includes?("node_modules/") || rel.downcase.includes?("/tests/")
        relative_icons << rel
      end

      ranked = ArchiveInspector.rank_icons(relative_icons, folder_name).first(18).map do |rel|
        File.join(install_dir, rel)
      end

      if ranked.empty?
        asar_paths = AsarReader.locate_asars(install_dir)
        unless asar_paths.empty?
          slug = Normalizer.sanitize_slug(folder_name)
          slug = "app" if slug.empty?
          cache_dir = File.join(Dir.tempdir, "archive-installer-asar-icons", slug)
          ranked = AsarReader.extract_icon_candidates(asar_paths, folder_name, cache_dir)
        end
      end

      ranked
    rescue File::Error
      [] of String
    end

    def parse_desktop_file(path : String) : ParsedDesktopFile?
      return nil unless safe_file?(path)
      return nil if File.size(path) > 262_144
      in_entry = false
      fields = {} of String => String

      File.each_line(path) do |raw_line|
        line = raw_line.scrub.strip
        next if line.empty? || line.starts_with?("#")
        if line.starts_with?("[")
          in_entry = (line == "[Desktop Entry]")
          next
        end
        next unless in_entry
        if (pair = line.split('=', 2)).size == 2
          key = pair[0].strip
          value = pair[1].strip
          fields[key] ||= value
        end
      end

      return nil if fields.empty?
      cats = (fields["Categories"]? || "").split(';').map(&.strip).reject(&.empty?)
      ParsedDesktopFile.new(
        source_path: path,
        name: fields["Name"]? || "",
        comment: fields["Comment"]? || "",
        exec_line: fields["Exec"]? || "",
        icon: fields["Icon"]? || "",
        categories: cats,
        terminal: fields["Terminal"]?.try(&.downcase) == "true",
        startup_wm_class: fields["StartupWMClass"]? || "",
        work_dir: fields["Path"]? || "",
        no_display: fields["NoDisplay"]?.try(&.downcase) == "true",
        hidden: fields["Hidden"]?.try(&.downcase) == "true"
      )
    rescue
      nil
    end

    def detect_startup_wm_class(
      install_dir : String,
      exec_path : String? = nil,
      folder_name : String = "",
      included_desktop : ParsedDesktopFile? = nil,
      included_desktops : Array(ParsedDesktopFile)? = nil,
    ) : String?
      if included_desktop && !included_desktop.startup_wm_class.strip.empty?
        return included_desktop.startup_wm_class.strip
      end

      (included_desktops || find_included_desktop_files(install_dir)).each do |desktop|
        return desktop.startup_wm_class.strip unless desktop.startup_wm_class.strip.empty?
      end

      # Electron / VS Code-based apps (e.g. Antigravity IDE, VS Code, Cursor)
      if wm = read_json_field(File.join(install_dir, "resources", "app", "product.json"), {"applicationName", "linuxIconName", "nameShort"})
        return wm
      end
      if wm = read_json_field(File.join(install_dir, "resources", "app", "package.json"), {"name", "productName"})
        return wm
      end
      if wm = read_json_field(File.join(install_dir, "package.json"), {"name", "productName"})
        return wm
      end
      AsarReader.locate_asars(install_dir).each do |asar_path|
        if wm = read_json_field_from_text(AsarReader.read_text(asar_path, "product.json"), {"applicationName", "linuxIconName", "nameShort"})
          return wm
        end
        if wm = read_json_field_from_text(AsarReader.read_text(asar_path, "package.json"), {"name", "productName"})
          return wm
        end
      end

      if exec_path && !exec_path.strip.empty?
        cmd = exec_path.strip.split(/\s+/, 2).first.strip('"').strip('\'')
        base = File.basename(cmd)
        {".sh", ".bin", ".AppImage", ".appimage", ".py", ".run"}.each do |ext|
          if base.ends_with?(ext) && base.size > ext.size
            base = base[0, base.size - ext.size]
            break
          end
        end
        return base unless base.empty?
      end

      folder_name.strip.empty? ? nil : folder_name.strip
    end

    def install_included_desktop(
      folder_name : String,
      install_dir : String,
      source_desktop_path : String,
      fallback_exec : String? = nil,
      fallback_icon : String? = nil,
    ) : String
      parsed = parse_desktop_file(source_desktop_path)
      raise ArchiveError.new("Could not parse desktop file: #{source_desktop_path}") unless parsed

      rewritten_exec = rewrite_exec_line(parsed.exec_line, install_dir, fallback_exec)
      rewritten_icon = rewrite_icon_value(parsed.icon, install_dir, fallback_icon)
      wm_class = detect_startup_wm_class(install_dir, rewritten_exec, folder_name, parsed)

      lines = [] of String
      in_entry = false
      wrote_exec = false
      wrote_path = false
      wrote_icon = false
      wrote_wm_class = false

      File.each_line(source_desktop_path) do |raw_line|
        stripped = raw_line.strip
        if stripped.starts_with?("[")
          if in_entry
            lines << "Exec=#{rewritten_exec}" if !wrote_exec && !rewritten_exec.empty?
            lines << "Path=#{sanitize_desktop_value(install_dir)}" unless wrote_path
            lines << "Icon=#{rewritten_icon}" if !wrote_icon && rewritten_icon && !rewritten_icon.empty?
            lines << "StartupWMClass=#{sanitize_desktop_value(wm_class)}" if !wrote_wm_class && wm_class && !wm_class.empty?
          end
          in_entry = (stripped == "[Desktop Entry]")
          lines << raw_line
          next
        end

        if in_entry && (pair = stripped.split('=', 2)).size == 2
          key = pair[0].strip
          if key == "Exec"
            lines << "Exec=#{rewritten_exec}"
            wrote_exec = true
            next
          elsif key == "Path"
            val = pair[1].strip
            if val.starts_with?("/") && Dir.exists?(val)
              lines << raw_line
            else
              lines << "Path=#{sanitize_desktop_value(install_dir)}"
            end
            wrote_path = true
            next
          elsif key == "Icon"
            if rewritten_icon && !rewritten_icon.empty?
              lines << "Icon=#{rewritten_icon}"
              wrote_icon = true
              next
            end
          elsif key == "StartupWMClass"
            wrote_wm_class = true
          elsif key == "TryExec"
            next
          end
        end

        lines << raw_line
      end

      if in_entry
        lines << "Exec=#{rewritten_exec}" if !wrote_exec && !rewritten_exec.empty?
        lines << "Path=#{sanitize_desktop_value(install_dir)}" unless wrote_path
        lines << "Icon=#{rewritten_icon}" if !wrote_icon && rewritten_icon && !rewritten_icon.empty?
        lines << "StartupWMClass=#{sanitize_desktop_value(wm_class)}" if !wrote_wm_class && wm_class && !wm_class.empty?
      end

      write_desktop_file(folder_name, lines.join("\n") + "\n")
    end

    def create_desktop_entry(folder_name : String, install_dir : String, config : DesktopEntryConfig) : String
      icon_value = resolve_icon_for_install(folder_name, install_dir, config.icon_path)
      exec_value = quote_exec_path(config.exec_path)
      cats = config.categories.reject(&.empty?)
      cats = ["Utility"] if cats.empty?
      wm_class = config.startup_wm_class.try(&.strip)
      wm_class = detect_startup_wm_class(install_dir, config.exec_path, folder_name) if wm_class.nil? || wm_class.empty?

      content = String.build do |io|
        io << "[Desktop Entry]\n"
        io << "Type=Application\n"
        io << "Name=" << sanitize_desktop_value(config.display_name) << "\n"
        unless config.comment.strip.empty?
          io << "Comment=" << sanitize_desktop_value(config.comment) << "\n"
        end
        io << "Exec=" << exec_value << "\n"
        io << "Path=" << sanitize_desktop_value(install_dir) << "\n"
        if icon_value && !icon_value.empty?
          io << "Icon=" << sanitize_desktop_value(icon_value) << "\n"
        end
        io << "Terminal=" << (config.terminal ? "true" : "false") << "\n"
        io << "Categories=" << cats.join(";") << ";\n"
        io << "StartupNotify=true\n"
        if wm_class && !wm_class.empty?
          io << "StartupWMClass=" << sanitize_desktop_value(wm_class) << "\n"
        end
      end

      write_desktop_file(folder_name, content)
    end

    def remove_desktop_entry(path : String?) : Nil
      return unless path && File.file?(path)
      File.delete(path)
      refresh_desktop_database
    end

    def resolve_icon_for_install(folder_name : String, install_dir : String, icon_path : String?) : String?
      return nil if icon_path.nil? || icon_path.strip.empty?
      cleaned = icon_path.strip
      return cleaned unless File.file?(cleaned)

      expanded_icon = File.expand_path(cleaned)
      expanded_install = File.expand_path(install_dir)
      # If the icon lives inside the installed app folder, reference it directly.
      if expanded_icon.starts_with?("#{expanded_install}/")
        return expanded_icon
      end

      # Otherwise copy the user-selected custom icon into our persistent user icons dir.
      Dir.mkdir_p(@icons_dir)
      ext = File.extname(expanded_icon).downcase
      ext = ".png" if ext.empty?
      slug = Normalizer.sanitize_slug(folder_name)
      dest = File.join(@icons_dir, "#{slug}#{ext}")
      FileUtils.cp(expanded_icon, dest)
      dest
    end

    private def write_desktop_file(folder_name : String, content : String) : String
      Dir.mkdir_p(@applications_dir)
      target = desktop_file_path_for(folder_name)
      File.write(target, content)
      File.chmod(target, 0o644)
      refresh_desktop_database
      target
    end

    private def refresh_desktop_database : Nil
      return unless updater = Process.find_executable("update-desktop-database")
      SubprocessOutput.run([updater, "-q", @applications_dir], {"LC_ALL" => "C", "LANG" => "C"})
    rescue
      nil
    end

    private def read_json_field(path : String, keys : Tuple) : String?
      return nil unless File.file?(path)
      read_json_field_from_text(File.read(path), keys)
    rescue
      nil
    end

    private def read_json_field_from_text(text : String?, keys : Tuple) : String?
      return nil unless text && !text.empty?
      parsed = JSON.parse(text)
      keys.each do |key|
        if val = parsed[key]?.try(&.as_s?).try(&.strip)
          return val unless val.empty?
        end
      end
      nil
    rescue
      nil
    end

    private def rewrite_exec_line(exec_line : String, install_dir : String, fallback_exec : String?) : String
      trimmed = exec_line.strip
      return quote_exec_path(fallback_exec) if trimmed.empty? && fallback_exec
      return "" if trimmed.empty?

      parts = trimmed.split(/\s+/, 2)
      cmd = parts[0].strip('"').strip('\'')
      rest = parts[1]?

      resolved_cmd = if cmd.starts_with?("/") && safe_file?(cmd)
                       cmd
                     else
                       base = File.basename(cmd)
                       candidates = [
                         File.join(install_dir, cmd.lstrip("./")),
                         File.join(install_dir, base),
                         File.join(install_dir, "bin", base),
                       ]
                       found = candidates.find { |c| safe_file?(c) }
                       found || fallback_exec || cmd
                     end

      quoted = quote_exec_path(resolved_cmd)
      rest && !rest.empty? ? "#{quoted} #{rest}" : quoted
    end

    private def rewrite_icon_value(icon : String, install_dir : String, fallback_icon : String?) : String?
      trimmed = icon.strip
      return fallback_icon if trimmed.empty?
      return trimmed if trimmed.starts_with?("/") && safe_file?(trimmed)

      candidates = [
        File.join(install_dir, trimmed.lstrip("./")),
        File.join(install_dir, "#{trimmed}.svg"),
        File.join(install_dir, "#{trimmed}.png"),
      ]
      if found = candidates.find { |c| safe_file?(c) }
        return found
      end

      # Search matching basename inside install_dir
      base_needle = File.basename(trimmed, File.extname(trimmed)).downcase
      matched_icon : String? = nil
      walk_files(install_dir, max_depth: 5, max_entries: 2500) do |path, _size|
        next if matched_icon
        ext = File.extname(path).downcase
        next unless ICON_EXTENSIONS.includes?(ext)
        if File.basename(path, ext).downcase == base_needle
          matched_icon = path
        end
      end
      return matched_icon if matched_icon

      fallback_icon || trimmed
    end

    private def search_application_dirs : Array(String)
      dirs = [@applications_dir]
      if @applications_dir == DesktopEntryManager.default_applications_dir
        dirs << "/usr/local/share/applications"
        dirs << "/usr/share/applications"
      end
      dirs.uniq
    end

    private def path_matches_dir?(work_dir : String, roots : Array(String)) : Bool
      cleaned = work_dir.strip.rstrip('/')
      return false if cleaned.empty?
      roots.any? do |root|
        next false if root.empty?
        cleaned == root || cleaned.starts_with?("#{root}/")
      end
    end

    private def exec_references_dir?(
      exec_line : String,
      roots : Array(String),
      target_cache : Hash(String, {String?, String?}) = {} of String => {String?, String?},
    ) : Bool
      if direct_exec_matches?(exec_line, roots)
        return true
      end

      # Also follow symlinked executables (e.g. /usr/bin/google-chrome-stable ->
      # /opt/google/chrome/google-chrome) and tiny `#!` wrapper scripts in /usr/bin.
      resolved, wrapper_content = resolve_exec_target(exec_line, target_cache)
      if resolved && path_matches_dir?(resolved, roots)
        return true
      end
      if wrapper_content && direct_exec_matches?(wrapper_content, roots)
        return true
      end

      false
    end

    private def direct_exec_matches?(exec_line : String, roots : Array(String)) : Bool
      roots.any? do |root|
        next false if root.empty?
        idx = exec_line.index(root)
        while idx
          before_ok = idx == 0 || {' ', '\t', '"', '\'', '=', '\n'}.includes?(exec_line[idx - 1])
          after_idx = idx + root.size
          after_ok = after_idx >= exec_line.size || {'/', ' ', '\t', '"', '\'', '\n', '\r'}.includes?(exec_line[after_idx])
          return true if before_ok && after_ok
          idx = exec_line.index(root, idx + 1)
        end
        false
      end
    end

    private def resolve_exec_target(
      exec_line : String,
      cache : Hash(String, {String?, String?}),
    ) : {String?, String?}
      cmd = extract_first_exec_token(exec_line)
      return {nil, nil} unless cmd && !cmd.empty?

      if cached = cache[cmd]?
        return cached
      end

      resolved : String? = nil
      wrapper_content : String? = nil
      begin
        target = if cmd.starts_with?("/")
                   cmd
                 else
                   Process.find_executable(cmd)
                 end
        if target
          resolved = File.realpath(target)
          if safe_file?(resolved) && File.size(resolved) <= 16_384
            head = File.open(resolved, "rb") do |io|
              buf = Bytes.new(2)
              io.read(buf) == 2 ? buf : nil
            end
            if head && head[0] == '#'.ord && head[1] == '!'.ord
              wrapper_content = File.read(resolved)
            end
          end
        end
      rescue File::Error
      end

      entry = {resolved, wrapper_content}
      cache[cmd] = entry
      entry
    end

    private def extract_first_exec_token(exec_line : String) : String?
      s = exec_line.strip
      return nil if s.empty?
      if s.starts_with?('"')
        end_idx = s.index('"', 1)
        end_idx ? s[1...end_idx] : s[1..]
      elsif s.starts_with?('\'')
        end_idx = s.index('\'', 1)
        end_idx ? s[1...end_idx] : s[1..]
      else
        s.split(/\s+/, 2).first?
      end
    end

    private def quote_exec_path(path : String) : String
      path.includes?(' ') ? "\"#{path.gsub("\"", "\\\"")}\"" : path
    end

    private def safe_file?(path : String) : Bool
      File.file?(path)
    rescue File::Error
      false
    end

    private def sanitize_desktop_value(value : String) : String
      value.gsub(/[\r\n]+/, " ").strip
    end

    # Breadth-first traversal so top-level files (e.g. /opt/google/chrome/product_logo_256.png)
    # are always inspected before deep subdirectories consume `max_entries`.
    private def walk_files(
      dir : String,
      max_depth : Int32,
      max_entries : Int32 = 2500,
      &block : String, UInt64 ->
    ) : Nil
      remaining = max_entries
      queue = Deque({String, Int32}).new
      queue << {dir, 0}

      while item = queue.shift?
        current_dir, depth = item
        next if depth > max_depth || remaining <= 0
        begin
          Dir.each_child(current_dir) do |entry|
            break if remaining <= 0
            remaining -= 1
            full = File.join(current_dir, entry)
            begin
              info = File.info(full, follow_symlinks: false)
              next if info.symlink?
              if info.directory?
                queue << {full, depth + 1} if depth < max_depth
              elsif info.file?
                yield full, info.size.to_u64
              end
            rescue File::Error
              next
            end
          end
        rescue File::Error
          next
        end
      end
    end
  end
end
