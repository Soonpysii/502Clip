using System.Text.Json.Serialization;

namespace AgyClip.Models;

/// <summary>
/// Standalone open ".502pet" file format (v1) for 502Clip drag-grip desktop pets.
/// Designed so both humans and AI assistants can author animated or static cartoon icons
/// as a single self-contained UTF-8 JSON file using pixel grids, vector paths, or embedded images.
/// </summary>
public sealed class GripPetDefinition
{
    public const int CurrentSchemaVersion = 1;
    public const string ClassicDotsId = "dots";

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [JsonPropertyName("id")]
    public string Id { get; set; } = ClassicDotsId;

    [JsonPropertyName("name")]
    public string Name { get; set; } = "经典圆点";

    [JsonPropertyName("nameEn")]
    public string NameEn { get; set; } = "Classic Dots";

    [JsonPropertyName("author")]
    public string Author { get; set; } = "SoonpySii";

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Rendering mode: "dots" | "pixel" | "svg_paths" | "image".
    /// </summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "dots";

    /// <summary>
    /// Playback speed in frames per second (1..24) for animated pixel/svg_paths pets.
    /// </summary>
    [JsonPropertyName("fps")]
    public double Fps { get; set; } = 5.0;

    /// <summary>
    /// Optional gentle vertical breathing float amplitude in DIP (0..3.0).
    /// </summary>
    [JsonPropertyName("bouncePx")]
    public double BouncePx { get; set; }

    [JsonPropertyName("pixel")]
    public GripPetPixelData? Pixel { get; set; }

    [JsonPropertyName("svgPaths")]
    public GripPetSvgData? SvgPaths { get; set; }

    [JsonPropertyName("image")]
    public GripPetImageData? Image { get; set; }

    [JsonIgnore]
    public bool IsBuiltIn { get; set; }

    [JsonIgnore]
    public string? SourceFilePath { get; set; }
}

public sealed class GripPetPixelData
{
    [JsonPropertyName("width")]
    public int Width { get; set; } = 16;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 16;

    /// <summary>
    /// Single-character symbol to hex color ("#RRGGBB" or "#AARRGGBB"). "." and " " are transparent.
    /// </summary>
    [JsonPropertyName("palette")]
    public Dictionary<string, string> Palette { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Ordered animation frames; each frame is an array of row strings of length Width.
    /// </summary>
    [JsonPropertyName("frames")]
    public List<List<string>> Frames { get; set; } = new();
}

public sealed class GripPetSvgData
{
    [JsonPropertyName("viewBoxWidth")]
    public double ViewBoxWidth { get; set; } = 32;

    [JsonPropertyName("viewBoxHeight")]
    public double ViewBoxHeight { get; set; } = 32;

    [JsonPropertyName("frames")]
    public List<List<GripPetSvgLayer>> Frames { get; set; } = new();
}

public sealed class GripPetSvgLayer
{
    /// <summary>
    /// WPF/SVG path mini-language geometry string (e.g., "M 4,16 A 12,12 0 1 1 28,16 Z").
    /// </summary>
    [JsonPropertyName("data")]
    public string Data { get; set; } = string.Empty;

    [JsonPropertyName("fill")]
    public string? Fill { get; set; }

    [JsonPropertyName("stroke")]
    public string? Stroke { get; set; }

    [JsonPropertyName("strokeWidth")]
    public double StrokeWidth { get; set; }
}

public sealed class GripPetImageData
{
    [JsonPropertyName("mimeType")]
    public string MimeType { get; set; } = "image/png";

    [JsonPropertyName("base64")]
    public string Base64 { get; set; } = string.Empty;
}

public interface IGripPetCatalogService
{
    event EventHandler? CatalogChanged;

    string PetsDirectory { get; }

    IReadOnlyList<GripPetDefinition> GetAllPets();

    GripPetDefinition GetActivePet(string? petId);

    void ReloadCustomPets();

    GripPetDefinition ImportFromFile(string sourceFilePath);

    bool DeleteCustomPet(string petId);
}
