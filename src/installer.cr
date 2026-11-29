require "./archive_inspector"
require "./desktop_entry"
require "./normalizer"
require "./privileged_runner"
require "./state_store"
require "./symlink_manager"

module ArchiveInstaller
  record UnmanagedFolderInfo,
    folder_name : String,
    display_name : String,
    target_path : String,
    detected_version : String?,
    executable_count : Int32 = 0

  record BackupInfo,
    folder_name : String,
    path : String,
    name : String,
    created_at : Time,
    expired : Bool

  record InstallResult,
    folder_name : String,
    target_path : String,
    overwritten : Bool,
    backup_path : String?,
    cleaned_backups : Array(String),
    app_record : InstalledAppRecord

  class Installer
    BACKUP_RETENTION = 7.days
    BACKUP_PATTERN   = /\A(.+)\.bak\.(\d{4}-\d{2}-\d{2})(?:-(\d{6}))?\z/
    STAGING_PATTERN  = /\A.+\.installing\.\d+\z/

    # Typical subdirectories inside a single application installation.
    # If an /opt folder contains any of these, it is treated as an app folder
    # itself rather than a vendor container (like /opt/google or /opt/jetbrains).
    APP_INTERNAL_DIRS = Set{
      "bin", "sbin", "lib", "lib64", "lib32", "libs", "libexec",
      "share", "include", "etc", "var", "opt", "usr",
      "src", "doc", "docs", "man", "info", "redist", "resources",
      "locales", "plugins", "modules", "jre", "jbr", "jdk", "runtime",
      "data", "assets", "config", "cache", "logs", "tmp", "templates",
      "themes", "icons", "fonts", "licenses", "help", "scripts", "tools",
      "vendor", "node_modules", "contents", "app", "meta-inf", "web-inf",
    }

    getter opt_root : String
    getter runner : PrivilegedRunner
    getter store : StateStore

    def initialize(
      @store : StateStore,
      @opt_root : String = "/opt",
      @bin_dir : String = "/usr/local/bin",
      runner : PrivilegedRunner? = nil,
    )
      @runner = runner || PrivilegedRunner.new(@opt_root, @bin_dir)
    end

    PROTECTED_HOME_SUBDIRS = Set{
      "desktop", "documents", "downloads", "music", "pictures", "videos",
      "public", "templates", ".config", ".local", ".cache", ".ssh", ".gnupg",
    }

    def target_path_for(folder_name : String) : String
      File.join(@opt_root, folder_name)
    end

    def target_exists?(folder_name : String) : Bool
      return false unless Normalizer.valid_folder_name?(folder_name)
      path = target_path_for(folder_name)
      File.exists?(path) || File.symlink?(path)
    end

    def managed_in_opt_root?(target_path : String) : Bool
      root = canonical_dir(@opt_root)
      parent = canonical_dir(File.dirname(target_path))
      parent == root && Normalizer.valid_folder_name?(File.basename(target_path))
    end

    def under_opt_root?(target_path : String) : Bool
      root = canonical_dir(@opt_root)
      expanded = canonical_dir(target_path)
      prefix = root.ends_with?("/") ? root : "#{root}/"
      expanded.starts_with?(prefix) && expanded != root
    end

    # Returns true when a manually added directory is safe to delete: either
    # strictly inside `@opt_root` (including nested /opt/<vendor>/<app>) or
    # inside a non-protected path under the user's home directory.
    def can_delete_manually?(target_path : String, home_dir : String = Path.home.to_s) : Bool
      return false if target_path.strip.empty?
      return false if File.symlink?(target_path)
      return true if under_opt_root?(target_path)
      safe_user_deletable_path?(target_path, home_dir)
    rescue File::Error
      false
    end

    def safe_user_deletable_path?(target_path : String, home_dir : String = Path.home.to_s) : Bool
      home = canonical_dir(home_dir)
      expanded = canonical_dir(target_path)
      prefix = home.ends_with?("/") ? home : "#{home}/"
      return false unless expanded.starts_with?(prefix) && expanded != home

      rel = expanded[prefix.size..]
      parts = rel.split('/').reject(&.empty?)
      return false if parts.empty?
      return false if parts.size == 1 && PROTECTED_HOME_SUBDIRS.includes?(parts.first.downcase)
      true
    end

    # Best-effort read-only check whether `target_path` is owned by the host's
    # system package manager (pacman, dpkg, or rpm).
    def package_manager_owner(target_path : String) : String?
      return nil unless Dir.exists?(target_path) || File.exists?(target_path)
      sandboxed = PrivilegedRunner.sandboxed?
      spawn_prefix = sandboxed && Process.find_executable("flatpak-spawn") ? ["flatpak-spawn", "--host"] : [] of String
      env = {"LC_ALL" => "C", "LANG" => "C"}

      if sandboxed || Process.find_executable("pacman")
        res = SubprocessOutput.run(spawn_prefix + ["pacman", "-Qoq", target_path], env)
        if res.success?
          pkg = res.stdout.lines.map(&.strip).reject(&.empty?).first?
          return "pacman: #{pkg}" if pkg
        end
      end

      if sandboxed || Process.find_executable("dpkg")
        res = SubprocessOutput.run(spawn_prefix + ["dpkg", "-S", target_path], env)
        if res.success?
          line = res.stdout.lines.map(&.strip).reject(&.empty?).first?
          if line && (pkg = line.split(':', 2).first?.try(&.strip)) && !pkg.empty?
            return "dpkg: #{pkg}"
          end
        end
      end

      if sandboxed || Process.find_executable("rpm")
        res = SubprocessOutput.run(spawn_prefix + ["rpm", "-qf", "--qf", "%{NAME}\n", target_path], env)
        if res.success?
          pkg = res.stdout.lines.map(&.strip).reject(&.empty?).first?
          return "rpm: #{pkg}" if pkg
        end
      end

      nil
    rescue
      nil
    end

    # Scans `@opt_root` for existing subdirectories that are not yet tracked in
    # the state store, excluding backup/staging directories and folders without
    # executables. Pure vendor containers (e.g. /opt/google or /opt/jetbrains:
    # no direct files, no typical app-internal subdirs) are expanded one level
    # deep to propose each app subdirectory containing executables.
    def discover_unmanaged_folders(symlink_manager : SymlinkManager? = nil) : Array(UnmanagedFolderInfo)
      return [] of UnmanagedFolderInfo unless Dir.exists?(@opt_root)
      sm = symlink_manager || SymlinkManager.new(@runner)
      results = [] of UnmanagedFolderInfo

      Dir.each_child(@opt_root) do |entry|
        begin
          next if entry.starts_with?(".")
          next if entry.matches?(BACKUP_PATTERN)
          next if entry.matches?(STAGING_PATTERN)
          next unless Normalizer.valid_folder_name?(entry)

          full_path = File.join(@opt_root, entry)
          next unless Dir.exists?(full_path) && !File.symlink?(full_path)
          next unless File::Info.readable?(full_path)
          next if @store.app(entry) || @store.app_by_target_path(full_path)

          vendor_children = inspect_vendor_children(full_path)
          if vendor_children
            vendor_children.each do |child_name, child_path|
              next if @store.app_by_target_path(child_path)
              execs = sm.discover_executables(child_path)
              next if execs.empty?

              norm = Normalizer.normalize(child_name)
              results << UnmanagedFolderInfo.new(
                folder_name: child_name,
                display_name: norm.display_name,
                target_path: child_path,
                detected_version: norm.detected_version,
                executable_count: execs.size
              )
            end
          else
            execs = sm.discover_executables(full_path)
            next if execs.empty?

            norm = Normalizer.normalize(entry)
            results << UnmanagedFolderInfo.new(
              folder_name: entry,
              display_name: norm.display_name,
              target_path: full_path,
              detected_version: norm.detected_version,
              executable_count: execs.size
            )
          end
        rescue File::Error
          next
        end
      end

      results.sort_by { |f| {f.display_name.downcase, f.target_path.downcase} }
    rescue File::Error
      [] of UnmanagedFolderInfo
    end

    # Returns direct app-candidate subdirectories when `dir_path` looks like a
    # vendor container (no direct files/symlinks, no typical app-internal
    # subdirectories, and at least one readable subdirectory), or `nil` otherwise.
    private def inspect_vendor_children(dir_path : String) : Array({String, String})?
      subdirs = [] of {String, String}

      Dir.each_child(dir_path) do |child|
        next if child.starts_with?(".")
        child_path = File.join(dir_path, child)
        begin
          info = File.info(child_path, follow_symlinks: false)
          return nil if info.file? || info.symlink?
          next unless info.directory?
          return nil if APP_INTERNAL_DIRS.includes?(child.downcase)
          next if child.matches?(BACKUP_PATTERN) || child.matches?(STAGING_PATTERN)
          next unless Normalizer.valid_folder_name?(child)
          next unless File::Info.readable?(child_path)
          subdirs << {child, child_path}
        rescue File::Error
          next
        end
      end

      subdirs.empty? ? nil : subdirs
    rescue File::Error
      nil
    end

    # Registers a previously manually installed directory in Archive Installer,
    # detecting any existing .desktop launcher, icon, and CLI symlinks.
    def adopt_existing(
      path : String,
      desktop_manager : DesktopEntryManager,
      symlink_manager : SymlinkManager,
      now : Time = Time.utc,
    ) : InstalledAppRecord
      expanded = File.expand_path(path).rstrip('/')
      raise ArchiveError.new("Directory does not exist: #{path}") unless Dir.exists?(expanded)

      if @store.app_by_target_path(expanded)
        raise ArchiveError.new("This folder is already listed in Installed Programs.")
      end

      base = File.basename(expanded)
      in_opt = managed_in_opt_root?(expanded)
      norm = Normalizer.normalize(base)

      folder_name = if in_opt
                      unless Normalizer.valid_folder_name?(base)
                        raise ArchiveError.new("Invalid target folder name: #{base}")
                      end
                      if @store.app(base)
                        raise ArchiveError.new("A program with folder name '#{base}' is already registered.")
                      end
                      base
                    else
                      seed = Normalizer.valid_folder_name?(norm.folder_name) ? norm.folder_name : Normalizer.sanitize_slug(base)
                      seed = "program" if seed.empty? || !Normalizer.valid_folder_name?(seed)
                      @store.unique_folder_name(seed)
                    end

      existing_desktop = desktop_manager.find_existing_launcher_for(expanded, folder_name)
      parsed_existing = existing_desktop ? desktop_manager.parse_desktop_file(existing_desktop) : nil
      included_desktop = parsed_existing ? nil : desktop_manager.find_included_desktop_files(expanded).first?

      display_name = if parsed_existing && !parsed_existing.name.strip.empty?
                       parsed_existing.name.strip
                     elsif included_desktop && !included_desktop.name.strip.empty?
                       included_desktop.name.strip
                     else
                       norm.display_name
                     end

      icon_path = if parsed_existing && !parsed_existing.icon.empty?
                    desktop_manager.resolve_desktop_icon(parsed_existing.icon, expanded)
                  elsif included_desktop && !included_desktop.icon.empty?
                    desktop_manager.resolve_desktop_icon(included_desktop.icon, expanded)
                  end
      icon_path ||= desktop_manager.find_icons(expanded, folder_name).first?

      existing_symlinks = symlink_manager.discover_executables(expanded)
        .select(&.already_linked)
        .map(&.symlink_path)

      installed_at = begin
        File.info(expanded).modification_time.to_utc
      rescue
        now
      end

      @store.record_existing(
        folder_name: folder_name,
        normalized_name: norm.folder_name,
        display_name: display_name,
        target_path: expanded,
        version: norm.detected_version,
        desktop_file_path: existing_desktop,
        icon_path: icon_path,
        symlinks: existing_symlinks,
        remember_mapping: in_opt,
        installed_at: installed_at,
        now: now
      )
    end

    def backup_path_for(folder_name : String, now : Time = Time.utc) : String
      date_str = now.to_s("%Y-%m-%d")
      candidate = File.join(@opt_root, "#{folder_name}.bak.#{date_str}")
      return candidate unless File.exists?(candidate) || File.symlink?(candidate)

      time_str = now.to_s("%H%M%S")
      candidate_with_time = File.join(@opt_root, "#{folder_name}.bak.#{date_str}-#{time_str}")
      return candidate_with_time unless File.exists?(candidate_with_time) || File.symlink?(candidate_with_time)

      File.join(@opt_root, "#{folder_name}.bak.#{date_str}-#{time_str}#{Process.pid % 100}")
    end

    def staging_path_for(folder_name : String) : String
      File.join(@opt_root, "#{folder_name}.installing.#{Process.pid}")
    end

    def list_backups(folder_name : String? = nil, now : Time = Time.utc) : Array(BackupInfo)
      return [] of BackupInfo unless Dir.exists?(@opt_root)
      cutoff = now - BACKUP_RETENTION
      backups = [] of BackupInfo

      Dir.each_child(@opt_root) do |entry|
        begin
          match = entry.match(BACKUP_PATTERN)
          next unless match
          base = match[1]
          next if folder_name && base != folder_name

          full_path = File.join(@opt_root, entry)
          next unless Dir.exists?(full_path)

          created = parse_backup_time(match[2], match[3]?, full_path)
          backups << BackupInfo.new(
            folder_name: base,
            path: full_path,
            name: entry,
            created_at: created,
            expired: created < cutoff
          )
        rescue File::Error
          next
        end
      end

      backups.sort_by(&.created_at).reverse!
    rescue File::Error
      [] of BackupInfo
    end

    def expired_backups(now : Time = Time.utc) : Array(BackupInfo)
      list_backups(nil, now).select(&.expired)
    end

    def install(
      info : ArchiveInfo,
      folder_name : String,
      now : Time = Time.utc,
    ) : InstallResult
      unless Normalizer.valid_folder_name?(folder_name)
        raise ArchiveError.new("Invalid target folder name: #{folder_name}")
      end

      target = target_path_for(folder_name)
      overwritten = File.exists?(target) || File.symlink?(target)
      backup = overwritten ? backup_path_for(folder_name, now) : nil
      staging = staging_path_for(folder_name)
      expired = expired_backups(now).map(&.path)

      @runner.run_install(
        archive_path: info.archive_path,
        target_path: target,
        staging_path: staging,
        backup_path: backup,
        single_root_dir: info.single_root_dir,
        expired_backups: expired
      )

      display = if existing = @store.app(folder_name)
                  existing.display_name
                elsif folder_name == info.normalized_name
                  info.display_name
                else
                  Normalizer.normalize(folder_name).display_name
                end

      record = @store.record_install(
        folder_name: folder_name,
        normalized_name: info.normalized_name,
        display_name: display,
        target_path: target,
        archive_name: info.archive_name,
        version: info.detected_version,
        overwritten: overwritten,
        backup_path: backup,
        now: now
      )

      @store.record_backup_cleanup(expired, "*", now) unless expired.empty?

      InstallResult.new(
        folder_name: folder_name,
        target_path: target,
        overwritten: overwritten,
        backup_path: backup,
        cleaned_backups: expired,
        app_record: record
      )
    end

    # Atomically installs a pre-built (or preserved failed-build) directory
    # into `@opt_root/<folder_name>` with the same backup and state tracking as
    # regular archive installs.
    def install_built_directory(
      info : ArchiveInfo,
      folder_name : String,
      source_dir : String,
      now : Time = Time.utc,
    ) : InstallResult
      unless Normalizer.valid_folder_name?(folder_name)
        raise ArchiveError.new("Invalid target folder name: #{folder_name}")
      end

      target = target_path_for(folder_name)
      overwritten = File.exists?(target) || File.symlink?(target)
      backup = overwritten ? backup_path_for(folder_name, now) : nil
      staging = staging_path_for(folder_name)
      expired = expired_backups(now).map(&.path)

      @runner.run_install_directory(
        source_dir: source_dir,
        target_path: target,
        staging_path: staging,
        backup_path: backup,
        expired_backups: expired
      )

      display = if existing = @store.app(folder_name)
                  existing.display_name
                elsif folder_name == info.normalized_name
                  info.display_name
                else
                  Normalizer.normalize(folder_name).display_name
                end

      record = @store.record_install(
        folder_name: folder_name,
        normalized_name: info.normalized_name,
        display_name: display,
        target_path: target,
        archive_name: info.archive_name,
        version: info.detected_version,
        overwritten: overwritten,
        backup_path: backup,
        now: now
      )

      @store.record_backup_cleanup(expired, "*", now) unless expired.empty?

      InstallResult.new(
        folder_name: folder_name,
        target_path: target,
        overwritten: overwritten,
        backup_path: backup,
        cleaned_backups: expired,
        app_record: record
      )
    end

    def rollback(folder_name : String, backup : BackupInfo, now : Time = Time.utc) : String
      unless Normalizer.valid_folder_name?(folder_name)
        raise ArchiveError.new("Invalid folder name: #{folder_name}")
      end
      target = target_path_for(folder_name)
      stash = backup_path_for(folder_name, now)
      @runner.run_rollback(target, backup.path, stash)
      @store.record_rollback(folder_name, backup.path, stash, now)
      stash
    end

    def delete_backups(backups : Array(BackupInfo), folder_name : String = "*", now : Time = Time.utc) : Nil
      return if backups.empty?
      paths = backups.map(&.path)
      @runner.run_remove_paths(paths)
      @store.record_backup_cleanup(paths, folder_name, now)
    end

    def cleanup_expired_backups(now : Time = Time.utc) : Array(BackupInfo)
      expired = expired_backups(now)
      delete_backups(expired, "*", now)
      expired
    end

    def uninstall(
      folder_name : String,
      remove_backups : Bool = true,
      remove_files : Bool = true,
      allow_manual_delete : Bool = false,
      home_dir : String = Path.home.to_s,
      now : Time = Time.utc,
    ) : Nil
      unless Normalizer.valid_folder_name?(folder_name)
        raise ArchiveError.new("Invalid folder name: #{folder_name}")
      end

      record = @store.app(folder_name)
      target = record ? record.target_path : target_path_for(folder_name)
      in_opt = managed_in_opt_root?(target)
      under_opt = under_opt_root?(target)
      deleted_files = false

      if remove_files
        if in_opt || (allow_manual_delete && under_opt)
          opt_paths = [] of String
          opt_paths << target if File.exists?(target) || File.symlink?(target)

          if remove_backups && in_opt
            list_backups(folder_name, now).each { |b| opt_paths << b.path }
          end

          unless opt_paths.empty?
            @runner.run_remove_paths(opt_paths)
            deleted_files = true
          end
        elsif allow_manual_delete && safe_user_deletable_path?(target, home_dir)
          if File.exists?(target) && !File.symlink?(target)
            FileUtils.rm_rf(target)
            deleted_files = true
          end
        end
      end

      if record
        if !record.symlinks.empty?
          @runner.run_sync_symlinks([] of {String, String}, record.symlinks)
        end
        if (desktop = record.desktop_file_path) && File.file?(desktop)
          can_remove_desktop = if allow_manual_delete
                                 writable_path?(desktop) || writable_path?(File.dirname(desktop))
                               else
                                 remove_files || File.basename(desktop).starts_with?("archive-installer-")
                               end
          if can_remove_desktop
            File.delete(desktop) rescue nil
            if updater = Process.find_executable("update-desktop-database")
              SubprocessOutput.run([updater, "-q", File.dirname(desktop)], {"LC_ALL" => "C", "LANG" => "C"}) rescue nil
            end
          end
        end
      end

      details = if !remove_files || (!in_opt && !deleted_files)
                  "Removed from list"
                elsif allow_manual_delete
                  "Deleted manually added program"
                elsif remove_backups
                  "Removed program and backups"
                else
                  "Removed program"
                end

      @store.record_uninstall(folder_name, details, now)
    end

    # Stops tracking a program in Archive Installer without deleting its
    # installation directory, backups, desktop launcher, or CLI symlinks.
    def remove_from_list(folder_name : String, now : Time = Time.utc) : Nil
      unless Normalizer.valid_folder_name?(folder_name)
        raise ArchiveError.new("Invalid folder name: #{folder_name}")
      end

      record = @store.app(folder_name)
      @store.record_removed_from_list(folder_name, record.try(&.target_path), now)
    end

    def free_space_bytes : UInt64?
      check_path = Dir.exists?(@opt_root) ? @opt_root : "/"
      df = Process.find_executable("df") || "/usr/bin/df"
      res = SubprocessOutput.run([df, "-B1", "--output=avail", check_path], {"LC_ALL" => "C", "LANG" => "C"})
      return nil unless res.success?
      lines = res.stdout.lines.map(&.strip).reject(&.empty?)
      lines.last?.try(&.to_u64?)
    rescue
      nil
    end

    private def writable_path?(path : String) : Bool
      File::Info.writable?(path)
    rescue File::Error
      false
    end

    private def canonical_dir(path : String) : String
      File.realpath(path).rstrip('/')
    rescue
      File.expand_path(path).rstrip('/')
    end

    private def parse_backup_time(date_str : String, time_str : String?, full_path : String) : Time
      if time_str
        Time.parse("#{date_str} #{time_str}", "%Y-%m-%d %H%M%S", Time::Location::UTC)
      else
        # Combine date with filesystem mtime if on the same date, else midnight UTC
        parsed = Time.parse(date_str, "%Y-%m-%d", Time::Location::UTC)
        mtime = File.info(full_path).modification_time.to_utc
        mtime.to_s("%Y-%m-%d") == date_str ? mtime : parsed
      end
    rescue
      begin
        File.info(full_path).modification_time.to_utc
      rescue File::Error
        Time.utc
      end
    end
  end
end
