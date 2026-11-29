require "./desktop_entry"
require "./installer"
require "./state_store"
require "./symlink_manager"

module ArchiveInstaller
  enum HealthIssueKind
    MissingDirectory
    BrokenSymlink
    MissingDesktopFile
    BrokenDesktopExec

    def code : String
      case self
      when .missing_directory?    then "missing_directory"
      when .broken_symlink?       then "broken_symlink"
      when .missing_desktop_file? then "missing_desktop_file"
      when .broken_desktop_exec?  then "broken_desktop_exec"
      else                             "unknown"
      end
    end
  end

  record HealthIssue,
    kind : HealthIssueKind,
    target : String,
    detail : String

  record AppHealth,
    issues : Array(HealthIssue) do
    def healthy? : Bool
      issues.empty?
    end

    def missing_directory? : Bool
      issues.any?(&.kind.missing_directory?)
    end

    def broken_symlinks : Array(String)
      issues.select(&.kind.broken_symlink?).map(&.target)
    end

    def missing_desktop? : Bool
      issues.any?(&.kind.missing_desktop_file?)
    end

    def broken_desktop_exec? : Bool
      issues.any?(&.kind.broken_desktop_exec?)
    end

    def auto_repairable? : Bool
      !broken_symlinks.empty? || missing_desktop?
    end
  end

  record RepairResult,
    removed_symlinks : Array(String),
    cleared_missing_desktop : Bool,
    remaining_issues : Array(HealthIssue)

  record StorageSummary,
    app_bytes : Hash(String, UInt64),
    backup_bytes : Hash(String, UInt64),
    total_apps_bytes : UInt64,
    total_backups_bytes : UInt64 do
    def total_bytes : UInt64
      total_apps_bytes + total_backups_bytes
    end

    def app_size(folder_name : String) : UInt64?
      app_bytes[folder_name]?
    end

    def backup_size(path : String) : UInt64?
      backup_bytes[path]?
    end

    def backups_size_for(backups : Array(BackupInfo)) : UInt64
      backups.sum(0_u64) { |b| backup_bytes[b.path]? || 0_u64 }
    end
  end

  module HealthChecker
    extend self

    def check(rec : InstalledAppRecord, desktop_manager : DesktopEntryManager) : AppHealth
      issues = [] of HealthIssue

      dir_exists = safe_dir_exists?(rec.target_path)
      unless dir_exists
        issues << HealthIssue.new(
          kind: HealthIssueKind::MissingDirectory,
          target: rec.target_path,
          detail: "Installation folder is missing on disk."
        )
      end

      app_root = canonical_dir(rec.target_path)
      app_prefix = "#{app_root}/"

      rec.symlinks.each do |link_path|
        if !safe_symlink?(link_path)
          issues << HealthIssue.new(
            kind: HealthIssueKind::BrokenSymlink,
            target: link_path,
            detail: "Tracked CLI symlink is missing."
          )
        else
          resolved = begin
            File.realpath(link_path)
          rescue File::Error
            nil
          end

          if resolved.nil? || !safe_file_exists?(resolved)
            issues << HealthIssue.new(
              kind: HealthIssueKind::BrokenSymlink,
              target: link_path,
              detail: "CLI symlink target no longer exists."
            )
          elsif dir_exists && !(resolved == app_root || resolved.starts_with?(app_prefix))
            issues << HealthIssue.new(
              kind: HealthIssueKind::BrokenSymlink,
              target: link_path,
              detail: "CLI symlink points outside the installation folder."
            )
          end
        end
      end

      if desktop_path = rec.desktop_file_path
        if !safe_file_exists?(desktop_path)
          issues << HealthIssue.new(
            kind: HealthIssueKind::MissingDesktopFile,
            target: desktop_path,
            detail: "Desktop launcher file is missing."
          )
        elsif parsed = desktop_manager.parse_desktop_file(desktop_path)
          if (exec_cmd = extract_exec_command(parsed.exec_line)) && exec_cmd.starts_with?("/")
            unless safe_file_exists?(exec_cmd)
              issues << HealthIssue.new(
                kind: HealthIssueKind::BrokenDesktopExec,
                target: exec_cmd,
                detail: "Desktop launcher executable does not exist."
              )
            end
          end
        end
      end

      AppHealth.new(issues)
    end

    def repair(
      rec : InstalledAppRecord,
      store : StateStore,
      installer : Installer,
      desktop_manager : DesktopEntryManager,
    ) : RepairResult
      health = check(rec, desktop_manager)
      broken_links = health.broken_symlinks
      removed_links = [] of String
      cleared_desktop = false

      unless broken_links.empty?
        # Delete any dangling symlinks that still exist on disk inside bin_dir
        to_unlink = broken_links.select do |link_path|
          safe_symlink?(link_path) && !safe_file_exists?(link_path)
        end
        unless to_unlink.empty?
          installer.runner.run_sync_symlinks([] of {String, String}, to_unlink)
        end

        valid_links = rec.symlinks.reject { |l| broken_links.includes?(l) }
        store.update_integration(rec.folder_name, symlinks: valid_links)
        removed_links = broken_links
      end

      if health.missing_desktop?
        store.update_integration(rec.folder_name, desktop_file_path: nil, update_desktop: true)
        cleared_desktop = true
      end

      updated_rec = store.app(rec.folder_name) || rec
      remaining = check(updated_rec, desktop_manager).issues
      RepairResult.new(
        removed_symlinks: removed_links,
        cleared_missing_desktop: cleared_desktop,
        remaining_issues: remaining
      )
    end

    def extract_exec_command(exec_line : String) : String?
      s = exec_line.strip
      return nil if s.empty?

      if s.starts_with?('"')
        i = 1
        buf = String::Builder.new
        while i < s.size
          ch = s[i]
          if ch == '\\' && i + 1 < s.size
            buf << s[i + 1]
            i += 2
            next
          elsif ch == '"'
            break
          end
          buf << ch
          i += 1
        end
        cmd = buf.to_s
        return cmd.empty? ? nil : cmd
      elsif s.starts_with?('\'')
        end_idx = s.index('\'', 1)
        cmd = end_idx ? s[1...end_idx] : s[1..]
        return cmd.empty? ? nil : cmd
      else
        token = s.split(/\s+/, 2).first
        return token.empty? ? nil : token
      end
    end

    private def canonical_dir(path : String) : String
      File.realpath(path).rstrip('/')
    rescue File::Error
      File.expand_path(path).rstrip('/')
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

    private def safe_symlink?(path : String) : Bool
      File.symlink?(path)
    rescue File::Error
      false
    end
  end

  module DiskUsage
    extend self

    # Recursively sums regular file byte sizes inside `path` without following
    # symlinks, safely skipping unreadable entries or directories.
    def directory_size_bytes(path : String) : UInt64
      return 0_u64 unless safe_exists?(path)
      total = 0_u64
      stack = [path]

      while dir = stack.pop?
        begin
          Dir.each_child(dir) do |entry|
            full = File.join(dir, entry)
            begin
              info = File.info(full, follow_symlinks: false)
              if info.directory?
                stack << full
              elsif info.file?
                total += info.size.to_u64
              end
            rescue File::Error
              next
            end
          end
        rescue File::Error
          next
        end
      end

      total
    end

    def measure_all(apps : Array(InstalledAppRecord), backups : Array(BackupInfo)) : StorageSummary
      app_bytes = {} of String => UInt64
      backup_bytes = {} of String => UInt64
      total_apps = 0_u64
      total_backups = 0_u64

      apps.each do |app|
        sz = directory_size_bytes(app.target_path)
        app_bytes[app.folder_name] = sz
        total_apps += sz
      end

      backups.each do |bak|
        sz = directory_size_bytes(bak.path)
        backup_bytes[bak.path] = sz
        total_backups += sz
      end

      StorageSummary.new(
        app_bytes: app_bytes,
        backup_bytes: backup_bytes,
        total_apps_bytes: total_apps,
        total_backups_bytes: total_backups
      )
    end

    private def safe_exists?(path : String) : Bool
      Dir.exists?(path)
    rescue File::Error
      false
    end
  end
end
