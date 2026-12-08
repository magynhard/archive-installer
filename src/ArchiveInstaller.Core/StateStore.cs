using System.Text.Json;
using System.Text.Json.Serialization;
using ArchiveInstaller.Core.Json;
using ArchiveInstaller.Core.Platform;

namespace ArchiveInstaller.Core;

public sealed class InstalledAppRecord
{
    [JsonPropertyName("folder_name")]
    public string FolderName { get; set; } = string.Empty;

    [JsonPropertyName("normalized_name")]
    public string NormalizedName { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("target_path")]
    public string TargetPath { get; set; } = string.Empty;

    [JsonPropertyName("current_version")]
    public string? CurrentVersion { get; set; }

    [JsonPropertyName("last_archive")]
    public string LastArchive { get; set; } = string.Empty;

    [JsonPropertyName("desktop_file_path")]
    public string? DesktopFilePath { get; set; }

    [JsonPropertyName("icon_path")]
    public string? IconPath { get; set; }

    [JsonPropertyName("symlinks")]
    public List<string> Symlinks { get; set; } = [];

    [JsonPropertyName("installed_at")]
    public string InstalledAt { get; set; } = UnixFs.FormatRfc3339(DateTimeOffset.UtcNow);

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; set; } = UnixFs.FormatRfc3339(DateTimeOffset.UtcNow);

    public InstalledAppRecord Clone() => new()
    {
        FolderName = FolderName,
        NormalizedName = NormalizedName,
        DisplayName = DisplayName,
        TargetPath = TargetPath,
        CurrentVersion = CurrentVersion,
        LastArchive = LastArchive,
        DesktopFilePath = DesktopFilePath,
        IconPath = IconPath,
        Symlinks = [.. Symlinks],
        InstalledAt = InstalledAt,
        UpdatedAt = UpdatedAt,
    };
}

public sealed class HistoryEvent
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = UnixFs.FormatRfc3339(DateTimeOffset.UtcNow);

    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("folder_name")]
    public string FolderName { get; set; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("target_path")]
    public string TargetPath { get; set; } = string.Empty;

    [JsonPropertyName("archive_name")]
    public string? ArchiveName { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("backup_path")]
    public string? BackupPath { get; set; }

    [JsonPropertyName("details")]
    public string? Details { get; set; }
}

public sealed class StateData
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("mappings")]
    public Dictionary<string, string> Mappings { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("apps")]
    public Dictionary<string, InstalledAppRecord> Apps { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("events")]
    public List<HistoryEvent> Events { get; set; } = [];

    [JsonPropertyName("last_update_check_at")]
    public string? LastUpdateCheckAt { get; set; }

    [JsonPropertyName("cli_command_disabled")]
    public bool CliCommandDisabled { get; set; }
}

public sealed class StateStore
{
    private readonly Lock _lock = new();
    private StateData _state;

    public string DataDir { get; }
    public string StatePath { get; }

    public static string DefaultDataDir() =>
        Path.Combine(XdgPaths.HostDataHome(), XdgPaths.AppDataDirName);

