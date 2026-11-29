require "file_utils"
require "json"
require "./archive_inspector"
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
    startup_wm_class : String = ""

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
    # user's applications directory, preferring Archive Installer's managed
    # filename first and falling back to manually created launchers.
    def find_existing_launcher_for(install_dir : String, folder_name : String) : String?
      if managed = existing_desktop_file(folder_name)
        return managed
      end
      return nil unless Dir.exists?(@applications_dir)

      roots = [install_dir.rstrip('/')]
      begin
        real = File.realpath(install_dir).rstrip('/')
        roots << real unless roots.includes?(real)
      rescue
      end

      Dir.children(@applications_dir).sort.each do |entry|
        next unless entry.downcase.ends_with?(".desktop")
        full = File.join(@applications_dir, entry)
        next unless File.file?(full)
        parsed = parse_desktop_file(full)
        next unless parsed
        next if parsed.exec_line.empty?
        if exec_references_dir?(parsed.exec_line, roots)
          return full
        end
      end
      nil
    rescue
      nil
    end

    def find_included_desktop_files(install_dir : String) : Array(ParsedDesktopFile)
      return [] of ParsedDesktopFile unless Dir.exists?(install_dir)
      results = [] of ParsedDesktopFile
      walk_files(install_dir, max_depth: 4) do |path|
        next unless path.downcase.ends_with?(".desktop")
        if parsed = parse_desktop_file(path)
          results << parsed
        end
      end
      results.sort_by(&.source_path)
    rescue File::Error
      [] of ParsedDesktopFile
    end

    def find_icons(install_dir : String, folder_name : String) : Array(String)
      return [] of String unless Dir.exists?(install_dir)
      relative_icons = [] of String
      prefix = install_dir.ends_with?("/") ? install_dir : "#{install_dir}/"

      walk_files(install_dir, max_depth: 5) do |path|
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

      ArchiveInspector.rank_icons(relative_icons, folder_name).first(18).map do |rel|
        File.join(install_dir, rel)
      end
    rescue File::Error
      [] of String
    end

    def parse_desktop_file(path : String) : ParsedDesktopFile?
      return nil unless File.file?(path)
      in_entry = false
      fields = {} of String => String

      File.each_line(path) do |raw_line|
        line = raw_line.strip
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
        startup_wm_class: fields["StartupWMClass"]? || ""
      )
    rescue
      nil
    end

    def detect_startup_wm_class(
      install_dir : String,
      exec_path : String? = nil,
      folder_name : String = "",
      included_desktop : ParsedDesktopFile? = nil,
    ) : String?
      if included_desktop && !included_desktop.startup_wm_class.strip.empty?
        return included_desktop.startup_wm_class.strip
      end

      find_included_desktop_files(install_dir).each do |desktop|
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
      wrote_icon = false
      wrote_wm_class = false

      File.each_line(source_desktop_path) do |raw_line|
        stripped = raw_line.strip
        if stripped.starts_with?("[")
          if in_entry
            lines << "Exec=#{rewritten_exec}" if !wrote_exec && !rewritten_exec.empty?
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
      parsed = JSON.parse(File.read(path))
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
      walk_files(install_dir, max_depth: 5) do |path|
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

    private def exec_references_dir?(exec_line : String, roots : Array(String)) : Bool
      roots.any? do |root|
        next false if root.empty?
        idx = exec_line.index(root)
        while idx
          before_ok = idx == 0 || {' ', '\t', '"', '\'', '='}.includes?(exec_line[idx - 1])
          after_idx = idx + root.size
          after_ok = after_idx >= exec_line.size || {'/', ' ', '\t', '"', '\''}.includes?(exec_line[after_idx])
          return true if before_ok && after_ok
          idx = exec_line.index(root, idx + 1)
        end
        false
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

    private class WalkBudget
      property remaining : Int32

      def initialize(@remaining : Int32)
      end
    end

    private def walk_files(
      dir : String,
      max_depth : Int32,
      depth : Int32 = 0,
      budget : WalkBudget = WalkBudget.new(4000),
      &block : String ->
    ) : Nil
      return if depth > max_depth || budget.remaining <= 0
      Dir.each_child(dir) do |entry|
        break if budget.remaining <= 0
        budget.remaining -= 1
        full = File.join(dir, entry)
        begin
          next if File.symlink?(full)
          if File.directory?(full)
            walk_files(full, max_depth, depth + 1, budget, &block)
          elsif File.file?(full)
            yield full
          end
        rescue File::Error
          next
        end
      end
    rescue File::Error
      nil
    end
  end
end
