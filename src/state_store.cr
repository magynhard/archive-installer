require "c/sched"
require "json"
require "uuid"
require "./xdg_paths"

module ArchiveInstaller
  # Lightweight atomic lock that never calls `Fiber.suspend` (safe on the GTK
  # main thread while `g_application_run` blocks Crystal's default scheduler)
  # and imposes no OS-thread ownership restriction (safe if Crystal migrates a
  # fiber across OS threads while performing file I/O).
  class AtomicLock
    @state = Atomic(Int32).new(0)

    def synchronize(&)
      lock
      begin
        yield
      ensure
        unlock
      end
    end

    def lock : Nil
      spins = 0
      while @state.swap(1, :acquire) != 0
        while @state.get(:relaxed) != 0
          spins += 1
          if spins < 64
            Intrinsics.pause
          else
            LibC.sched_yield
          end
        end
      end
    end

    def unlock : Nil
      @state.set(0, :release)
    end
  end

  class InstalledAppRecord
    include JSON::Serializable

    property folder_name : String
    property normalized_name : String
    property display_name : String
    property target_path : String
    property current_version : String?
    property last_archive : String
    property desktop_file_path : String?
    property icon_path : String?
    property symlinks : Array(String)
    property installed_at : String
    property updated_at : String

    def initialize(
      @folder_name : String,
      @normalized_name : String,
      @display_name : String,
      @target_path : String,
      @current_version : String?,
      @last_archive : String,
      @desktop_file_path : String? = nil,
      @icon_path : String? = nil,
      @symlinks : Array(String) = [] of String,
      @installed_at : String = Time.utc.to_rfc3339,
      @updated_at : String = Time.utc.to_rfc3339,
    )
    end
  end

  class HistoryEvent
    include JSON::Serializable

    property id : String
    property timestamp : String
    property action : String
    property folder_name : String
    property display_name : String
    property target_path : String
    property archive_name : String?
    property version : String?
    property backup_path : String?
    property details : String?

    def initialize(
      @action : String,
      @folder_name : String,
      @display_name : String,
      @target_path : String,
      @archive_name : String? = nil,
      @version : String? = nil,
      @backup_path : String? = nil,
      @details : String? = nil,
      @timestamp : String = Time.utc.to_rfc3339,
      @id : String = UUID.random.to_s,
    )
    end
  end

  class StateData
    include JSON::Serializable

    property version : Int32 = 1
    property mappings : Hash(String, String) = {} of String => String
    property apps : Hash(String, InstalledAppRecord) = {} of String => InstalledAppRecord
    property events : Array(HistoryEvent) = [] of HistoryEvent
    property last_update_check_at : String? = nil

    def initialize
    end
  end

  class StateStore
    getter data_dir : String
    getter state_path : String
    getter state : StateData
    @mutex = AtomicLock.new

    def self.default_data_dir : String
      File.join(XdgPaths.host_data_home, XdgPaths::APP_DATA_DIR_NAME)
    end

    # One-time migration for existing Flatpak users upgrading from builds that
    # stored `state.json` under `~/.var/app/<app-id>/data/...` instead of the
    # shared host `~/.local/share/de.magynhard.ArchiveInstaller/state.json`.
    def self.migrate_legacy_flatpak_state(
      target_dir : String,
      legacy_dir : String? = XdgPaths.legacy_flatpak_data_dir,
    ) : Bool
      return false unless legacy_dir && !legacy_dir.empty?
      return false if File.expand_path(target_dir) == File.expand_path(legacy_dir)

      target_state = File.join(target_dir, "state.json")
      legacy_state = File.join(legacy_dir, "state.json")
      return false if File.file?(target_state)
      return false unless File.file?(legacy_state)

      Dir.mkdir_p(target_dir)
      tmp_path = "#{target_state}.migrating.#{Process.pid}"
      File.write(tmp_path, File.read(legacy_state))
      File.rename(tmp_path, target_state)
      true
    rescue
      false
    end

    def initialize(
      @data_dir : String = StateStore.default_data_dir,
      migrate_legacy : Bool? = nil,
    )
      should_migrate = migrate_legacy.nil? ? (@data_dir == StateStore.default_data_dir) : migrate_legacy
      StateStore.migrate_legacy_flatpak_state(@data_dir) if should_migrate
      @state_path = File.join(@data_dir, "state.json")
      @state = load_state
    end

    def reload : Nil
      @mutex.synchronize do
        @state = load_state
      end
    end

    def last_update_check_at : String?
      @mutex.synchronize do
        @state.last_update_check_at
      end
    end

    def record_update_check(now : Time = Time.utc) : Nil
      @mutex.synchronize do
        @state.last_update_check_at = now.to_rfc3339
        save_unlocked!
      end
    end

    def suggested_folder_name(normalized_name : String) : String
      @mutex.synchronize do
        @state.mappings[normalized_name]? || normalized_name
      end
    end

    def remember_mapping(normalized_name : String, chosen_folder_name : String) : Nil
      @mutex.synchronize do
        if chosen_folder_name == normalized_name
          @state.mappings.delete(normalized_name)
        else
          @state.mappings[normalized_name] = chosen_folder_name
        end
        save_unlocked!
      end
    end

    def app(folder_name : String) : InstalledAppRecord?
      @mutex.synchronize do
        @state.apps[folder_name]?
      end
    end

    def app_by_target_path(target_path : String) : InstalledAppRecord?
      needle = canonical_path(target_path)
      @mutex.synchronize do
        @state.apps.values.find { |rec| canonical_path(rec.target_path) == needle }
      end
    end

    def unique_folder_name(base_name : String) : String
      @mutex.synchronize do
        candidate = base_name
        suffix = 2
        while @state.apps.has_key?(candidate)
          candidate = "#{base_name}-#{suffix}"
          suffix += 1
        end
        candidate
      end
    end

    def apps : Array(InstalledAppRecord)
      @mutex.synchronize do
        @state.apps.values.sort_by { |a| a.display_name.downcase }
      end
    end

    def all_events : Array(HistoryEvent)
      @mutex.synchronize do
        @state.events.sort_by(&.timestamp).reverse!
      end
    end

    def events_for(folder_name : String) : Array(HistoryEvent)
      @mutex.synchronize do
        @state.events.select { |e| e.folder_name == folder_name }.sort_by(&.timestamp).reverse!
      end
    end

    def record_install(
      folder_name : String,
      normalized_name : String,
      display_name : String,
      target_path : String,
      archive_name : String,
      version : String?,
      overwritten : Bool,
      backup_path : String? = nil,
      now : Time = Time.utc,
    ) : InstalledAppRecord
      @mutex.synchronize do
        ts = now.to_rfc3339
        existing = @state.apps[folder_name]?

        record = if existing
                   existing.normalized_name = normalized_name
                   existing.display_name = display_name if existing.display_name.empty?
                   existing.target_path = target_path
                   existing.current_version = version
                   existing.last_archive = archive_name
                   existing.updated_at = ts
                   existing
                 else
                   InstalledAppRecord.new(
                     folder_name: folder_name,
                     normalized_name: normalized_name,
                     display_name: display_name,
                     target_path: target_path,
                     current_version: version,
                     last_archive: archive_name,
                     installed_at: ts,
                     updated_at: ts
                   )
                 end

        @state.apps[folder_name] = record

        if folder_name != normalized_name
          @state.mappings[normalized_name] = folder_name
        end

        @state.events << HistoryEvent.new(
          action: overwritten ? "overwritten" : "installed",
          folder_name: folder_name,
          display_name: record.display_name,
          target_path: target_path,
          archive_name: archive_name,
          version: version,
          backup_path: backup_path,
          timestamp: ts
        )

        save_unlocked!
        record
      end
    end

    def record_existing(
      folder_name : String,
      normalized_name : String,
      display_name : String,
      target_path : String,
      version : String? = nil,
      desktop_file_path : String? = nil,
      icon_path : String? = nil,
      symlinks : Array(String) = [] of String,
      remember_mapping : Bool = false,
      installed_at : Time = Time.utc,
      now : Time = Time.utc,
    ) : InstalledAppRecord
      @mutex.synchronize do
        ts = now.to_rfc3339
        record = InstalledAppRecord.new(
          folder_name: folder_name,
          normalized_name: normalized_name,
          display_name: display_name,
          target_path: target_path,
          current_version: version,
          last_archive: "",
          desktop_file_path: desktop_file_path,
          icon_path: icon_path,
          symlinks: symlinks.uniq.sort,
          installed_at: installed_at.to_rfc3339,
          updated_at: ts
        )
        @state.apps[folder_name] = record

        if remember_mapping && folder_name != normalized_name
          @state.mappings[normalized_name] = folder_name
        end

        @state.events << HistoryEvent.new(
          action: "added",
          folder_name: folder_name,
          display_name: record.display_name,
          target_path: target_path,
          version: version,
          details: target_path,
          timestamp: ts
        )

        save_unlocked!
        record
      end
    end

    def update_integration(
      folder_name : String,
      desktop_file_path : String? = nil,
      update_desktop : Bool = false,
      icon_path : String? = nil,
      update_icon : Bool = false,
      display_name : String? = nil,
      symlinks : Array(String)? = nil,
      now : Time = Time.utc,
    ) : InstalledAppRecord?
      @mutex.synchronize do
        record = @state.apps[folder_name]?
        return nil unless record
        ts = now.to_rfc3339

        if update_desktop
          record.desktop_file_path = desktop_file_path
          @state.events << HistoryEvent.new(
            action: "desktop_updated",
            folder_name: folder_name,
            display_name: display_name || record.display_name,
            target_path: record.target_path,
            details: desktop_file_path,
            timestamp: ts
          )
        end

        if update_icon
          record.icon_path = icon_path
        end

        if display_name && !display_name.empty?
          record.display_name = display_name
        end

        if symlinks
          record.symlinks = symlinks.uniq.sort
          @state.events << HistoryEvent.new(
            action: "symlinks_updated",
            folder_name: folder_name,
            display_name: record.display_name,
            target_path: record.target_path,
            details: symlinks.empty? ? nil : symlinks.join(", "),
            timestamp: ts
          )
        end

        record.updated_at = ts
        save_unlocked!
        record
      end
    end

    def record_rollback(folder_name : String, backup_path : String, new_backup_path : String? = nil, now : Time = Time.utc) : Nil
      @mutex.synchronize do
        record = @state.apps[folder_name]?
        display = record ? record.display_name : folder_name
        target = record ? record.target_path : File.join("/opt", folder_name)
        ts = now.to_rfc3339

        if record
          record.updated_at = ts
        end

        @state.events << HistoryEvent.new(
          action: "rolled_back",
          folder_name: folder_name,
          display_name: display,
          target_path: target,
          backup_path: backup_path,
          details: new_backup_path,
          timestamp: ts
        )
        save_unlocked!
      end
    end

    def record_uninstall(folder_name : String, details : String? = nil, now : Time = Time.utc) : Nil
      @mutex.synchronize do
        record = @state.apps.delete(folder_name)
        display = record ? record.display_name : folder_name
        target = record ? record.target_path : File.join("/opt", folder_name)

        @state.events << HistoryEvent.new(
          action: "uninstalled",
          folder_name: folder_name,
          display_name: display,
          target_path: target,
          details: details,
          timestamp: now.to_rfc3339
        )
        save_unlocked!
      end
    end

    def record_removed_from_list(folder_name : String, details : String? = nil, now : Time = Time.utc) : Nil
      @mutex.synchronize do
        record = @state.apps.delete(folder_name)
        display = record ? record.display_name : folder_name
        target = record ? record.target_path : File.join("/opt", folder_name)

        @state.events << HistoryEvent.new(
          action: "removed",
          folder_name: folder_name,
          display_name: display,
          target_path: target,
          details: details || target,
          timestamp: now.to_rfc3339
        )
        save_unlocked!
      end
    end

    def record_backup_cleanup(removed_backups : Array(String), folder_name : String = "*", now : Time = Time.utc) : Nil
      return if removed_backups.empty?
      @mutex.synchronize do
        record = @state.apps[folder_name]?
        display = record ? record.display_name : "System"
        target = record ? record.target_path : "/opt"

        @state.events << HistoryEvent.new(
          action: removed_backups.size == 1 && folder_name != "*" ? "backup_deleted" : "backups_cleaned",
          folder_name: folder_name,
          display_name: display,
          target_path: target,
          details: removed_backups.map { |p| File.basename(p) }.join(", "),
          timestamp: now.to_rfc3339
        )
        save_unlocked!
      end
    end

    def save! : Nil
      @mutex.synchronize do
        save_unlocked!
      end
    end

    private def save_unlocked! : Nil
      Dir.mkdir_p(@data_dir)
      tmp = "#{@state_path}.tmp.#{Process.pid}"
      File.write(tmp, @state.to_pretty_json)
      File.rename(tmp, @state_path)
    end

    private def canonical_path(path : String) : String
      File.realpath(path).rstrip('/')
    rescue
      File.expand_path(path).rstrip('/')
    end

    private def load_state : StateData
      return StateData.new unless File.file?(@state_path)
      StateData.from_json(File.read(@state_path))
    rescue ex
      # Preserve corrupted file rather than crashing on startup
      backup = "#{@state_path}.corrupt.#{Time.utc.to_unix}"
      File.rename(@state_path, backup) rescue nil
      StateData.new
    end
  end
end