    public static bool MigrateLegacyFlatpakState(string targetDir, string? legacyDir = null)
    {
        try
        {
            legacyDir ??= XdgPaths.LegacyFlatpakDataDir();
            if (string.IsNullOrEmpty(legacyDir))
            {
                return false;
            }

            if (Path.GetFullPath(targetDir) == Path.GetFullPath(legacyDir))
            {
                return false;
            }

            var targetState = Path.Combine(targetDir, "state.json");
            var legacyState = Path.Combine(legacyDir, "state.json");
            if (File.Exists(targetState) || !File.Exists(legacyState))
            {
                return false;
            }

            Directory.CreateDirectory(targetDir);
            var tmpPath = $"{targetState}.migrating.{Environment.ProcessId}";
            File.WriteAllText(tmpPath, File.ReadAllText(legacyState));
            File.Move(tmpPath, targetState, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public StateStore(string? dataDir = null, bool? migrateLegacy = null)
    {
        var defaultDir = DefaultDataDir();
        DataDir = dataDir ?? defaultDir;
        var shouldMigrate = migrateLegacy ?? (DataDir == defaultDir);
        if (shouldMigrate)
        {
            MigrateLegacyFlatpakState(DataDir);
        }

        StatePath = Path.Combine(DataDir, "state.json");
        _state = LoadState();
    }

    public void Reload()
    {
        lock (_lock)
        {
            _state = LoadState();
        }
    }

    public string? LastUpdateCheckAt
    {
        get
        {
            lock (_lock)
            {
                return _state.LastUpdateCheckAt;
            }
        }
    }

    public bool CliCommandDisabled
    {
        get
        {
            lock (_lock)
            {
                return _state.CliCommandDisabled;
            }
        }
    }

    public void SetCliCommandDisabled(bool disabled)
    {
        lock (_lock)
        {
            if (_state.CliCommandDisabled == disabled)
            {
                return;
            }

            _state.CliCommandDisabled = disabled;
            SaveUnlocked();
        }
    }

    public void RecordUpdateCheck(DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            _state.LastUpdateCheckAt = UnixFs.FormatRfc3339(now ?? DateTimeOffset.UtcNow);
            SaveUnlocked();
        }
    }

    public string SuggestedFolderName(string normalizedName)
    {
        lock (_lock)
        {
            return _state.Mappings.TryGetValue(normalizedName, out var mapped) ? mapped : normalizedName;
        }
    }

    public void RememberMapping(string normalizedName, string chosenFolderName)
    {
        lock (_lock)
        {
            if (chosenFolderName == normalizedName)
            {
                _state.Mappings.Remove(normalizedName);
            }
            else
            {
                _state.Mappings[normalizedName] = chosenFolderName;
            }

            SaveUnlocked();
        }
    }

    public InstalledAppRecord? App(string folderName)
    {
        lock (_lock)
        {
            return _state.Apps.TryGetValue(folderName, out var rec) ? rec : null;
        }
    }

    public InstalledAppRecord? AppByTargetPath(string targetPath)
    {
        var needle = UnixFs.CanonicalDir(targetPath);
        lock (_lock)
        {
            return _state.Apps.Values.FirstOrDefault(rec => UnixFs.CanonicalDir(rec.TargetPath) == needle);
        }
    }

    public string UniqueFolderName(string baseName)
    {
        lock (_lock)
        {
            var candidate = baseName;
            var suffix = 2;
            while (_state.Apps.ContainsKey(candidate))
            {
                candidate = $"{baseName}-{suffix}";
                suffix++;
            }

            return candidate;
        }
    }

    public List<InstalledAppRecord> Apps()
    {
        lock (_lock)
        {
            return _state.Apps.Values
                .OrderBy(a => a.DisplayName.ToLowerInvariant(), StringComparer.Ordinal)
                .ToList();
        }
    }

    public List<HistoryEvent> AllEvents()
    {
        lock (_lock)
        {
            return _state.Events
                .Select((e, index) => (Event: e, Index: index))
                .OrderByDescending(x => x.Event.Timestamp, StringComparer.Ordinal)
                .ThenByDescending(x => x.Index)
                .Select(x => x.Event)
                .ToList();
        }
    }

    public List<HistoryEvent> EventsFor(string folderName)
    {
        lock (_lock)
        {
            return _state.Events
                .Select((e, index) => (Event: e, Index: index))
                .Where(x => x.Event.FolderName == folderName)
                .OrderByDescending(x => x.Event.Timestamp, StringComparer.Ordinal)
                .ThenByDescending(x => x.Index)
                .Select(x => x.Event)
                .ToList();
        }
    }

    public InstalledAppRecord RecordInstall(
        string folderName,
        string normalizedName,
        string displayName,
        string targetPath,
        string archiveName,
        string? version,
        bool overwritten,
        string? backupPath = null,
        DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            var ts = UnixFs.FormatRfc3339(now ?? DateTimeOffset.UtcNow);
            InstalledAppRecord record;
            if (_state.Apps.TryGetValue(folderName, out var existing))
            {
                existing.NormalizedName = normalizedName;
                if (string.IsNullOrEmpty(existing.DisplayName))
                {
                    existing.DisplayName = displayName;
                }

                existing.TargetPath = targetPath;
                existing.CurrentVersion = version;
                existing.LastArchive = archiveName;
                existing.UpdatedAt = ts;
                record = existing;
            }
            else
            {
                record = new InstalledAppRecord
                {
                    FolderName = folderName,
                    NormalizedName = normalizedName,
                    DisplayName = displayName,
                    TargetPath = targetPath,
                    CurrentVersion = version,
                    LastArchive = archiveName,
                    InstalledAt = ts,
                    UpdatedAt = ts,
                };
            }

            _state.Apps[folderName] = record;
            if (folderName != normalizedName)
            {
                _state.Mappings[normalizedName] = folderName;
            }

            _state.Events.Add(new HistoryEvent
            {
                Action = overwritten ? "overwritten" : "installed",
                FolderName = folderName,
                DisplayName = record.DisplayName,
                TargetPath = targetPath,
                ArchiveName = archiveName,
                Version = version,
                BackupPath = backupPath,
                Timestamp = ts,
            });

            SaveUnlocked();
            return record;
        }
    }

    public InstalledAppRecord RecordExisting(
        string folderName,
        string normalizedName,
        string displayName,
        string targetPath,
        string? version = null,
        string? desktopFilePath = null,
        string? iconPath = null,
        IEnumerable<string>? symlinks = null,
        bool rememberMapping = false,
        DateTimeOffset? installedAt = null,
        DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            var effectiveNow = now ?? DateTimeOffset.UtcNow;
            var ts = UnixFs.FormatRfc3339(effectiveNow);
            var record = new InstalledAppRecord
            {
                FolderName = folderName,
                NormalizedName = normalizedName,
                DisplayName = displayName,
                TargetPath = targetPath,
                CurrentVersion = version,
                LastArchive = string.Empty,
                DesktopFilePath = desktopFilePath,
                IconPath = iconPath,
                Symlinks = (symlinks ?? []).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList(),
                InstalledAt = UnixFs.FormatRfc3339(installedAt ?? effectiveNow),
                UpdatedAt = ts,
            };

            _state.Apps[folderName] = record;
            if (rememberMapping && folderName != normalizedName)
            {
                _state.Mappings[normalizedName] = folderName;
            }

            _state.Events.Add(new HistoryEvent
            {
                Action = "added",
                FolderName = folderName,
                DisplayName = record.DisplayName,
                TargetPath = targetPath,
                Version = version,
                Details = targetPath,
                Timestamp = ts,
            });

            SaveUnlocked();
            return record;
        }
    }

