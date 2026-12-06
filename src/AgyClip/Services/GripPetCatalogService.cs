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
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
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
        EnsureReferenceAssetsExported();
        ReloadCustomPets();
    }

    public void EnsureReferenceAssetsExported()
    {
        try
        {
            Directory.CreateDirectory(PetsDirectory);
            foreach (var pet in _builtInPets)
            {
                if (string.Equals(pet.Id, GripPetDefinition.ClassicDotsId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var refPath = Path.Combine(PetsDirectory, pet.Id + FileExtension);
                if (!File.Exists(refPath))
                    File.WriteAllText(refPath, SerializePet(pet), Encoding.UTF8);
            }

            var readmePath = Path.Combine(PetsDirectory, "README-制作指南.txt");
            if (!File.Exists(readmePath))
            {
                File.WriteAllText(readmePath, BuildPetsReadmeText(), Encoding.UTF8);
            }
        }
        catch
        {
            // Best effort if folder is read-only
        }
    }

    public static string BuildAiPromptTemplate() =>
        """
        请帮我为 502Clip 创作一个 16×16 像素动画拖动桌宠，直接输出单个纯 JSON（保存为 .502pet 文件），不要输出多余解释或注释。

        【必须严格遵守的 4 条格式红线】
        1. "frames" 在 pixel 内只能出现【1 次】，且必须是二维数组 string[][]：外层包含 6 个帧数组，每个帧数组包含 16 行字符串（形如 "frames": [ [16行], [16行], [16行], [16行], [16行], [16行] ]）。严禁并列重复写多个 "frames" 键，严禁写成一维数组！
        2. 每一行字符串必须严格等于 16 个半角字符（逐行检查，不多不少）；"." 表示透明，不要把 "." 写入 palette，palette 只写单字符到 "#RRGGBB" 的颜色映射（4~8 种高对比度颜色，轮廓清晰）。
        3. 6 帧必须画出明显可见的像素动作变化（严禁 6 帧完全相同）：
           - 第 1 帧 (frames[0])：端正可爱的静止待机造型（软件闲置 10 秒后会停留在此帧）
           - 第 2 帧 (frames[1])：眨眼或轻晃
           - 第 3 帧 (frames[2])：微蹲蓄力或侧身
           - 第 4 帧 (frames[3])：跳跃、举手或大动作
           - 第 5 帧 (frames[4])：飘出小爱心/星星/闪光等可爱特效
           - 第 6 帧 (frames[5])：开心落地或表情收尾
        4. 输出前请自检：合法 UTF-8 JSON、无 // 注释、无省略号、无重复键、每帧恰好 16 行、每行恰好 16 字符。

        【严格按以下 JSON 结构输出（示例仅展示 2 帧结构，正式输出请写满 6 帧）】
        {
          "schemaVersion": 1,
          "id": "my-pet-id",
          "name": "中文名称",
          "nameEn": "English Name",
          "author": "AI",
          "description": "一句话介绍角色与动画动作",
          "mode": "pixel",
          "fps": 4.5,
          "bouncePx": 1.2,
          "pixel": {
            "width": 16,
            "height": 16,
            "palette": {
              "K": "#232326",
              "Y": "#FFD400",
              "W": "#FFFFFF",
              "R": "#FF4D4F"
            },
            "frames": [
              [
                "................",
                "....KKKKKKKK....",
                "...KYYYYYYYYK...",
                "..KYYYYYYYYYYK..",
                "..KYYKWYYKWYYK..",
                "..KYYKKYYKKYYK..",
                "..KYRYYYYYYRYK..",
                "..KYYYYKKYYYYK..",
                "...KYYYYYYYYK...",
                "....KYYYYYYK....",
                "....KYYYYYYK....",
                ".....KYYYYK.....",
                ".....KK..KK.....",
                "................",
                "................",
                "................"
              ],
              [
                "................",
                "....KKKKKKKK....",
                "...KYYYYYYYYK...",
                "..KYYYYYYYYYYK..",
                "..KYYYYYYYYYYK..",
                "..KYYKKYYKKYYK..",
                "..KYRYYYYYYRYK..",
                "..KYYYYKKYYYYK..",
                "...KYYYYYYYYK...",
                "....KYYYYYYK....",
                "....KYYYYYYK....",
                ".....KYYYYK.....",
                ".....KK..KK.....",
                "................",
                "................",
                "................"
              ]
            ]
          }
        }

        【请为我创作的桌宠角色】：在这里替换为你想要的卡通形象（例如：马里奥路易吉 / 柴犬 / 柯基 / 宇航员 / 史莱姆）
        """;

    private static string BuildPetsReadmeText() =>
        """
        502Clip 桌宠素材目录（.502pet）
        ========================================

        本目录已内置 6 套官方动画桌宠（elec-mouse、chomp-ball、pixel-cat、arcade-ghost、cyber-bot、happy-slime）供学习与修改参考。

        如何添加自己的桌宠：
        1. 直接导入图片 / GIF：在 502Clip 右键桌宠 ->「管理桌宠...」-> 点击「选择图片 / GIF 动图」或直接拖入窗口即可自动转换。
        2. 复制修改参考素材：复制任意一份 .502pet，改一个新文件名与新的 "id" 字段，保存后打开「管理桌宠」即可看到。
        3. 用 AI 自动创作：在「管理桌宠」中点击「复制 AI 创作提示词」，发给任意 AI 即可生成新的 .502pet 文件放入本目录。
        """;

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
            return _builtInPets.FirstOrDefault(p => string.Equals(p.Id, "elec-mouse", StringComparison.OrdinalIgnoreCase))
                   ?? _builtInPets[0];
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

                    // Skip seeded official reference copies whose id matches a built-in pet
                    if (_builtInPets.Any(b => string.Equals(b.Id, pet.Id, StringComparison.OrdinalIgnoreCase)))
                        continue;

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

    private static readonly JsonDocumentOptions DocOpts = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static GripPetDefinition? TryParsePetJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var cleaned = ExtractJsonObject(json);
        if (string.IsNullOrWhiteSpace(cleaned)) return null;

        GripPetDefinition? pet = null;
        try
        {
            pet = JsonSerializer.Deserialize<GripPetDefinition>(cleaned, JsonOpts);
        }
        catch (JsonException)
        {
            pet = null;
        }

        // Fall back to tolerant DOM parser when third-party AI outputs common schema slips
        // (e.g. duplicate "frames" keys or 1D string[] frames instead of 2D string[][])
        if (pet is null || (string.Equals(pet.Mode, "pixel", StringComparison.OrdinalIgnoreCase) && (pet.Pixel?.Frames.Count ?? 0) == 0))
        {
            pet = TryParseTolerantPixelPet(cleaned) ?? pet;
        }

        if (pet is null) return null;

        pet.Mode = string.IsNullOrWhiteSpace(pet.Mode) ? "dots" : pet.Mode.Trim().ToLowerInvariant();
        pet.Fps = Net48Compat.Clamp(pet.Fps <= 0 ? 5.0 : pet.Fps, 0.5, 24.0);
        pet.BouncePx = Net48Compat.Clamp(pet.BouncePx, 0.0, 3.0);
        if (string.IsNullOrWhiteSpace(pet.Name))
            pet.Name = string.IsNullOrWhiteSpace(pet.NameEn) ? "Custom Pet" : pet.NameEn;
        if (string.IsNullOrWhiteSpace(pet.NameEn))
            pet.NameEn = pet.Name;

        if (pet.Mode == "pixel" && pet.Pixel is not null)
            NormalizePixelData(pet.Pixel);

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

    private static string ExtractJsonObject(string raw)
    {
        var trimmed = raw.Trim();
        int firstBrace = trimmed.IndexOf('{');
        int lastBrace = trimmed.LastIndexOf('}');
        if (firstBrace < 0 || lastBrace <= firstBrace)
            return trimmed;
        return trimmed.Substring(firstBrace, lastBrace - firstBrace + 1);
    }

    private static GripPetDefinition? TryParseTolerantPixelPet(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, DocOpts);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string mode = ReadStringProp(root, "mode") ?? "pixel";
            if (!string.Equals(mode, "pixel", StringComparison.OrdinalIgnoreCase))
                return null;

            JsonElement pixelEl = default;
            bool hasPixel = false;
            foreach (var prop in root.EnumerateObject())
            {
                if (string.Equals(prop.Name, "pixel", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    pixelEl = prop.Value;
                    hasPixel = true;
                }
            }
            if (!hasPixel) return null;

            var pixel = new GripPetPixelData
            {
                Width = ReadIntProp(pixelEl, "width", 16),
                Height = ReadIntProp(pixelEl, "height", 16)
            };

            foreach (var prop in pixelEl.EnumerateObject())
            {
                if (string.Equals(prop.Name, "palette", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var colorProp in prop.Value.EnumerateObject())
                    {
                        if (colorProp.Value.ValueKind == JsonValueKind.String)
                            pixel.Palette[colorProp.Name] = colorProp.Value.GetString() ?? string.Empty;
                    }
                }
                else if (string.Equals(prop.Name, "frames", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Array)
                {
                    CollectPixelFrames(prop.Value, pixel.Frames);
                }
            }

            if (pixel.Frames.Count == 0) return null;

            return new GripPetDefinition
            {
                SchemaVersion = ReadIntProp(root, "schemaVersion", GripPetDefinition.CurrentSchemaVersion),
                Id = ReadStringProp(root, "id") ?? string.Empty,
                Name = ReadStringProp(root, "name") ?? string.Empty,
                NameEn = ReadStringProp(root, "nameEn") ?? string.Empty,
                Author = ReadStringProp(root, "author") ?? string.Empty,
                Description = ReadStringProp(root, "description") ?? string.Empty,
                Mode = "pixel",
                Fps = ReadDoubleProp(root, "fps", 4.5),
                BouncePx = ReadDoubleProp(root, "bouncePx", 1.2),
                Pixel = pixel
            };
        }
        catch
        {
            return null;
        }
    }

    private static void CollectPixelFrames(JsonElement framesArray, List<List<string>> target)
    {
        var flatRows = new List<string>();
        foreach (var item in framesArray.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array)
            {
                var frame = new List<string>();
                foreach (var row in item.EnumerateArray())
                {
                    if (row.ValueKind == JsonValueKind.String)
                        frame.Add(row.GetString() ?? string.Empty);
                }
                if (frame.Count > 0)
                    target.Add(frame);
            }
            else if (item.ValueKind == JsonValueKind.String)
            {
                flatRows.Add(item.GetString() ?? string.Empty);
            }
        }

        if (flatRows.Count > 0)
            target.Add(flatRows);
    }

    private static void NormalizePixelData(GripPetPixelData pixel)
    {
        var keysToRemove = pixel.Palette
            .Where(kv => string.IsNullOrWhiteSpace(kv.Key)
                         || kv.Key == "."
                         || string.Equals(kv.Value, "transparent", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var k in keysToRemove)
            pixel.Palette.Remove(k);

        int w = pixel.Width;
        if (w < 4) return;

        foreach (var frame in pixel.Frames)
        {
            for (int i = 0; i < frame.Count; i++)
            {
                var row = frame[i] ?? string.Empty;
                while (row.Length > w && row.EndsWith(".", StringComparison.Ordinal))
                    row = row.Substring(0, row.Length - 1);
                if (row.Length > w)
                    row = row.Substring(0, w);
                else if (row.Length < w)
                    row = row.PadRight(w, '.');
                frame[i] = row;
            }
        }
    }

    private static string? ReadStringProp(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                return prop.Value.GetString();
        }
        return null;
    }

    private static int ReadIntProp(JsonElement obj, string name, int fallback)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int v))
                return v;
        }
        return fallback;
    }

    private static double ReadDoubleProp(JsonElement obj, string name, double fallback)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out double v))
                return v;
        }
        return fallback;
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
            BuildArcadeGhostPet(),
            BuildCyberBotPet(),
            BuildHappySlimePet()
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
            ["S"] = "#40C4FF", // electric spark cyan
            ["Z"] = "#FFF176"  // bright lightning glow
        };

        // Frame 0: Calm resting static pose (shown after 10s idle)
        List<string> frameRest =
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

        // Frame 1: Left ear twitch & cheeky glance
        List<string> frameEarTwitch =
        [
            "..KK.........KK.",
            "...KY.......YK..",
            "..KYY......YYK..",
            "...YYY....YYY...",
            "...YYYYYYYYYY...",
            "..YYYYYYYYYYYY..",
            "..YYWKYYYYWKYY..",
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

        // Frame 2: Electric cheek sparks charging
        List<string> frameSpark1 =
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
            "Z.YRRYYKKYYRRY.Z",
            "...YYYYYYYYYY...",
            "...YYDYYYYDYY...",
            "....YYYYYYYY....",
            "....YYDYYDYY....",
            ".....DD..DD.....",
            "................"
        ];

        // Frame 3: Happy jump + bright lightning burst
        List<string> frameJump =
        [
            "Z.KK........KK.Z",
            "..KYY......YYK..",
            "...YYY....YYY...",
            "...YYYYYYYYYY...",
            "..YYYYYYYYYYYY..",
            "..YYKWYYYYKWYY..",
            "..YYKKYYYYKKYY..",
            "S.YRYYYYYYYYRY.S",
            "..YRRYYKKYYRRY..",
            "...YYYYYYYYYY...",
            "..YYYDYYYYDYYY..",
            "....YYYYYYYY....",
            "....DD....DD....",
            "................",
            "................",
            "................"
        ];

        // Frame 4: Cute squint blink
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
            Description = "会抖耳朵、蹦跳放电与眨眼的像素小萌鼠",
            Mode = "pixel",
            Fps = 4.5,
            BouncePx = 1.4,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [frameRest, frameEarTwitch, frameSpark1, frameJump, frameSpark1, frameBlink]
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
            ["O"] = "#FF6B00",
            ["W"] = "#FFF8E1"
        };

        // Frame 0: Calm resting half-smile pose (static after 10s idle)
        List<string> rest =
        [
            "................",
            "....YYYYYY......",
            "..YYHHHHYYYY....",
            ".YYHHYYKYYYYY...",
            ".YYYYYYKYYYYYY..",
            "YYYYYYYYYYYY....",
            "YYYYYYYYYY......",
            "YYYYYYYY........",
            "YYYYYYYYYY......",
            "YYYYYYYYYYYY....",
            ".YYYYYYYYYYYYY..",
            ".YYYYYYYYYYYYY..",
            "..YYDDDDYYYY....",
            "....YYYYYY......",
            "................",
            "................"
        ];

        // Frame 1: Wide open mouth with energy pellet ahead
        List<string> wideOpen =
        [
            "................",
            "....YYYYYY......",
            "..YYHHHHYYYY....",
            ".YYHHYYKYYYYY...",
            ".YYYYYYKYYYY....",
            "YYYYYYYYYY......",
            "YYYYYYYY....OO..",
            "YYYYYY......OW..",
            "YYYYYYYY........",
            "YYYYYYYYYY......",
            ".YYYYYYYYYYYY...",
            ".YYYYYYYYYYYYY..",
            "..YYDDDDYYYY....",
            "....YYYYYY......",
            "................",
            "................"
        ];

        // Frame 2: Pellet moves closer
        List<string> chompMid =
        [
            "................",
            "....YYYYYY......",
            "..YYHHHHYYYY....",
            ".YYHHYYKYYYYY...",
            ".YYYYYYKYYYYYY..",
            "YYYYYYYYYYYY....",
            "YYYYYYYYY..OO...",
            "YYYYYYYY...OW...",
            "YYYYYYYYY.......",
            "YYYYYYYYYYYY....",
            ".YYYYYYYYYYYYY..",
            ".YYYYYYYYYYYYY..",
            "..YYDDDDYYYY....",
            "....YYYYYY......",
            "................",
            "................"
        ];

        // Frame 3: Chomp closed + gulp!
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

        // Frame 4: Happy bounce with mini celebratory sparkle
        List<string> happyGulp =
        [
            "............O...",
            "....YYYYYY......",
            "..YYHHHHYYYY.W..",
            ".YYHHYYKKYYYY...",
            ".YYYYYYYYYYYYY..",
            "YYYYYYYYYYYYYY..",
            "YYYYYYYYYYYYYY..",
            "YYYYYYYYYYKKKK..",
            "YYYYYYYYYYYYYY..",
            "YYYYYYYYYYYYYY..",
            ".YYYYYYYYYYYYY..",
            "..YYDDDDYYYY....",
            "....YYYYYY......",
            "................",
            "................",
            "................"
        ];

        return new GripPetDefinition
        {
            Id = "chomp-ball",
            Name = "吃豆小子",
            NameEn = "Chomp Ball",
            Author = "SoonpySii",
            Description = "循环张嘴吃豆并开心蹦跳的街机小黄球",
            Mode = "pixel",
            Fps = 5.5,
            BouncePx = 1.0,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [rest, wideOpen, chompMid, closed, happyGulp, chompMid]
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
            ["W"] = "#FFFFFF",
            ["H"] = "#FF4D6D"
        };

        // Frame 0: Calm resting cat pose
        List<string> catRest =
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

        // Frame 1: Tail wag up
        List<string> catTailUp =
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
            "..OOOOCCCCOOOO.O",
            "...OOOOOOOOOO..O",
            "..OCCCCCCCCCCO.O",
            "..OCCCCCCCCCCOO.",
            "...OOOOOOOOOO...",
            "....OO....OO....",
            "................"
        ];

        // Frame 2: Paw wave hello!
        List<string> catWave =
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
            "CCOOOOCCCCOOOO..",
            "CC.OOOOOOOOOO..O",
            "..OCCCCCCCCCCO.O",
            "..OCCCCCCCCCCOO.",
            "...OOOOOOOOOO...",
            "........OO......",
            "................"
        ];

        // Frame 3: Happy purr with floating heart
        List<string> catHeart =
        [
            "..OO..H.H...OO..",
            "..OPO.HHH..OPO..",
            "..OOOD.H.DDOOO..",
            "..OOOOOOOOOOOO..",
            ".OOODDOOOODDOOO.",
            ".OOOOOOOOOOOOOO.",
            ".OOKKOOOOOOKKOO.",
            ".OOOOOOCCOOOOOO.",
            ".OOOOOCPPCOOOOO.",
            "..OOOOCCCCOOOO..",
            "...OOOOOOOOOO..O",
            "..OCCCCCCCCCCO.O",
            "..OCCCCCCCCCCO.O",
            "...OOOOOOOOOO.OO",
            "....OO....OO....",
            "................"
        ];

        // Frame 4: Gentle blink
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
            Description = "摇尾巴、招手、冒爱心与眨眼的温暖小橘猫",
            Mode = "pixel",
            Fps = 4.0,
            BouncePx = 1.0,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [catRest, catTailUp, catWave, catHeart, catTailUp, catBlink]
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
            ["K"] = "#1A237E",
            ["P"] = "#FF80AB"
        };

        // Frame 0: Calm resting front gaze
        List<string> ghostRest =
        [
            "....BBBBBB......",
            "..BBLLLLBBBB....",
            ".BBLLBBBBBBBB...",
            ".BBBBBBBBBBBB...",
            "BBBWWBBBBWWBBB..",
            "BBBWWBBBBWWBBB..",
            "BBBKWBBBBKWBBB..",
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

        // Frame 1: Glance left + wave A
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
            "BBBB.BBBB.BBBB..",
            ".BB...BB...BB...",
            "................",
            "................"
        ];

        // Frame 2: Glance right + wave B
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
            "BBB.BBBBBB.BBB..",
            "BB...BBBB...BB..",
            "................",
            "................"
        ];

        // Frame 3: Look up + float slightly higher
        List<string> ghostUp =
        [
            "..BBLLLLBBBB....",
            ".BBLLBBBBBBBB...",
            ".BBBBBBBBBBBB...",
            "BBBKWBBBBKWBBB..",
            "BBBWWBBBBWWBBB..",
            "BBBWWBBBBWWBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBB.BBBB.BBBB..",
            ".BB...BB...BB...",
            "................",
            "................",
            "................"
        ];

        // Frame 4: Happy blushing smile
        List<string> ghostHappy =
        [
            "....BBBBBB......",
            "..BBLLLLBBBB....",
            ".BBLLBBBBBBBB...",
            ".BBBBBBBBBBBB...",
            "BBBBBBBBBBBBBB..",
            "BBKKKBBBBKKKBB..",
            "BBK.KBBBBK.KBB..",
            "BPBBBBBBBBBBPB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBBBBBBBBBBBBB..",
            "BBB.BBBBBB.BBB..",
            "BB...BBBB...BB..",
            "................",
            "................"
        ];

        return new GripPetDefinition
        {
            Id = "arcade-ghost",
            Name = "小幽灵",
            NameEn = "Arcade Ghost",
            Author = "SoonpySii",
            Description = "四处张望、飘浮与开心脸红的像素小幽灵",
            Mode = "pixel",
            Fps = 4.5,
            BouncePx = 1.6,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [ghostRest, ghostLeft, ghostUp, ghostRight, ghostHappy, ghostLeft]
            }
        };
    }

    private static GripPetDefinition BuildCyberBotPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["S"] = "#90A4AE", // metallic silver
            ["L"] = "#CFD8DC", // highlight silver
            ["D"] = "#546E7A", // dark steel
            ["K"] = "#1C2430", // visor screen
            ["C"] = "#00E5FF", // cyan LED eyes
            ["O"] = "#FF6B00", // antenna beacon
            ["H"] = "#FF4D6D"  // heart display
        };

        List<string> botRest =
        [
            ".......OO.......",
            ".......DD.......",
            "...LLLLLLLLLL...",
            "..LSSSSSSSSSSL..",
            "..SDKKKKKKKKDS..",
            "..SDKCCKKCCKDS..",
            "..SDKCCKKCCKDS..",
            "..SDKKKKKKKKDS..",
            "..LSSSSSSSSSSL..",
            "....DDDDDDDD....",
            "...LSSSSSSSSSL..",
            "..DSSLLLLLLSSD..",
            "..DSSLLLLLLSSD..",
            "....DD....DD....",
            "....DD....DD....",
            "................"
        ];

        List<string> botScan =
        [
            ".......CC.......",
            ".......DD.......",
            "...LLLLLLLLLL...",
            "..LSSSSSSSSSSL..",
            "..SDKKKKKKKKDS..",
            "..SDKKCCKKCCDS..",
            "..SDKKCCKKCCDS..",
            "..SDKKKKKKKKDS..",
            "..LSSSSSSSSSSL..",
            "....DDDDDDDD....",
            "...LSSSSSSSSSL..",
            "..DSSLLLLLLSSD..",
            "..DSSLLLLLLSSD..",
            "....DD....DD....",
            "....DD....DD....",
            "................"
        ];

        List<string> botHappy =
        [
            "......OOOO......",
            ".......DD.......",
            "...LLLLLLLLLL...",
            "..LSSSSSSSSSSL..",
            "..SDKKKKKKKKDS..",
            "..SDKC.KKC.KDS..",
            "..SDC.CKC.CKDS..",
            "..SDKKKKKKKKDS..",
            "..LSSSSSSSSSSL..",
            "....DDDDDDDD....",
            "..DLSSSSSSSSSLD.",
            "..DSSLLLLLLSSD..",
            "....SSLLLLSS....",
            "....DD....DD....",
            "................",
            "................"
        ];

        List<string> botHeart =
        [
            ".......HH.......",
            ".......DD.......",
            "...LLLLLLLLLL...",
            "..LSSSSSSSSSSL..",
            "..SDKKKKKKKKDS..",
            "..SDKKHKKHKKDS..",
            "..SDKKHHHHKKDS..",
            "..SDKKKHHKKKDS..",
            "..LSSSSSSSSSSL..",
            "....DDDDDDDD....",
            "...LSSSSSSSSSL..",
            "..DSSLLLLLLSSD..",
            "..DSSLLLLLLSSD..",
            "....DD....DD....",
            "....DD....DD....",
            "................"
        ];

        List<string> botBlink =
        [
            ".......OO.......",
            ".......DD.......",
            "...LLLLLLLLLL...",
            "..LSSSSSSSSSSL..",
            "..SDKKKKKKKKDS..",
            "..SDKKKKKKKKDS..",
            "..SDKCCKKCCKDS..",
            "..SDKKKKKKKKDS..",
            "..LSSSSSSSSSSL..",
            "....DDDDDDDD....",
            "...LSSSSSSSSSL..",
            "..DSSLLLLLLSSD..",
            "..DSSLLLLLLSSD..",
            "....DD....DD....",
            "....DD....DD....",
            "................"
        ];

        return new GripPetDefinition
        {
            Id = "cyber-bot",
            Name = "像素小机甲",
            NameEn = "Mini Bot",
            Author = "SoonpySii",
            Description = "天线闪烁、屏幕扫描并会比心的小机器人",
            Mode = "pixel",
            Fps = 4.0,
            BouncePx = 1.0,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [botRest, botScan, botHappy, botHeart, botBlink, botRest]
            }
        };
    }

    private static GripPetDefinition BuildHappySlimePet()
    {
        var palette = new Dictionary<string, string>
        {
            ["B"] = "#38BDF8", // jelly sky blue
            ["L"] = "#BAE6FD", // glossy shine
            ["D"] = "#0284C7", // deep outline/shadow
            ["K"] = "#0F172A", // cute eyes
            ["P"] = "#FB7185", // rosy blush
            ["S"] = "#FDE047"  // sparkle star
        };

        List<string> slimeRest =
        [
            "................",
            "................",
            "................",
            "......BBBB......",
            "....BBLLBBBB....",
            "...BBLBBBBBBB...",
            "..BBBBBBBBBBBB..",
            "..BBBKBBBBKBBB..",
            ".BBBBKBBBBKBBBB.",
            ".BBPBBBBBBBBPBB.",
            ".BBBBBBBBBBBBBB.",
            ".BBDDDDDDDDDDBB.",
            "..DDDDDDDDDDDD..",
            "................",
            "................",
            "................"
        ];

        List<string> slimeSquish =
        [
            "................",
            "................",
            "................",
            "................",
            "................",
            ".....BBBBBB.....",
            "...BBLLBBBBBB...",
            "..BBBBBBBBBBBB..",
            ".BBBKBBBBBBKBBB.",
            "BBBPBBBBBBBBPBBB",
            "BBBBBBBBBBBBBBBB",
            "BBBDDDDDDDDDDBBB",
            ".DDDDDDDDDDDDDD.",
            "................",
            "................",
            "................"
        ];

        List<string> slimeHop =
        [
            "......BBBB......",
            "....BBLLBBBB....",
            "...BBLBBBBBBB...",
            "..BBBBBBBBBBBB..",
            "..BBBKBBBBKBBB..",
            "..BBBKBBBBKBBB..",
            "..BPBBBBBBBBPB..",
            "..BBBBBBBBBBBB..",
            "...BBDDDDDDBB...",
            "....DDDDDDDD....",
            "................",
            "................",
            "................",
            "................",
            "................",
            "................"
        ];

        List<string> slimeSparkle =
        [
            ".............S..",
            "................",
            ".S....BBBB......",
            "....BBLLBBBB....",
            "...BBLBBBBBBB...",
            "..BBBBBBBBBBBB..",
            "..BBKKBBBBKKBB..",
            ".BBBBBBBBBBBBBB.",
            ".BBPBBBBBBBBPBB.",
            ".BBBBBBBBBBBBBB.",
            ".BBDDDDDDDDDDBB.",
            "..DDDDDDDDDDDD..",
            "................",
            "................",
            "................",
            "................"
        ];

        List<string> slimeBlink =
        [
            "................",
            "................",
            "................",
            "......BBBB......",
            "....BBLLBBBB....",
            "...BBLBBBBBBB...",
            "..BBBBBBBBBBBB..",
            "..BBBBBBBBBBBB..",
            ".BBBKKBBBBKKBBB.",
            ".BBPBBBBBBBBPBB.",
            ".BBBBBBBBBBBBBB.",
            ".BBDDDDDDDDDDBB.",
            "..DDDDDDDDDDDD..",
            "................",
            "................",
            "................"
        ];

        return new GripPetDefinition
        {
            Id = "happy-slime",
            Name = "果冻史莱姆",
            NameEn = "Jelly Slime",
            Author = "SoonpySii",
            Description = "Q弹压扁、跳起并闪烁星光的水蓝史莱姆",
            Mode = "pixel",
            Fps = 5.0,
            BouncePx = 1.2,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 16,
                Height = 16,
                Palette = palette,
                Frames = [slimeRest, slimeSquish, slimeHop, slimeSparkle, slimeSquish, slimeBlink]
            }
        };
    }
}
