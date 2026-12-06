using System.IO;
using System.Text;
using System.Text.Json;
using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Manages built-in animated cartoon grip pets and custom ".502pet" files in the sibling pets/ folder.
/// Supports importing both ".502pet" JSON files and standard GIF/PNG/JPG images (wrapped as ".502pet").
/// </summary>
public sealed class GripPetCatalogService : IGripPetCatalogService
{
    public const string FileExtension = ".502pet";
    private const long MaxImportImageBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();
    private readonly List<GripPetDefinition> _builtInPets;
    private readonly List<GripPetDefinition> _customPets = new();

    public string PetsDirectory { get; }

    public event EventHandler? CatalogChanged;

    public GripPetCatalogService(string petsDirectory)
    {
        PetsDirectory = Path.GetFullPath(petsDirectory);
        _builtInPets = BuildBuiltInPets();
        ReloadCustomPets();
    }

    public IReadOnlyList<GripPetDefinition> GetAllPets()
    {
        lock (_sync)
        {
            var list = new List<GripPetDefinition>(_builtInPets.Count + _customPets.Count);
            list.AddRange(_builtInPets);
            list.AddRange(_customPets);
            return list;
        }
    }

    public GripPetDefinition GetActivePet(string? petId)
    {
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(petId))
            {
                var found = _builtInPets.FirstOrDefault(p => string.Equals(p.Id, petId, StringComparison.OrdinalIgnoreCase))
                            ?? _customPets.FirstOrDefault(p => string.Equals(p.Id, petId, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                    return found;
            }
            return _builtInPets[0]; // Classic dots fallback
        }
    }

    public void ReloadCustomPets()
    {
        lock (_sync)
        {
            _customPets.Clear();
            if (!Directory.Exists(PetsDirectory))
                return;

            foreach (var file in Directory.GetFiles(PetsDirectory, "*" + FileExtension).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var json = File.ReadAllText(file, Encoding.UTF8);
                    var pet = TryParsePetJson(json);
                    if (pet is null) continue;

                    pet.IsBuiltIn = false;
                    pet.SourceFilePath = file;
                    if (string.IsNullOrWhiteSpace(pet.Id))
                        pet.Id = SanitizeId(Path.GetFileNameWithoutExtension(file));

                    // Never allow custom file to hijack built-in classic dots
                    if (_builtInPets.Any(b => string.Equals(b.Id, pet.Id, StringComparison.OrdinalIgnoreCase)))
                        pet.Id = "custom-" + pet.Id;

                    if (!_customPets.Any(c => string.Equals(c.Id, pet.Id, StringComparison.OrdinalIgnoreCase)))
                        _customPets.Add(pet);
                }
                catch
                {
                    // Skip malformed custom pet file safely
                }
            }
        }

        CatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    public GripPetDefinition ImportFromFile(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            throw new FileNotFoundException("Selected file does not exist.", sourceFilePath);

        Directory.CreateDirectory(PetsDirectory);
        var ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
        GripPetDefinition pet;

        if (ext == FileExtension)
        {
            var json = File.ReadAllText(sourceFilePath, Encoding.UTF8);
            pet = TryParsePetJson(json) ?? throw new InvalidDataException("Invalid .502pet file format.");
            if (string.IsNullOrWhiteSpace(pet.Id))
                pet.Id = SanitizeId(Path.GetFileNameWithoutExtension(sourceFilePath));
        }
        else if (ext is ".gif" or ".png" or ".jpg" or ".jpeg" or ".bmp")
        {
            var bytes = File.ReadAllBytes(sourceFilePath);
            if (bytes.Length == 0 || bytes.Length > MaxImportImageBytes)
                throw new InvalidDataException("Image file must be non-empty and under 4 MB.");

            string mime = ext switch
            {
                ".gif" => "image/gif",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".bmp" => "image/bmp",
                _ => "image/png"
            };

            var baseName = Path.GetFileNameWithoutExtension(sourceFilePath).Trim();
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "custom-pet";

            pet = new GripPetDefinition
            {
                SchemaVersion = GripPetDefinition.CurrentSchemaVersion,
                Id = SanitizeId(baseName),
                Name = baseName,
                NameEn = baseName,
                Author = "User",
                Description = "Imported custom image pet",
                Mode = "image",
                Fps = 6.0,
                BouncePx = ext == ".gif" ? 0.0 : 1.2,
                Image = new GripPetImageData
                {
                    MimeType = mime,
                    Base64 = Convert.ToBase64String(bytes)
                }
            };
        }
        else
        {
            throw new InvalidDataException($"Unsupported file type: {ext}");
        }

        lock (_sync)
        {
            pet.Id = EnsureUniqueCustomId(pet.Id);
            var targetPath = Path.Combine(PetsDirectory, pet.Id + FileExtension);
            File.WriteAllText(targetPath, SerializePet(pet), Encoding.UTF8);
            pet.IsBuiltIn = false;
            pet.SourceFilePath = targetPath;
        }

        ReloadCustomPets();
        return GetActivePet(pet.Id);
    }

