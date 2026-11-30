require "gi-crystal/gio"
require "./desktop_entry"
require "./privileged_runner"
require "./state_store"
require "./symlink_manager"

module ArchiveInstaller
  record LaunchCommand,
    argv : Array(String),
    working_dir : String,
    terminal : Bool = false

  module AppLauncher
    extend self

    FIELD_CODES = Set{
      "%f", "%F", "%u", "%U", "%d", "%D", "%n", "%N", "%i", "%c", "%k", "%v", "%m",
    }

    TERMINAL_EMULATORS = [
      {"x-terminal-emulator", "-e"},
      {"kgx", "--"},
      {"ptyxis", "--"},
      {"gnome-terminal", "--"},
      {"konsole", "-e"},
      {"xfce4-terminal", "-e"},
      {"alacritty", "-e"},
      {"kitty", "--"},
      {"xterm", "-e"},
    ]

    # Resolves the executable argv and working directory for launching `rec`,
    # preferring its configured/detected `.desktop` launcher and falling back
    # to the primary executable inside its installation folder.
    def resolve_launch_command(
      rec : InstalledAppRecord,
      desktop_manager : DesktopEntryManager,
      symlink_manager : SymlinkManager,
    ) : LaunchCommand?
      existing_desktop = desktop_manager.existing_desktop_file(rec.folder_name, rec.desktop_file_path)
      if existing_desktop && (parsed = desktop_manager.parse_desktop_file(existing_desktop))
        argv = parse_exec_argv(parsed.exec_line)
        unless argv.empty?
          work_dir = if !parsed.work_dir.strip.empty? && safe_dir_exists?(parsed.work_dir.strip)
                       parsed.work_dir.strip
                     else
                       rec.target_path
                     end
          # Resolve relative executable against work_dir when present
          first = argv[0]
          if first.starts_with?("./") || (!first.starts_with?("/") && first.includes?("/"))
            candidate = File.expand_path(first, work_dir)
            argv[0] = candidate if safe_file_exists?(candidate)
          end
          return LaunchCommand.new(argv: argv, working_dir: work_dir, terminal: parsed.terminal)
        end
      end

      execs = symlink_manager.discover_executables(rec.target_path)
      return nil if execs.empty?

      preferred = execs.find do |e|
        lower = e.name.downcase
        base_no_ext = File.basename(lower, File.extname(lower))
        lower == rec.folder_name.downcase ||
          base_no_ext == rec.folder_name.downcase ||
          lower == rec.normalized_name.downcase ||
          base_no_ext == rec.normalized_name.downcase
      end || execs.find do |e|
        lower = e.name.downcase
        lower.starts_with?(rec.folder_name.downcase) || lower.starts_with?(rec.normalized_name.downcase)
      end || execs.first

      LaunchCommand.new(argv: [preferred.full_path], working_dir: rec.target_path, terminal: false)
    end

    # Tokenizes a freedesktop `.desktop` `Exec=` line, unquoting arguments and
    # stripping field codes (`%u`, `%U`, `%f`, `%F`, etc.).
    def parse_exec_argv(exec_line : String) : Array(String)
      tokens = [] of String
      buf = String::Builder.new
      in_token = false
      quote : Char? = nil
      i = 0

      while i < exec_line.size
        ch = exec_line[i]
        if q = quote
          if ch == '\\' && q == '"' && i + 1 < exec_line.size
            buf << exec_line[i + 1]
            i += 2
            next
          elsif ch == q
            quote = nil
          else
            buf << ch
          end
        else
          if ch == '"' || ch == '\''
            quote = ch
            in_token = true
          elsif ch == '\\' && i + 1 < exec_line.size
            buf << exec_line[i + 1]
            in_token = true
            i += 2
            next
          elsif ch.ascii_whitespace?
            if in_token
              tokens << buf.to_s
              buf = String::Builder.new
              in_token = false
            end
          else
            buf << ch
            in_token = true
          end
        end
        i += 1
      end
      tokens << buf.to_s if in_token

      cleaned = [] of String
      tokens.each do |tok|
        next if FIELD_CODES.includes?(tok)
        cleaned << tok.gsub("%%", "%")
      end
      cleaned
    end

    def launch(
      rec : InstalledAppRecord,
      desktop_manager : DesktopEntryManager,
      symlink_manager : SymlinkManager,
    ) : Nil
      cmd = resolve_launch_command(rec, desktop_manager, symlink_manager)
      raise ArchiveError.new("No executable or launcher found for #{rec.display_name}.") unless cmd

      argv = cmd.argv.dup
      if cmd.terminal
        if term = find_terminal_command(argv)
          argv = term
        end
      end

      launcher = Gio::SubprocessLauncher.new(flags: Gio::SubprocessFlags::None)
      # Clear AppImage-private environment overrides so launched host apps use system libraries.
      if appdir = ENV["APPDIR"]?
        {"APPDIR", "APPIMAGE", "GTK_PATH", "GSETTINGS_SCHEMA_DIR", "GDK_PIXBUF_MODULE_FILE", "QT_PLUGIN_PATH"}.each do |var|
          launcher.unsetenv(var)
        end
        if (ld = ENV["LD_LIBRARY_PATH"]?) && ld.includes?(appdir)
          launcher.unsetenv("LD_LIBRARY_PATH")
        end
      end

      if PrivilegedRunner.sandboxed? && Process.find_executable("flatpak-spawn")
        spawn_argv = ["flatpak-spawn", "--host"]
        spawn_argv << "--directory=#{cmd.working_dir}" unless cmd.working_dir.empty?
        spawn_argv.concat(argv)
        launcher.spawnv(spawn_argv)
      else
        launcher.cwd = cmd.working_dir if safe_dir_exists?(cmd.working_dir)
        launcher.spawnv(argv)
      end
    end

    private def find_terminal_command(argv : Array(String)) : Array(String)?
      TERMINAL_EMULATORS.each do |bin, flag|
        if path = Process.find_executable(bin)
          return [path, flag] + argv
        end
      end
      nil
    end

    private def safe_dir_exists?(path : String) : Bool
      Dir.exists?(path)
    rescue File::Error
      false
    end

    private def safe_file_exists?(path : String) : Bool
      File.file?(path)
    rescue File::Error
      false
    end
  end
end
