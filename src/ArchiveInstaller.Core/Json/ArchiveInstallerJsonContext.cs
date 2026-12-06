using System.Text.Json.Serialization;

namespace ArchiveInstaller.Core.Json;

public sealed class ZipInspectEntryDto
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("is_dir")]
    public bool IsDir { get; set; }

    [JsonPropertyName("is_executable")]
    public bool IsExecutable { get; set; }

    [JsonPropertyName("is_symlink")]
    public bool IsSymlink { get; set; }

    [JsonPropertyName("is_special")]
    public bool IsSpecial { get; set; }

    [JsonPropertyName("link_target")]
    public string? LinkTarget { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(StateData))]
[JsonSerializable(typeof(List<HistoryEvent>))]
[JsonSerializable(typeof(List<ZipInspectEntryDto>))]
public partial class ArchiveInstallerJsonContext : JsonSerializerContext;