    public bool DeleteCustomPet(string petId)
    {
        if (string.IsNullOrWhiteSpace(petId)) return false;

        string? fileToDelete = null;
        lock (_sync)
        {
            var found = _customPets.FirstOrDefault(p => string.Equals(p.Id, petId, StringComparison.OrdinalIgnoreCase));
            if (found is null || found.IsBuiltIn)
                return false;
            fileToDelete = found.SourceFilePath;
        }

        if (!string.IsNullOrEmpty(fileToDelete) && File.Exists(fileToDelete))
        {
            try { File.Delete(fileToDelete); } catch { return false; }
        }

        ReloadCustomPets();
        return true;
    }

    public static string SerializePet(GripPetDefinition pet) => JsonSerializer.Serialize(pet, JsonOpts);

    public static GripPetDefinition? TryParsePetJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var pet = JsonSerializer.Deserialize<GripPetDefinition>(json, JsonOpts);
        if (pet is null) return null;

        pet.Mode = string.IsNullOrWhiteSpace(pet.Mode) ? "dots" : pet.Mode.Trim().ToLowerInvariant();
        pet.Fps = Net48Compat.Clamp(pet.Fps <= 0 ? 5.0 : pet.Fps, 0.5, 24.0);
        pet.BouncePx = Net48Compat.Clamp(pet.BouncePx, 0.0, 3.0);
        if (string.IsNullOrWhiteSpace(pet.Name))
            pet.Name = string.IsNullOrWhiteSpace(pet.NameEn) ? "Custom Pet" : pet.NameEn;
        if (string.IsNullOrWhiteSpace(pet.NameEn))
            pet.NameEn = pet.Name;

        bool valid = pet.Mode switch
        {
            "dots" => true,
            "pixel" => pet.Pixel is { Width: >= 4, Height: >= 4, Frames.Count: > 0 },
            "svg_paths" => pet.SvgPaths is { ViewBoxWidth: > 0, ViewBoxHeight: > 0, Frames.Count: > 0 },
            "image" => pet.Image is not null && !string.IsNullOrWhiteSpace(pet.Image.Base64),
            _ => false
        };

