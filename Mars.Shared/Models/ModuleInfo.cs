using System.Text.Json.Serialization;

namespace Mars.Shared.Models;

public class ModuleInfo
{
    [JsonPropertyName("package_name")]
    public string PackageName { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("is_disabled")]
    public bool IsDisabled { get; set; }

    [JsonPropertyName("compatibility")]
    public List<string> Compatibility { get; set; } = new();

    [JsonPropertyName("required_tools")]
    public List<string> RequiredTools { get; set; } = new();
}
