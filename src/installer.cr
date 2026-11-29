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
    detected_version : String?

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

    # Scans `@opt_root` for existing subdirectories that are not yet tracked in
    # the state store, excluding backup and staging directories.
    def discover_unmanaged_folders : Array(UnmanagedFolderInfo)
      return [] of UnmanagedFolderInfo unless Dir.exists?(@opt_root)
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

          norm = Normalizer.normalize(entry)
          results << UnmanagedFolderInfo.new(
            folder_name: entry,
            display_name: norm.display_name,
            target_path: full_path,
            detected_version: norm.detected_version
          )
        rescue File::Error
          next
        end
      end

      results.sort_by { |f| f.display_name.downcase }
    rescue File::Error
      [] of UnmanagedFolderInfo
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
      now : Time = Time.utc,
    ) : Nil
      unless Normalizer.valid_folder_name?(folder_name)
        raise ArchiveError.new("Invalid folder name: #{folder_name}")
      end

      record = @store.app(folder_name)
      target = record ? record.target_path : target_path_for(folder_name)
      in_opt = managed_in_opt_root?(target)

      if remove_files && in_opt
        opt_paths = [] of String
        opt_paths << target if File.exists?(target) || File.symlink?(target)

        if remove_backups
          list_backups(folder_name, now).each { |b| opt_paths << b.path }
        end

        @runner.run_remove_paths(opt_paths) unless opt_paths.empty?
      end

      if record
        if !record.symlinks.empty?
          @runner.run_sync_symlinks([] of {String, String}, record.symlinks)
        end
        if (desktop = record.desktop_file_path) && File.file?(desktop)
          if remove_files || File.basename(desktop).starts_with?("archive-installer-")
            File.delete(desktop) rescue nil
          end
        end
      end

      details = if !remove_files || !in_opt
                  "Removed from list"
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