    public InstalledAppRecord? UpdateIntegration(
        string folderName,
        string? desktopFilePath = null,
        bool updateDesktop = false,
        string? iconPath = null,
        bool updateIcon = false,
        string? displayName = null,
        IReadOnlyList<string>? symlinks = null,
        DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            if (!_state.Apps.TryGetValue(folderName, out var record))
            {
                return null;
            }

            var ts = UnixFs.FormatRfc3339(now ?? DateTimeOffset.UtcNow);

            if (updateDesktop)
            {
                record.DesktopFilePath = desktopFilePath;
                _state.Events.Add(new HistoryEvent
                {
                    Action = "desktop_updated",
                    FolderName = folderName,
                    DisplayName = !string.IsNullOrEmpty(displayName) ? displayName : record.DisplayName,
                    TargetPath = record.TargetPath,
                    Details = desktopFilePath,
                    Timestamp = ts,
                });
            }

            if (updateIcon)
            {
                record.IconPath = iconPath;
            }

            if (!string.IsNullOrEmpty(displayName))
            {
                record.DisplayName = displayName;
            }

            if (symlinks is not null)
            {
                record.Symlinks = symlinks.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
                _state.Events.Add(new HistoryEvent
                {
                    Action = "symlinks_updated",
                    FolderName = folderName,
                    DisplayName = record.DisplayName,
                    TargetPath = record.TargetPath,
                    Details = symlinks.Count == 0 ? null : string.Join(", ", symlinks),
                    Timestamp = ts,
                });
            }

            record.UpdatedAt = ts;
            SaveUnlocked();
            return record;
        }
    }

    public void RecordRollback(string folderName, string backupPath, string? newBackupPath = null, DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            _state.Apps.TryGetValue(folderName, out var record);
            var display = record?.DisplayName ?? folderName;
            var target = record?.TargetPath ?? Path.Combine("/opt", folderName);
            var ts = UnixFs.FormatRfc3339(now ?? DateTimeOffset.UtcNow);

            if (record is not null)
            {
                record.UpdatedAt = ts;
            }

            _state.Events.Add(new HistoryEvent
            {
                Action = "rolled_back",
                FolderName = folderName,
                DisplayName = display,
                TargetPath = target,
                BackupPath = backupPath,
                Details = newBackupPath,
                Timestamp = ts,
            });
            SaveUnlocked();
        }
    }

    public void RecordUninstall(string folderName, string? details = null, DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            _state.Apps.Remove(folderName, out var record);
            var display = record?.DisplayName ?? folderName;
            var target = record?.TargetPath ?? Path.Combine("/opt", folderName);

            _state.Events.Add(new HistoryEvent
            {
                Action = "uninstalled",
                FolderName = folderName,
                DisplayName = display,
                TargetPath = target,
                Details = details,
                Timestamp = UnixFs.FormatRfc3339(now ?? DateTimeOffset.UtcNow),
            });
            SaveUnlocked();
        }
    }

    public void RecordRemovedFromList(string folderName, string? details = null, DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            _state.Apps.Remove(folderName, out var record);
            var display = record?.DisplayName ?? folderName;
            var target = record?.TargetPath ?? Path.Combine("/opt", folderName);

            _state.Events.Add(new HistoryEvent
            {
                Action = "removed",
                FolderName = folderName,
                DisplayName = display,
                TargetPath = target,
                Details = details ?? target,
                Timestamp = UnixFs.FormatRfc3339(now ?? DateTimeOffset.UtcNow),
            });
            SaveUnlocked();
        }
    }

    public void RecordBackupCleanup(IReadOnlyList<string> removedBackups, string folderName = "*", DateTimeOffset? now = null)
    {
        if (removedBackups.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            _state.Apps.TryGetValue(folderName, out var record);
            var display = record?.DisplayName ?? "System";
            var target = record?.TargetPath ?? "/opt";

            _state.Events.Add(new HistoryEvent
            {
                Action = removedBackups.Count == 1 && folderName != "*" ? "backup_deleted" : "backups_cleaned",
                FolderName = folderName,
                DisplayName = display,
                TargetPath = target,
                Details = string.Join(", ", removedBackups.Select(Path.GetFileName)),
                Timestamp = UnixFs.FormatRfc3339(now ?? DateTimeOffset.UtcNow),
            });
            SaveUnlocked();
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            SaveUnlocked();
        }
    }

    private void SaveUnlocked()
    {
        Directory.CreateDirectory(DataDir);
        var tmp = $"{StatePath}.tmp.{Environment.ProcessId}";
        var json = JsonSerializer.Serialize(_state, ArchiveInstallerJsonContext.Default.StateData);
        File.WriteAllText(tmp, json);
        File.Move(tmp, StatePath, overwrite: true);
    }

    private StateData LoadState()
    {
        if (!File.Exists(StatePath))
        {
            return new StateData();
        }

        try
        {
            var json = File.ReadAllText(StatePath);
            var data = JsonSerializer.Deserialize(json, ArchiveInstallerJsonContext.Default.StateData);
            if (data is null)
            {
                return new StateData();
            }

            data.Mappings ??= new Dictionary<string, string>(StringComparer.Ordinal);
            data.Apps ??= new Dictionary<string, InstalledAppRecord>(StringComparer.Ordinal);
            data.Events ??= [];
            return data;
        }
        catch
        {
            try
            {
                var backup = $"{StatePath}.corrupt.{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
                File.Move(StatePath, backup, overwrite: true);
            }
            catch
            {
            }

            return new StateData();
        }
    }
}
