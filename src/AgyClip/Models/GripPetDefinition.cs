using System.Text.Json.Serialization;

namespace AgyClip.Models;

/// <summary>
/// Named animation states supported by ".502pet" v2 desktop pets.
/// </summary>
public enum GripPetState
{
    Idle = 0,
    React = 1,
    Drag = 2,
    Sleep = 3,
    Feed = 4,
    Pet = 5,
    Hungry = 6,
    Full = 7,
    Satisfied = 8
}

public static class GripPetStateNames
{
    public const string Idle = "idle";
    public const string React = "react";
    public const string Drag = "drag";
    public const string Sleep = "sleep";
    public const string Feed = "feed";
    public const string Pet = "pet";
    public const string Hungry = "hungry";
    public const string Full = "full";
    public const string Satisfied = "satisfied";

    public static string ToKey(GripPetState state) => state switch
    {
        GripPetState.React => React,
        GripPetState.Drag => Drag,
        GripPetState.Sleep => Sleep,
        GripPetState.Feed => Feed,
        GripPetState.Pet => Pet,
        GripPetState.Hungry => Hungry,
        GripPetState.Full => Full,
        GripPetState.Satisfied => Satisfied,
        _ => Idle
    };

    public static bool TryParse(string? key, out GripPetState state)
    {
        switch (key?.Trim().ToLowerInvariant())
        {
            case Idle:
                state = GripPetState.Idle;
                return true;
            case React:
            case "action":
            case "happy":
                state = GripPetState.React;
                return true;
            case Drag:
            case "dragging":
                state = GripPetState.Drag;
                return true;
            case Sleep:
            case "rest":
                state = GripPetState.Sleep;
                return true;
            case Feed:
            case "eat":
            case "eating":
                state = GripPetState.Feed;
                return true;
            case Pet:
            case "pat":
            case "stroke":
            case "caress":
                state = GripPetState.Pet;
                return true;
            case Hungry:
            case "sad":
            case "starving":
                state = GripPetState.Hungry;
                return true;
            case Full:
            case "stuffed":
            case "satiated":
                state = GripPetState.Full;
                return true;
            case Satisfied:
            case "bliss":
            case "content":
                state = GripPetState.Satisfied;
                return true;
            default:
                state = GripPetState.Idle;
                return false;
        }
    }
}

/// <summary>
/// Standalone open ".502pet" file format (v2, backward-compatible with v1) for 502Clip drag-grip desktop pets.
/// Supports single-loop v1 pets and 4-state v2 pets (idle / react / drag / sleep) in pixel, svg_paths, or image modes.
/// </summary>
public sealed class GripPetDefinition
{
    public const int CurrentSchemaVersion = 2;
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
    /// Default playback speed in frames per second (1..24) for animated pixel/svg_paths pets.
    /// </summary>
    [JsonPropertyName("fps")]
    public double Fps { get; set; } = 8.0;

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

    public int GetDefinedStateCount()
    {
        return Mode.ToLowerInvariant() switch
        {
            "pixel" when Pixel?.States is { Count: > 0 } => Pixel.States.Count(kv => kv.Value is { Count: > 0 }),
            "svg_paths" when SvgPaths?.States is { Count: > 0 } => SvgPaths.States.Count(kv => kv.Value is { Count: > 0 }),
            "image" when Image?.StateImages is { Count: > 0 } => Math.Max(1, Image.StateImages.Count(kv => kv.Value is not null && !string.IsNullOrWhiteSpace(kv.Value.Base64))),
            "dots" => 0,
            _ => 1
        };
    }

    public string GetResolutionLabel()
    {
        return Mode.ToLowerInvariant() switch
        {
            "pixel" when Pixel is not null => $"{Pixel.Width}×{Pixel.Height}",
            "svg_paths" => "SVG",
            "image" when Image is not null && Image.MimeType.Contains("gif") => "GIF",
            "image" => "IMG",
            _ => "2D"
        };
    }
}

public sealed class GripPetPixelData
{
    [JsonPropertyName("width")]
    public int Width { get; set; } = 32;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 32;

    /// <summary>
    /// Single-character symbol to hex color ("#RRGGBB" or "#AARRGGBB"). "." and " " are transparent.
    /// </summary>
    [JsonPropertyName("palette")]
    public Dictionary<string, string> Palette { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Legacy v1 / default animation frames; each frame is an array of row strings of length Width.
    /// </summary>
    [JsonPropertyName("frames")]
    public List<List<string>> Frames { get; set; } = new();

    /// <summary>
    /// Optional v2 named state animations ("idle", "react", "drag", "sleep").
    /// </summary>
    [JsonPropertyName("states")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<List<string>>>? States { get; set; }

    /// <summary>
    /// Optional per-state playback FPS overrides.
    /// </summary>
    [JsonPropertyName("stateFps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? StateFps { get; set; }
}

public sealed class GripPetSvgData
{
    [JsonPropertyName("viewBoxWidth")]
    public double ViewBoxWidth { get; set; } = 32;

    [JsonPropertyName("viewBoxHeight")]
    public double ViewBoxHeight { get; set; } = 32;

    [JsonPropertyName("frames")]
    public List<List<GripPetSvgLayer>> Frames { get; set; } = new();

    [JsonPropertyName("states")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<List<GripPetSvgLayer>>>? States { get; set; }

    [JsonPropertyName("stateFps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? StateFps { get; set; }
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

    /// <summary>
    /// Optional v2 per-state GIF/PNG images ("idle", "react", "drag", "sleep").
    /// </summary>
    [JsonPropertyName("stateImages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, GripPetImageData>? StateImages { get; set; }
}

public interface IGripPetCatalogService
{
    event EventHandler? CatalogChanged;

    string PetsDirectory { get; }

    IReadOnlyList<GripPetDefinition> GetAllPets();

    GripPetDefinition GetActivePet(string? petId);

    void ReloadCustomPets();

    GripPetDefinition ImportFromFile(string sourceFilePath);

    GripPetDefinition SetCustomPetStateImage(string petId, GripPetState state, string imageFilePath);

    bool DeleteCustomPet(string petId);
}
