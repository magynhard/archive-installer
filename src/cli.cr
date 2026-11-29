require "json"
require "./archive_inspector"
require "./desktop_entry"
require "./health_and_usage"
require "./installer"
require "./normalizer"
require "./state_store"
require "./symlink_manager"
require "./version"

module ArchiveInstaller
  class CLI
    SUBCOMMANDS = Set{
      "help",
      "version",
      "list",
      "info",
      "install",
      "add",
      "remove",
      "uninstall",
      "repair",
      "backups",
      "rollback",
      "cleanup-backups",
      "log",
    }

    GTK_PASSTHROUGH_PREFIXES = {
      "--gapplication-",
      "--gtk-",
      "--gdk-",
    }

    GTK_PASSTHROUGH_FLAGS = {
      "--display",
      "--g-fatal-warnings",
      "--class",
      "--name",
      "--screen",
      "--sync",
    }

    # Returns an exit code when arguments should be handled in headless CLI
    # mode, or `nil` when the graphical application should be launched instead.
    def self.run_if_cli(
      args : Array(String),
      stdout : IO = STDOUT,
      stderr : IO = STDERR,
      stdin : IO = STDIN,
      store : StateStore? = nil,
      installer : Installer? = nil,
      desktop_manager : DesktopEntryManager? = nil,
      symlink_manager : SymlinkManager? = nil,
      interactive : Bool? = nil,
    ) : Int32?
      return nil unless cli_invocation?(args)

      new(
        stdout: stdout,
        stderr: stderr,
        stdin: stdin,
        store: store,
        installer: installer,
        desktop_manager: desktop_manager,
        symlink_manager: symlink_manager,
        interactive: interactive
      ).run(args)
    end

    def self.cli_invocation?(args : Array(String)) : Bool
      return false if args.empty?
      first = args.first
      return true if SUBCOMMANDS.includes?(first)
      return false unless first.starts_with?("-")
      return false if GTK_PASSTHROUGH_PREFIXES.any? { |prefix| first.starts_with?(prefix) }
      return false if GTK_PASSTHROUGH_FLAGS.any? { |flag| first == flag || first.starts_with?("#{flag}=") }
      true
    end

    def initialize(
      @stdout : IO = STDOUT,
      @stderr : IO = STDERR,
      @stdin : IO = STDIN,
      store : StateStore? = nil,
      installer : Installer? = nil,
      desktop_manager : DesktopEntryManager? = nil,
      symlink_manager : SymlinkManager? = nil,
      @interactive : Bool? = nil,
    )
      @store = store
      @installer = installer
      @desktop_manager = desktop_manager
      @symlink_manager = symlink_manager
    end

    def run(args : Array(String)) : Int32
      return print_help(nil) if args.empty?

      cmd = args.first
      rest = args[1..]

      case cmd
      when "-v", "--version", "version"
        @stdout.puts "#{APP_NAME} #{VERSION}"
        0
      when "-h", "--help"
        print_help(rest.first?)
      when "help"
        print_help(rest.first?)
      when "-l", "--list", "list"
        cmd_list(rest)
      when "info"
        cmd_info(rest)
      when "install"
        cmd_install(rest)
      when "add"
        cmd_add(rest)
      when "remove"
        cmd_remove(rest)
      when "uninstall"
        cmd_uninstall(rest)
      when "repair"
        cmd_repair(rest)
      when "backups"
        cmd_backups(rest)
      when "rollback"
        cmd_rollback(rest)
      when "cleanup-backups"
        cmd_cleanup_backups(rest)
      when "log"
        cmd_log(rest)
      else
        usage_error("Unknown option or command: #{cmd}")
      end
    rescue ex : PrivilegedError
      msg = ex.cancelled? ? "Authorization was cancelled." : (ex.message || "Privileged operation failed.")
      @stderr.puts "Error: #{msg}"
      1
    rescue ex : ArchiveError | File::Error
      @stderr.puts "Error: #{ex.message}"
      1
    rescue ex
      @stderr.puts "Error: #{ex.message}"
      1
    end

    private def store : StateStore
      @store ||= StateStore.new
    end

    private def installer : Installer
      @installer ||= Installer.new(store)
    end

    private def desktop_manager : DesktopEntryManager
      @desktop_manager ||= DesktopEntryManager.new
    end

    private def symlink_manager : SymlinkManager
      @symlink_manager ||= SymlinkManager.new(installer.runner)
    end

    private def interactive? : Bool
      override = @interactive
      override.nil? ? @stdin.tty? : override
    end

    private def usage_error(message : String) : Int32
      @stderr.puts "Error: #{message}"
      @stderr.puts "Run 'archive-installer --help' for usage."
      2
    end

    private def print_help(topic : String?) : Int32
      case topic
      when "list"
        @stdout.puts <<-HELP
        Usage: archive-installer list [--json]
               archive-installer --list [--json]

        List all programs currently tracked by Archive Installer.

        Options:
          --json          Output machine-readable JSON
          -h, --help      Show this help message
        HELP
      when "info"
        @stdout.puts <<-HELP
        Usage: archive-installer info <name> [--json]

        Show detailed information, launcher, CLI symlinks, backups, and recent
        history for an installed program.

        Arguments:
          <name>          Folder name, display name, or install path

        Options:
          --json          Output machine-readable JSON
          -h, --help      Show this help message
        HELP
      when "install"
        @stdout.puts <<-HELP
        Usage: archive-installer install <archive> [options]

        Inspect, validate, and install or update a supported Linux tar or zip
        archive into /opt. Existing installations are automatically backed up.

        Arguments:
          <archive>       Path to a supported archive (.tar.gz, .tgz, .tar.xz,
                          .txz, .tar.zst, .tzst, .tar.bz2, .tbz2, .tbz, .tar, .zip)

        Options:
          -n, --name <folder>   Override the normalized target folder name in /opt
          --desktop             Install/create a .desktop launcher if none exists
          --replace-desktop     Install/overwrite the .desktop launcher even if one exists
          --link-all            Create CLI symlinks in /usr/local/bin for all executables
          --link <exe>          Create a CLI symlink for a specific executable (repeatable)
          --dry-run             Inspect and validate the archive without installing
          -h, --help            Show this help message
        HELP
      when "repair"
        @stdout.puts <<-HELP
        Usage: archive-installer repair <name>

        Check an installed program for health issues and automatically repair
        dangling CLI symlinks and stale missing desktop launcher references.

        Arguments:
          <name>          Folder name, display name, or install path
        HELP
      when "add"
        @stdout.puts <<-HELP
        Usage: archive-installer add <directory> [options]

        Add a previously manually installed program folder to Archive Installer,
        automatically detecting existing launchers, icons, and CLI symlinks.

        Options:
          --desktop             Create/install a .desktop launcher if none exists
          --replace-desktop     Create/overwrite the .desktop launcher even if one exists
          --link-all            Create CLI symlinks in /usr/local/bin for all executables
          --link <exe>          Create a CLI symlink for a specific executable (repeatable)
          -h, --help            Show this help message
        HELP
      when "remove"
        @stdout.puts <<-HELP
        Usage: archive-installer remove <name>

        Remove a program from Archive Installer's Installed list without deleting
        its installation files, backups, desktop launcher, or CLI symlinks.

        Arguments:
          <name>          Folder name, display name, or install path
        HELP
      when "uninstall"
        @stdout.puts <<-HELP
        Usage: archive-installer uninstall <name> [options]

        Completely uninstall an /opt-managed program, removing its installation
        folder, desktop launcher, managed CLI symlinks, and backups.

        Arguments:
          <name>          Folder name, display name, or install path

        Options:
          --keep-backups  Keep timestamped backup folders in /opt
          -y, --yes       Skip confirmation prompt (required when non-interactive)
          -h, --help      Show this help message
        HELP
      when "backups"
        @stdout.puts <<-HELP
        Usage: archive-installer backups [name] [--json]

        List stored timestamped backups in /opt (all or for a single program).

        Options:
          --json          Output machine-readable JSON
          -h, --help      Show this help message
        HELP
      when "rollback"
        @stdout.puts <<-HELP
        Usage: archive-installer rollback <name> [backup-name]

        Restore the newest (or specified) backup for an installed program.
        The current version is preserved as a new backup.
        HELP
      when "cleanup-backups"
        @stdout.puts <<-HELP
        Usage: archive-installer cleanup-backups

        Delete all timestamped backups in /opt older than 7 days.
        HELP
      when "log"
        @stdout.puts <<-HELP
        Usage: archive-installer log [--limit <n>] [--action <type>] [--json]

        Show the chronological activity log.

        Options:
          --limit <n>     Maximum number of entries to show (default: 25, 0 = all)
          --action <type> Filter by action (installed, added, overwritten, rolled_back,
                          uninstalled, removed, backup_deleted, backups_cleaned,
                          desktop_updated, symlinks_updated)
          --json          Output machine-readable JSON
          -h, --help      Show this help message
        HELP
      when nil
        @stdout.puts <<-HELP
        #{APP_NAME} #{VERSION}
        Install, update, and manage standalone Linux tar and zip releases in /opt.

        Usage:
          archive-installer                         Launch the graphical interface
          archive-installer <archive>               Open an archive in the GUI
          archive-installer <command> [options]     Run in headless CLI mode

        Commands:
          list, --list, -l            List installed programs (with size and health)
          info <name>                 Show details, disk usage, and health for a program
          install <archive> [opts]    Install or update a tar or zip archive into /opt
          add <directory> [opts]      Add an existing program folder to the list
          remove <name>               Remove from list without deleting program files
          uninstall <name> [opts]     Uninstall a program and remove its files
          repair <name>               Repair broken symlinks and stale launcher entries
          backups [name]              List stored backups and their disk usage in /opt
          rollback <name> [backup]    Restore a backup for a program
          cleanup-backups             Delete backups older than 7 days
          log [opts]                  Show the chronological activity log
          version, --version, -v      Print version information
          help [command], --help, -h  Show help for Archive Installer or a command

        Examples:
          archive-installer --version
          archive-installer --list
          archive-installer install ~/Downloads/tool-1.2.0-linux-x86_64.tar.gz --desktop --link-all
          archive-installer add /opt/my-tool --desktop
          archive-installer remove my-tool
          archive-installer uninstall my-tool --yes

        Run 'archive-installer help <command>' for detailed command options.
        HELP
      else
        return usage_error("Unknown help topic: #{topic}")
      end
      0
    end

    private def cmd_list(args : Array(String)) : Int32
      json_mode = false
      args.each do |arg|
        case arg
        when "-h", "--help"
          return print_help("list")
        when "--json"
          json_mode = true
        else
          return usage_error("Unknown option for list: #{arg}")
        end
      end

      apps = store.apps
      all_backups = installer.list_backups
      storage = DiskUsage.measure_all(apps, all_backups)

      if json_mode
        payload = JSON.build(indent: 2) do |json|
          json.array do
            apps.each do |app|
              health = HealthChecker.check(app, desktop_manager)
              app_baks = all_backups.select { |b| b.folder_name == app.folder_name }
              json.object do
                json.field "folder_name", app.folder_name
                json.field "display_name", app.display_name
                json.field "target_path", app.target_path
                json.field "current_version", app.current_version
                json.field "last_archive", app.last_archive
                json.field "desktop_file_path", desktop_manager.existing_desktop_file(app.folder_name, app.desktop_file_path)
                json.field "symlinks", app.symlinks
                json.field "size_bytes", storage.app_size(app.folder_name) || 0_u64
                json.field "backup_bytes", storage.backups_size_for(app_baks)
                json.field "healthy", health.healthy?
                json.field "health_issues" do
                  json.array do
                    health.issues.each do |issue|
                      json.object do
                        json.field "code", issue.kind.code
                        json.field "target", issue.target
                        json.field "detail", issue.detail
                      end
                    end
                  end
                end
                json.field "installed_at", app.installed_at
                json.field "updated_at", app.updated_at
              end
            end
          end
        end
        @stdout.puts payload
        return 0
      end

      if apps.empty?
        @stdout.puts "No installed programs tracked."
        return 0
      end

      rows = apps.map do |app|
        health = HealthChecker.check(app, desktop_manager)
        version = app.current_version ? "v#{app.current_version}" : "-"
        size_str = ArchiveInspector.format_bytes(storage.app_size(app.folder_name) || 0_u64)
        launcher = desktop_manager.existing_desktop_file(app.folder_name, app.desktop_file_path) ? "yes" : "no"
        links = app.symlinks.size.to_s
        health_str = if health.missing_directory?
                       "missing"
                     elsif !health.healthy?
                       "#{health.issues.size} issue(s)"
                     else
                       "ok"
                     end
        [app.folder_name, app.display_name, version, size_str, health_str, launcher, links, app.target_path]
      end

      print_table(["FOLDER", "NAME", "VERSION", "SIZE", "HEALTH", "LAUNCHER", "LINKS", "PATH"], rows)
      summary_line = "Total: #{apps.size} program(s), #{ArchiveInspector.format_bytes(storage.total_apps_bytes)} installed"
      if storage.total_backups_bytes > 0
        summary_line += ", #{ArchiveInspector.format_bytes(storage.total_backups_bytes)} in backups"
      end
      @stdout.puts ""
      @stdout.puts summary_line
      0
    end

    private def cmd_info(args : Array(String)) : Int32
      json_mode = false
      target : String? = nil

      args.each do |arg|
        case arg
        when "-h", "--help"
          return print_help("info")
        when "--json"
          json_mode = true
        else
          if arg.starts_with?("-")
            return usage_error("Unknown option for info: #{arg}")
          elsif target.nil?
            target = arg
          else
            return usage_error("Unexpected argument for info: #{arg}")
          end
        end
      end

      return usage_error("Missing program name for info.") unless target
      rec = resolve_app!(target)
      backups = installer.list_backups(rec.folder_name)
      events = store.events_for(rec.folder_name)
      existing_desktop = desktop_manager.existing_desktop_file(rec.folder_name, rec.desktop_file_path)
      health = HealthChecker.check(rec, desktop_manager)
      exists = !health.missing_directory?
      app_size = DiskUsage.directory_size_bytes(rec.target_path)
      backup_sizes = {} of String => UInt64
      backups.each { |b| backup_sizes[b.path] = DiskUsage.directory_size_bytes(b.path) }
      total_backup_size = backup_sizes.values.sum(0_u64)

      if json_mode
        payload = JSON.build(indent: 2) do |json|
          json.object do
            json.field "folder_name", rec.folder_name
            json.field "display_name", rec.display_name
            json.field "target_path", rec.target_path
            json.field "exists_on_disk", exists
            json.field "size_bytes", app_size
            json.field "backup_bytes", total_backup_size
            json.field "healthy", health.healthy?
            json.field "health_issues" do
              json.array do
                health.issues.each do |issue|
                  json.object do
                    json.field "code", issue.kind.code
                    json.field "target", issue.target
                    json.field "detail", issue.detail
                  end
                end
              end
            end
            json.field "current_version", rec.current_version
            json.field "last_archive", rec.last_archive
            json.field "desktop_file_path", existing_desktop
            json.field "icon_path", rec.icon_path
            json.field "symlinks", rec.symlinks
            json.field "installed_at", rec.installed_at
            json.field "updated_at", rec.updated_at
            json.field "backups" do
              json.array do
                backups.each do |b|
                  json.object do
                    json.field "name", b.name
                    json.field "path", b.path
                    json.field "size_bytes", backup_sizes[b.path]? || 0_u64
                    json.field "created_at", b.created_at.to_rfc3339
                    json.field "expired", b.expired
                  end
                end
              end
            end
          end
        end
        @stdout.puts payload
        return 0
      end

      @stdout.puts "#{rec.display_name} (#{rec.folder_name})"
      @stdout.puts "  Path:         #{rec.target_path}#{exists ? "" : " (missing on disk)"}"
      @stdout.puts "  Version:      #{rec.current_version ? "v#{rec.current_version}" : "Unknown"}"
      @stdout.puts "  Disk Usage:   #{ArchiveInspector.format_bytes(app_size)}#{total_backup_size > 0 ? " (+ #{ArchiveInspector.format_bytes(total_backup_size)} in backups)" : ""}"
      @stdout.puts "  Health:       #{health.healthy? ? "OK" : "#{health.issues.size} issue(s)"}"
      health.issues.each do |issue|
        @stdout.puts "    ! [#{issue.kind.code}] #{issue.detail} (#{issue.target})"
      end
      @stdout.puts "  Last Archive: #{rec.last_archive.empty? ? "Added manually" : rec.last_archive}"
      @stdout.puts "  Installed:    #{rec.installed_at}"
      @stdout.puts "  Updated:      #{rec.updated_at}"
      @stdout.puts "  Launcher:     #{existing_desktop || "Not configured"}"
      @stdout.puts "  CLI Symlinks: #{rec.symlinks.empty? ? "None" : rec.symlinks.join(", ")}"
      @stdout.puts "  Backups:      #{backups.empty? ? "None" : backups.map { |b| "#{b.name} (#{ArchiveInspector.format_bytes(backup_sizes[b.path]? || 0_u64)})" }.join(", ")}"
      unless events.empty?
        @stdout.puts "  Recent Log:"
        events.first(5).each do |ev|
          @stdout.puts "    - #{ev.timestamp} [#{ev.action}]#{ev.version ? " v#{ev.version}" : ""}"
        end
      end
      0
    end

    private def cmd_install(args : Array(String)) : Int32
      archive_path : String? = nil
      custom_name : String? = nil
      want_desktop = false
      replace_desktop = false
      link_all = false
      link_names = [] of String
      dry_run = false

      i = 0
      while i < args.size
        arg = args[i]
        case arg
        when "-h", "--help"
          return print_help("install")
        when "-n", "--name"
          i += 1
          return usage_error("Missing value for #{arg}.") if i >= args.size
          custom_name = args[i]
        when "--desktop"
          want_desktop = true
        when "--replace-desktop"
          want_desktop = true
          replace_desktop = true
        when "--link-all"
          link_all = true
        when "--link"
          i += 1
          return usage_error("Missing executable name for --link.") if i >= args.size
          link_names << args[i]
        when "--dry-run"
          dry_run = true
        else
          if arg.starts_with?("--name=")
            custom_name = arg.split("=", 2)[1]
          elsif arg.starts_with?("--link=")
            link_names << arg.split("=", 2)[1]
          elsif arg.starts_with?("-")
            return usage_error("Unknown option for install: #{arg}")
          elsif archive_path.nil?
            archive_path = arg
          else
            return usage_error("Unexpected argument for install: #{arg}")
          end
        end
        i += 1
      end

      return usage_error("Missing archive path for install.") unless archive_path
      expanded = File.expand_path(archive_path)
      info = ArchiveInspector.inspect(expanded)

      folder_name = if name = custom_name
                      name.strip
                    else
                      store.suggested_folder_name(info.normalized_name)
                    end

      unless Normalizer.valid_folder_name?(folder_name)
        return usage_error("Invalid target folder name: #{folder_name}")
      end

      target_path = installer.target_path_for(folder_name)
      overwriting = installer.target_exists?(folder_name)

      if dry_run
        @stdout.puts "Archive:      #{info.archive_name}"
        @stdout.puts "Format:       #{info.format_label} (#{info.file_count} files, #{info.uncompressed_size} bytes uncompressed)"
        @stdout.puts "Version:      #{info.detected_version || "Unknown"}"
        @stdout.puts "Target:       #{target_path} (#{overwriting ? "overwrite with backup" : "fresh install"})"
        @stdout.puts "Single root:  #{info.single_root_dir || "No (flat archive)"}"
        @stdout.puts "Executables:  #{info.executable_candidates.empty? ? "None detected" : info.executable_candidates.join(", ")}"
        @stdout.puts "Dry run complete; no changes were made."
        return 0
      end

      result = installer.install(info, folder_name)
      verb = result.overwritten ? "Updated" : "Installed"
      @stdout.puts "#{verb} #{result.app_record.display_name} -> #{result.target_path}"
      if bak = result.backup_path
        @stdout.puts "Backup created: #{bak}"
      end
      unless result.cleaned_backups.empty?
        @stdout.puts "Cleaned #{result.cleaned_backups.size} expired backup(s)."
      end

      apply_cli_integration(
        result.app_record,
        want_desktop: want_desktop,
        replace_desktop: replace_desktop,
        link_all: link_all,
        link_names: link_names
      )
      0
    end

    private def cmd_add(args : Array(String)) : Int32
      dir_path : String? = nil
      want_desktop = false
      replace_desktop = false
      link_all = false
      link_names = [] of String

      i = 0
      while i < args.size
        arg = args[i]
        case arg
        when "-h", "--help"
          return print_help("add")
        when "--desktop"
          want_desktop = true
        when "--replace-desktop"
          want_desktop = true
          replace_desktop = true
        when "--link-all"
          link_all = true
        when "--link"
          i += 1
          return usage_error("Missing executable name for --link.") if i >= args.size
          link_names << args[i]
        else
          if arg.starts_with?("--link=")
            link_names << arg.split("=", 2)[1]
          elsif arg.starts_with?("-")
            return usage_error("Unknown option for add: #{arg}")
          elsif dir_path.nil?
            dir_path = arg
          else
            return usage_error("Unexpected argument for add: #{arg}")
          end
        end
        i += 1
      end

      return usage_error("Missing directory path for add.") unless dir_path

      rec = installer.adopt_existing(dir_path, desktop_manager, symlink_manager)
      @stdout.puts "Added #{rec.display_name} (#{rec.folder_name}) -> #{rec.target_path}"
      if desktop = rec.desktop_file_path
        @stdout.puts "Detected launcher: #{desktop}"
      end
      unless rec.symlinks.empty?
        @stdout.puts "Detected CLI symlinks: #{rec.symlinks.join(", ")}"
      end

      apply_cli_integration(
        rec,
        want_desktop: want_desktop,
        replace_desktop: replace_desktop,
        link_all: link_all,
        link_names: link_names
      )
      0
    end

    private def cmd_remove(args : Array(String)) : Int32
      target : String? = nil
      args.each do |arg|
        case arg
        when "-h", "--help"
          return print_help("remove")
        else
          if arg.starts_with?("-")
            return usage_error("Unknown option for remove: #{arg}")
          elsif target.nil?
            target = arg
          else
            return usage_error("Unexpected argument for remove: #{arg}")
          end
        end
      end

      return usage_error("Missing program name for remove.") unless target
      rec = resolve_app!(target)
      installer.remove_from_list(rec.folder_name)
      @stdout.puts "Removed #{rec.display_name} from Installed Programs (files in #{rec.target_path} were kept)."
      0
    end

    private def cmd_uninstall(args : Array(String)) : Int32
      target : String? = nil
      keep_backups = false
      assume_yes = false

      args.each do |arg|
        case arg
        when "-h", "--help"
          return print_help("uninstall")
        when "--keep-backups"
          keep_backups = true
        when "-y", "--yes"
          assume_yes = true
        else
          if arg.starts_with?("-")
            return usage_error("Unknown option for uninstall: #{arg}")
          elsif target.nil?
            target = arg
          else
            return usage_error("Unexpected argument for uninstall: #{arg}")
          end
        end
      end

      return usage_error("Missing program name for uninstall.") unless target
      rec = resolve_app!(target)

      unless installer.managed_in_opt_root?(rec.target_path)
        @stderr.puts "Error: #{rec.display_name} is located outside #{installer.opt_root} (#{rec.target_path})."
        @stderr.puts "Use 'archive-installer remove #{rec.folder_name}' to remove it from the list without deleting files."
        return 1
      end

      unless assume_yes
        unless interactive?
          return usage_error("Refusing to uninstall without --yes in non-interactive mode.")
        end
        @stdout.print "Uninstall #{rec.display_name} and delete #{rec.target_path}? [y/N] "
        @stdout.flush
        answer = @stdin.gets.try(&.strip.downcase) || ""
        unless answer == "y" || answer == "yes"
          @stdout.puts "Cancelled."
          return 1
        end
      end

      installer.uninstall(rec.folder_name, remove_backups: !keep_backups)
      @stdout.puts "Uninstalled #{rec.display_name}."
      0
    end

    private def cmd_repair(args : Array(String)) : Int32
      target : String? = nil
      args.each do |arg|
        case arg
        when "-h", "--help"
          return print_help("repair")
        else
          if arg.starts_with?("-")
            return usage_error("Unknown option for repair: #{arg}")
          elsif target.nil?
            target = arg
          else
            return usage_error("Unexpected argument for repair: #{arg}")
          end
        end
      end

      return usage_error("Missing program name for repair.") unless target
      rec = resolve_app!(target)
      result = HealthChecker.repair(rec, store, installer, desktop_manager)

      if result.removed_symlinks.empty? && !result.cleared_missing_desktop && result.remaining_issues.empty?
        @stdout.puts "#{rec.display_name} is healthy; no repairs needed."
        return 0
      end

      unless result.removed_symlinks.empty?
        @stdout.puts "Removed #{result.removed_symlinks.size} broken symlink reference(s): #{result.removed_symlinks.join(", ")}"
      end
      if result.cleared_missing_desktop
        @stdout.puts "Cleared missing desktop launcher reference."
      end
      unless result.remaining_issues.empty?
        @stdout.puts "Remaining manual issue(s):"
        result.remaining_issues.each do |issue|
          @stdout.puts "  ! [#{issue.kind.code}] #{issue.detail} (#{issue.target})"
        end
      end
      0
    end

    private def cmd_backups(args : Array(String)) : Int32
      json_mode = false
      target : String? = nil

      args.each do |arg|
        case arg
        when "-h", "--help"
          return print_help("backups")
        when "--json"
          json_mode = true
        else
          if arg.starts_with?("-")
            return usage_error("Unknown option for backups: #{arg}")
          elsif target.nil?
            target = arg
          else
            return usage_error("Unexpected argument for backups: #{arg}")
          end
        end
      end

      folder_filter = target ? (store.app(target).try(&.folder_name) || find_app(target).try(&.folder_name) || target) : nil
      backups = installer.list_backups(folder_filter)
      sizes = {} of String => UInt64
      backups.each { |b| sizes[b.path] = DiskUsage.directory_size_bytes(b.path) }
      total_bytes = sizes.values.sum(0_u64)

      if json_mode
        payload = JSON.build(indent: 2) do |json|
          json.array do
            backups.each do |b|
              json.object do
                json.field "folder_name", b.folder_name
                json.field "name", b.name
                json.field "path", b.path
                json.field "size_bytes", sizes[b.path]? || 0_u64
                json.field "created_at", b.created_at.to_rfc3339
                json.field "expired", b.expired
              end
            end
          end
        end
        @stdout.puts payload
        return 0
      end

      if backups.empty?
        @stdout.puts "No backups found."
        return 0
      end

      rows = backups.map do |b|
        [
          b.folder_name,
          b.name,
          ArchiveInspector.format_bytes(sizes[b.path]? || 0_u64),
          b.created_at.to_local.to_s("%Y-%m-%d %H:%M"),
          b.expired ? "expired (>7d)" : "active",
          b.path,
        ]
      end
      print_table(["PROGRAM", "BACKUP", "SIZE", "CREATED", "STATUS", "PATH"], rows)
      @stdout.puts ""
      @stdout.puts "Total backup size: #{ArchiveInspector.format_bytes(total_bytes)}"
      0
    end

    private def cmd_rollback(args : Array(String)) : Int32
      target : String? = nil
      backup_name : String? = nil

      args.each do |arg|
        case arg
        when "-h", "--help"
          return print_help("rollback")
        else
          if arg.starts_with?("-")
            return usage_error("Unknown option for rollback: #{arg}")
          elsif target.nil?
            target = arg
          elsif backup_name.nil?
            backup_name = arg
          else
            return usage_error("Unexpected argument for rollback: #{arg}")
          end
        end
      end

      return usage_error("Missing program name for rollback.") unless target
      rec = resolve_app!(target)
      backups = installer.list_backups(rec.folder_name)
      raise ArchiveError.new("No backups found for #{rec.display_name}.") if backups.empty?

      chosen = if bname = backup_name
                 backups.find { |b| b.name == bname || b.path == bname } ||
                   raise ArchiveError.new("Backup not found for #{rec.display_name}: #{bname}")
               else
                 backups.first
               end

      stash = installer.rollback(rec.folder_name, chosen)
      @stdout.puts "Restored #{chosen.name} for #{rec.display_name}."
      @stdout.puts "Previous version stashed at: #{stash}"
      0
    end

    private def cmd_cleanup_backups(args : Array(String)) : Int32
      args.each do |arg|
        case arg
        when "-h", "--help"
          return print_help("cleanup-backups")
        else
          return usage_error("Unknown option for cleanup-backups: #{arg}")
        end
      end

      removed = installer.cleanup_expired_backups
      if removed.empty?
        @stdout.puts "No backups older than 7 days found."
      else
        @stdout.puts "Removed #{removed.size} expired backup(s):"
        removed.each { |b| @stdout.puts "  - #{b.path}" }
      end
      0
    end

    private def cmd_log(args : Array(String)) : Int32
      limit = 25
      action_filter : String? = nil
      json_mode = false

      i = 0
      while i < args.size
        arg = args[i]
        case arg
        when "-h", "--help"
          return print_help("log")
        when "--json"
          json_mode = true
        when "--limit"
          i += 1
          return usage_error("Missing value for --limit.") if i >= args.size
          parsed = args[i].to_i?
          return usage_error("Invalid --limit value: #{args[i]}") unless parsed && parsed >= 0
          limit = parsed
        when "--action"
          i += 1
          return usage_error("Missing value for --action.") if i >= args.size
          action_filter = args[i]
        else
          if arg.starts_with?("--limit=")
            raw = arg.split("=", 2)[1]
            parsed = raw.to_i?
            return usage_error("Invalid --limit value: #{raw}") unless parsed && parsed >= 0
            limit = parsed
          elsif arg.starts_with?("--action=")
            action_filter = arg.split("=", 2)[1]
          else
            return usage_error("Unknown option for log: #{arg}")
          end
        end
        i += 1
      end

      events = store.all_events
      if filter = action_filter
        events = events.select { |e| e.action == filter }
      end
      events = events.first(limit) if limit > 0

      if json_mode
        @stdout.puts events.to_pretty_json
        return 0
      end

      if events.empty?
        @stdout.puts "No log entries found."
        return 0
      end

      rows = events.map do |ev|
        ts = begin
          Time.parse_rfc3339(ev.timestamp).to_local.to_s("%Y-%m-%d %H:%M")
        rescue
          ev.timestamp
        end
        extra = [ev.archive_name, ev.version ? "v#{ev.version}" : nil, (ev.details && ev.details != ev.target_path ? ev.details : nil)].compact.join(" · ")
        [ts, ev.action, ev.display_name, ev.target_path, extra]
      end
      print_table(["TIME", "ACTION", "PROGRAM", "PATH", "DETAILS"], rows)
      0
    end

    private def apply_cli_integration(
      rec : InstalledAppRecord,
      want_desktop : Bool,
      replace_desktop : Bool,
      link_all : Bool,
      link_names : Array(String),
    ) : Nil
      execs = symlink_manager.discover_executables(rec.target_path)

      if want_desktop
        existing_desktop = desktop_manager.existing_desktop_file(rec.folder_name, rec.desktop_file_path)
        if existing_desktop && !replace_desktop
          @stdout.puts "Preserved existing launcher: #{existing_desktop} (use --replace-desktop to overwrite)"
        else
          included = desktop_manager.find_included_desktop_files(rec.target_path).first?
          icons = desktop_manager.find_icons(rec.target_path, rec.folder_name)
          first_exec = execs.first?.try(&.full_path)
          first_icon = icons.first?

          desktop_path = if included
                           desktop_manager.install_included_desktop(
                             rec.folder_name,
                             rec.target_path,
                             included.source_path,
                             fallback_exec: first_exec,
                             fallback_icon: first_icon
                           )
                         elsif first_exec
                           cfg = DesktopEntryConfig.new(
                             display_name: rec.display_name,
                             exec_path: first_exec,
                             icon_path: first_icon,
                             categories: ["Utility"]
                           )
                           desktop_manager.create_desktop_entry(rec.folder_name, rec.target_path, cfg)
                         else
                           raise ArchiveError.new("No executable found in #{rec.target_path} to create a desktop launcher.")
                         end

          store.update_integration(
            rec.folder_name,
            desktop_file_path: desktop_path,
            update_desktop: true,
            icon_path: first_icon || rec.icon_path,
            update_icon: !first_icon.nil?
          )
          @stdout.puts "Desktop launcher installed: #{desktop_path}"
        end
      end

      if link_all || !link_names.empty?
        selected = if link_all
                     execs.reject(&.blocked_by_other)
                   else
                     link_names.map do |wanted|
                       match = execs.find { |e| e.name == wanted || e.relative_path == wanted }
                       raise ArchiveError.new("Executable '#{wanted}' not found in #{rec.target_path}.") unless match
                       raise ArchiveError.new("Cannot link '#{match.name}': #{match.symlink_path} is already used by another program.") if match.blocked_by_other
                       match
                     end.uniq(&.symlink_path)
                   end

        linked = symlink_manager.sync(selected, rec.symlinks)
        store.update_integration(rec.folder_name, symlinks: linked)
        if linked.empty?
          @stdout.puts "No executables linked."
        else
          @stdout.puts "CLI symlinks linked: #{linked.join(", ")}"
        end
      end
    end

    private def find_app(query : String) : InstalledAppRecord?
      return store.app(query) if store.app(query)
      if by_path = store.app_by_target_path(query)
        return by_path
      end

      lower = query.downcase
      matches = store.apps.select do |app|
        app.folder_name.downcase == lower || app.display_name.downcase == lower
      end
      matches.size == 1 ? matches.first : nil
    end

    private def resolve_app!(query : String) : InstalledAppRecord
      find_app(query) || raise ArchiveError.new("Installed program not found: #{query}")
    end

    private def safe_dir_exists?(path : String) : Bool
      Dir.exists?(path)
    rescue File::Error
      false
    end

    private def print_table(headers : Array(String), rows : Array(Array(String))) : Nil
      widths = headers.map(&.size)
      rows.each do |row|
        row.each_with_index do |cell, idx|
          widths[idx] = cell.size if idx < widths.size && cell.size > widths[idx]
        end
      end

      format_row = ->(cols : Array(String)) do
        cols.map_with_index do |col, idx|
          idx == cols.size - 1 ? col : col.ljust(widths[idx])
        end.join("  ")
      end

      @stdout.puts format_row.call(headers)
      @stdout.puts format_row.call(widths.map { |w| "-" * w })
      rows.each do |row|
        @stdout.puts format_row.call(row)
      end
    end
  end
end