        return valid ? pet : null;
    }

    public static string GetLocalizedName(GripPetDefinition pet) =>
        AppLocalization.IsEnglish
            ? (string.IsNullOrWhiteSpace(pet.NameEn) ? pet.Name : pet.NameEn)
            : (string.IsNullOrWhiteSpace(pet.Name) ? pet.NameEn : pet.Name);

    private string EnsureUniqueCustomId(string rawId)
    {
        var baseId = SanitizeId(rawId);
        if (_builtInPets.Any(b => string.Equals(b.Id, baseId, StringComparison.OrdinalIgnoreCase)))
            baseId = "custom-" + baseId;

        var candidate = baseId;
        int suffix = 2;
        while (File.Exists(Path.Combine(PetsDirectory, candidate + FileExtension)))
        {
            candidate = $"{baseId}-{suffix++}";
        }
        return candidate;
    }

    private static string SanitizeId(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_')
                sb.Append(ch);
            else if (char.IsWhiteSpace(ch))
                sb.Append('-');
        }
        var result = sb.ToString().Trim('-', '_');
        return string.IsNullOrEmpty(result) ? "pet-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() : result;
    }

    private static List<GripPetDefinition> BuildBuiltInPets()
    {
        return
        [
            new GripPetDefinition
            {
                Id = GripPetDefinition.ClassicDotsId,
                Name = "经典圆点",
                NameEn = "Classic Dots",
                Author = "SoonpySii",
                Description = "极简六点拖动手柄",
                Mode = "dots",
                Fps = 1,
                BouncePx = 0,
                IsBuiltIn = true
            },
            BuildElecMousePet(),
            BuildChompBallPet(),
            BuildPixelCatPet(),
            BuildArcadeGhostPet()
        ];
    }

    private static GripPetDefinition BuildElecMousePet()
    {
        var palette = new Dictionary<string, string>
        {
            ["K"] = "#232326", // ear tips & eyes
            ["Y"] = "#FFD400", // bright electric yellow
            ["D"] = "#F2B705", // warm shadow yellow
            ["R"] = "#FF3B30", // rosy electric cheeks
            ["W"] = "#FFFFFF", // eye highlight
            ["S"] = "#40C4FF"  // spark flash
        };

        List<string> frameIdle =
        [
            ".KK..........KK.",
            "..KY........YK..",
            "..KYY......YYK..",
            "...YYY....YYY...",
            "...YYYYYYYYYY...",
            "..YYYYYYYYYYYY..",
            "..YYKWYYYYKWYY..",
            "..YYKKYYYYKKYY..",
            "..YRYYYYYYYYRY..",
            "..YRRYYKKYYRRY..",
            "...YYYYYYYYYY...",
            "...YYDYYYYDYY...",
            "....YYYYYYYY....",
            "....YYDYYDYY....",
            ".....DD..DD.....",
            "................"
        ];

        List<string> frameSpark =
        [
            "S.KK........KK.S",
            "..KY........YK..",
            "..KYY......YYK..",
            "...YYY....YYY...",
            "...YYYYYYYYYY...",
            "..YYYYYYYYYYYY..",
            "..YYKWYYYYKWYY..",
            "..YYKKYYYYKKYY..",
            ".SYRYYYYYYYYRYS.",
            "..YRRYYKKYYRRY..",
            "...YYYYYYYYYY...",
            "...YYDYYYYDYY...",
            "....YYYYYYYY....",
            "....YYDYYDYY....",
            ".....DD..DD.....",
            "................"
        ];

        List<string> frameBlink =
        [
            "................",
            ".KK..........KK.",
            "..KY........YK..",
            "..KYY......YYK..",
            "...YYYYYYYYYY...",
            "..YYYYYYYYYYYY..",
            "..YYYYYYYYYYYY..",
            "..YYKKYYYYKKYY..",
            "..YRYYYYYYYYRY..",
            "..YRRYYKKYYRRY..",
            "...YYYYYYYYYY...",
            "...YYDYYYYDYY...",
            "....YYYYYYYY....",
            "....YYDYYDYY....",
            ".....DD..DD.....",
            "................"
        ];

        return new GripPetDefinition
        {
            Id = "elec-mouse",
            Name = "电电鼠",
            NameEn = "Spark Mouse",
            Author = "SoonpySii",
            Description = "会眨眼放电的黄色像素小萌鼠",
            Mode = "pixel",
            Fps = 3.5,
            BouncePx = 1.4,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [frameIdle, frameIdle, frameSpark, frameBlink]
            }
        };
    }

    private static GripPetDefinition BuildChompBallPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["Y"] = "#FFCC00",
            ["H"] = "#FFE566",
            ["D"] = "#E6A800",
            ["K"] = "#1D1D1F",
            ["O"] = "#FF6B00"
        };

        List<string> wideOpen =
        [
            "................",
            "....YYYYYY......",
            "..YYHHHHYYYY....",
            ".YYHHYYKYYYYY...",
            ".YYYYYYKYYYY....",
            "YYYYYYYYYY......",
            "YYYYYYYY....OO..",
            "YYYYYY......OO..",
            "YYYYYYYY........",
            "YYYYYYYYYY......",
            ".YYYYYYYYYYYY...",
            ".YYYYYYYYYYYYY..",
            "..YYDDDDYYYY....",
            "....YYYYYY......",
            "................",
            "................"
        ];

        List<string> halfOpen =
        [
            "................",
            "....YYYYYY......",
            "..YYHHHHYYYY....",
            ".YYHHYYKYYYYY...",
            ".YYYYYYKYYYYYY..",
            "YYYYYYYYYYYY....",
            "YYYYYYYYYY..OO..",
            "YYYYYYYY....OO..",
            "YYYYYYYYYY......",
            "YYYYYYYYYYYY....",
            ".YYYYYYYYYYYYY..",
            ".YYYYYYYYYYYYY..",
            "..YYDDDDYYYY....",
            "....YYYYYY......",
            "................",
            "................"
        ];

        List<string> closed =
        [
            "................",
            "....YYYYYY......",
            "..YYHHHHYYYY....",
            ".YYHHYYKYYYYY...",
            ".YYYYYYKYYYYYY..",
            "YYYYYYYYYYYYYY..",
            "YYYYYYYYYYYYYY..",
            "YYYYYYYYYYKKKK..",
            "YYYYYYYYYYYYYY..",
            "YYYYYYYYYYYYYY..",
            ".YYYYYYYYYYYYY..",
            ".YYYYYYYYYYYY...",
            "..YYDDDDYYYY....",
            "....YYYYYY......",
            "................",
            "................"
        ];

        return new GripPetDefinition
        {
            Id = "chomp-ball",
            Name = "吃豆小子",
            NameEn = "Chomp Ball",
            Author = "SoonpySii",
            Description = "循环张嘴吃能量豆的街机小黄球",
            Mode = "pixel",
            Fps = 5.0,
            BouncePx = 0.8,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [wideOpen, halfOpen, closed, halfOpen]
            }
        };
    }

    private static GripPetDefinition BuildPixelCatPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#FF9F43",
            ["D"] = "#E67E22",
            ["C"] = "#FFF3D6",
            ["P"] = "#FF7675",
            ["K"] = "#232326",
            ["W"] = "#FFFFFF"
        };

        List<string> cat1 =
        [
            "..OO........OO..",
            "..OPO......OPO..",
            "..OOODDDDDDOOO..",
            "..OOOOOOOOOOOO..",
            ".OOODDOOOODDOOO.",
            ".OOKWOOOOOOKWOO.",
            ".OOKKOOOOOOKKOO.",
            ".OOOOOOCCOOOOOO.",
            ".OOOOOCPPCOOOOO.",
            "..OOOOCCCCOOOO..",
            "...OOOOOOOOOO...",
            "..OCCCCCCCCCCO.O",
            "..OCCCCCCCCCCO.O",
            "...OOOOOOOOOO.OO",
            "....OO....OO....",
            "................"
        ];

        List<string> cat2 =
        [
            "..OO........OO..",
            "..OPO......OPO..",
            "..OOODDDDDDOOO..",
            "..OOOOOOOOOOOO..",
            ".OOODDOOOODDOOO.",
            ".OOKWOOOOOOKWOO.",
            ".OOKKOOOOOOKKOO.",
            ".OOOOOOCCOOOOOO.",
            ".OOOOOCPPCOOOOO.",
            "..OOOOCCCCOOOO..",
            "...OOOOOOOOOO..O",
            "..OCCCCCCCCCCO.O",
            "..OCCCCCCCCCCOO.",
            "...OOOOOOOOOO...",
            "....OO....OO....",
            "................"
        ];

        List<string> catBlink =
        [
            "..OO........OO..",
            "..OPO......OPO..",
            "..OOODDDDDDOOO..",
            "..OOOOOOOOOOOO..",
            ".OOODDOOOODDOOO.",
            ".OOOOOOOOOOOOOO.",
            ".OOKKOOOOOOKKOO.",
            ".OOOOOOCCOOOOOO.",
            ".OOOOOCPPCOOOOO.",
            "..OOOOCCCCOOOO..",
            "...OOOOOOOOOO...",
            "..OCCCCCCCCCCO.O",
            "..OCCCCCCCCCCO.O",
            "...OOOOOOOOOO.OO",
            "....OO....OO....",
            "................"
        ];

        return new GripPetDefinition
        {
            Id = "pixel-cat",
            Name = "像素橘猫",
            NameEn = "Pixel Tabby",
            Author = "SoonpySii",
            Description = "摇尾巴眨眼的温暖小橘猫",
            Mode = "pixel",
            Fps = 3.0,
            BouncePx = 1.0,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [cat1, cat2, cat1, catBlink]
            }
        };
    }

    private static GripPetDefinition BuildArcadeGhostPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["B"] = "#29B6F6",
            ["L"] = "#81D4FA",
            ["W"] = "#FFFFFF",
            ["K"] = "#1A237E"
        };

        List<string> ghostLeft =
        [
            "....BBBBBB......",
            "..BBLLLLBBBB....",
            ".BBLLBBBBBBBB...",
            ".BBBBBBBBBBBB...",
            "BBBWWBBBBWWBBB..",
            "BBKWWBBBKWWBBB..",
            "BBKWWBBBKWWBBB..",
            "BBBWWBBBBWWBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBB.BBBBBB.BBB..",
            "BB...BBBB...BB..",
            "................",
            "................"
        ];

        List<string> ghostRight =
        [
            "....BBBBBB......",
            "..BBLLLLBBBB....",
            ".BBLLBBBBBBBB...",
            ".BBBBBBBBBBBB...",
            "BBBWWBBBBWWBBB..",
            "BBBWWKBBBWWKBB..",
            "BBBWWKBBBWWKBB..",
            "BBBWWBBBBWWBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBB.BBBB.BBBB..",
            ".BB...BB...BB...",
            "................",
            "................"
        ];

        return new GripPetDefinition
        {
            Id = "arcade-ghost",
            Name = "小幽灵",
            NameEn = "Arcade Ghost",
            Author = "SoonpySii",
            Description = "左右张望飘浮的像素街机小幽灵",
            Mode = "pixel",
            Fps = 4.0,
            BouncePx = 1.6,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [ghostLeft, ghostRight]
            }
        };
    }
}
