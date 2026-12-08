using System.IO;
using System.Text;
using System.Text.Json;
using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Manages built-in 32x32 multi-state animated desktop pets and custom ".502pet" files in the sibling pets/ folder.
/// Supports importing ".502pet" v1/v2 JSON packages as well as GIF/PNG/JPG images (including per-state multi-GIF binding).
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

    private static readonly JsonDocumentOptions DocOpts = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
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
        _builtInPets = BuiltInGripPetFactory.BuildBuiltInPets();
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
                bool shouldWrite = !File.Exists(refPath);
                if (!shouldWrite)
                {
                    // Upgrade older official reference files automatically when new states are added
                    try
                    {
                        var existingText = File.ReadAllText(refPath, Encoding.UTF8);
                        if (!existingText.Contains("\"schemaVersion\": 2", StringComparison.Ordinal) ||
                            !existingText.Contains("\"hungry\"", StringComparison.Ordinal) ||
                            !existingText.Contains("\"full\"", StringComparison.Ordinal) ||
                            !existingText.Contains("\"satisfied\"", StringComparison.Ordinal))
                            shouldWrite = true;
                    }
                    catch
                    {
                        shouldWrite = true;
                    }
                }

                if (shouldWrite)
                    File.WriteAllText(refPath, SerializePet(pet), Encoding.UTF8);
            }

            var readmePath = Path.Combine(PetsDirectory, "README-制作指南.txt");
            File.WriteAllText(readmePath, BuildPetsReadmeText(), Encoding.UTF8);
        }
        catch
        {
            // Best effort if folder is read-only
        }
    }

    public static string BuildAiPromptTemplate() =>
        """
        请帮我为 502Clip 创作一个高清 9 状态像素动画桌宠，直接输出单个纯 JSON（保存为 .502pet 文件），不要输出多余解释或注释。

        【必须严格遵守的 4 条格式红线】
        1. 支持 32×32（强烈推荐，细节清晰饱满）或 16×16，width 与 height 必须一致。每帧是字符串数组，每行字符数必须严格等于 width；"." 表示透明，严禁把 "." 写入 palette。
        2. 使用 schemaVersion: 2，在 pixel.states 中提供完整 9 种独立状态（每个状态都是二维数组 string[][]，严禁重复同名键、严禁写成一维数组）：
           - "idle"（待机，4~6 帧）：呼吸、眨眼、轻晃等自然动作（日常闲置 10 秒后以第 1 帧保持清醒静态图，0% CPU）
           - "react"（交互欢呼，4~6 帧）：复制/粘贴/存入/截屏/收藏时跳跃、冒爱心/星星/闪电等欢呼动作
           - "drag"（拖拽中，3~4 帧）：按住拖动窗口时悬空蹬腿、加速冲刺、晃动等动作
           - "feed"（投喂，4~6 帧）：单击桌宠时吃美食、咀嚼、冒星光
           - "full"（吃饱，4~6 帧）：累计投喂 30 次后触发的幸福吃饱动图（持续 1 分钟并缓慢消退，配合暖阳高速流光与星光彩粒）
           - "pet"（抚摸，4~6 帧）：在桌宠上滚动滚轮时眯眼撒娇、冒粉色爱心
           - "satisfied"（满足，4~6 帧）：累计抚摸 15 秒后触发的陶醉满足动图（离开鼠标仍保持 1 分钟并缓慢消退，配合星云高速流光与星光彩粒）
           - "sleep"（休眠静置，1 帧）：闲置 10 分钟后静态显示闭眼趴卧/打盹 + zZ（0% CPU）
           - "hungry"（饥饿不开心，1 帧）：30 分钟未互动后静态显示委屈流泪/空饭碗（投喂或抚摸即恢复）
        3. 各状态的帧之间必须有明显可见的像素动作差异（严禁复制粘贴完全相同的帧）。
        4. 输出前自检：纯合法 UTF-8 JSON、无 // 注释、无省略号、无重复键、每帧行数 == height、每行字符数 == width。

        【严格按以下 JSON 结构输出（下方用 16×16 展示 9 状态单帧骨架，正式输出请按 32×32 与上方帧数要求补齐完整 9 状态）】
        {
          "schemaVersion": 2,
          "id": "my-pet-id",
          "name": "中文名称",
          "nameEn": "English Name",
          "author": "AI",
          "description": "一句话介绍角色与 9 种状态动画",
          "mode": "pixel",
          "fps": 8.0,
          "bouncePx": 1.2,
          "pixel": {
            "width": 16,
            "height": 16,
            "palette": {
              "O": "#232326",
              "Y": "#FFD426",
              "W": "#FFFFFF",
              "R": "#FF4D4F",
              "P": "#FF7EB6",
              "B": "#38BDF8",
              "F": "#FB923C"
            },
            "stateFps": {
              "idle": 7.0,
              "react": 10.0,
              "drag": 10.0,
              "feed": 9.0,
              "full": 7.5,
              "pet": 8.0,
              "satisfied": 6.5,
              "sleep": 1.0,
              "hungry": 1.0
            },
            "states": {
              "idle": [
                [
                  "................",
                  "....OOOOOOOO....",
                  "...OYYYYYYYYO...",
                  "..OYYYYYYYYYYO..",
                  "..OYYOWYYOWYYO..",
                  "..OYYOOYYOOYYO..",
                  "..OYRYYYYYYRYO..",
                  "..OYYYYOOYYYYO..",
                  "...OYYYYYYYYO...",
                  "....OYYYYYYO....",
                  "....OYYYYYYO....",
                  ".....OYYYYO.....",
                  ".....OO..OO.....",
                  "................",
                  "................",
                  "................"
                ]
              ],
              "react": [
                [
                  "....OOOOOOOO....",
                  "...OYYYYYYYYO...",
                  "..OYYYYYYYYYYO..",
                  "..OYYOYYYYOYYO..",
                  "..OYO.OYYO.OYO..",
                  "..OYRYYYYYYRYO..",
                  "..OYYYYRRYYYYO..",
                  "...OYYYYYYYYO...",
                  "....OYYYYYYO....",
                  "....OYYYYYYO....",
                  ".....OO..OO.....",
                  "................",
                  "................",
                  "................",
                  "................",
                  "................"
                ]
              ],
              "drag": [
                [
                  "....OOOOOOOO....",
                  "...OYYYYYYYYO...",
                  "..OYYYYYYYYYYO..",
                  "..OYYOWYYOWYYO..",
                  "..OYYOOYYOOYYO..",
                  "..OYRYYYYYYRYO..",
                  "...OYYYYYYYYO...",
                  "....OYYYYYYO....",
                  "...OO.YYYY.OO...",
                  ".....OYYYYO.....",
                  "....OO....OO....",
                  "................",
                  "................",
                  "................",
                  "................",
                  "................"
                ]
              ],
              "feed": [
                [
                  "................",
                  "....OOOOOOOO....",
                  "...OYYYYYYYYO...",
                  "..OYYYYYYYYYYO..",
                  "..OYYOWYYOWYYO..",
                  "..OYYOOYYOOYYO..",
                  "..OYRYYRRYYRYO..",
                  "..OYYYYRRYYYYO..",
                  "...OYYYYYYYYO...",
                  "....OYYYYYYO.FF.",
                  "....OYYYYYYOFFF.",
                  ".....OYYYYO..FF.",
                  ".....OO..OO.....",
                  "................",
                  "................",
                  "................"
                ]
              ],
              "full": [
                [
                  "..W..........W..",
                  "....OOOOOOOO....",
                  "...OYYYYYYYYO...",
                  "..OYYYYYYYYYYO..",
                  "..OYYOOYYOOYYO..",
                  "..OYRYYYYYYRYO..",
                  "..OYYYYRRYYYYO..",
                  "...OYYYYYYYYO...",
                  "...OYYYYYYYYO...",
                  "...OYYYYYYYYO...",
                  "....OYYYYYYO....",
                  "....OO....OO....",
                  "................",
                  "................",
                  "................",
                  "................"
                ]
              ],
              "pet": [
                [
                  "......PP.PP.....",
                  "....OOOOOOOO....",
                  "...OYYYYYYYYO...",
                  "..OYYYYYYYYYYO..",
                  "..OYYOYYYYOYYO..",
                  "..OYO.OYYO.OYO..",
                  "..OYPYYYYYYPYO..",
                  "..OYYYYOOYYYYO..",
                  "...OYYYYYYYYO...",
                  "....OYYYYYYO....",
                  "....OYYYYYYO....",
                  ".....OYYYYO.....",
                  ".....OO..OO.....",
                  "................",
                  "................",
                  "................"
                ]
              ],
              "satisfied": [
                [
                  ".PP....WW....PP.",
                  "..P.OOOOOOOO.P..",
                  "...OYYYYYYYYO...",
                  "..OYYYYYYYYYYO..",
                  "..OYYOOYYOOYYO..",
                  "..OYPYYYYYYPYO..",
                  "..OYYYYPPYYYYO..",
                  "...OYYYYYYYYO...",
                  "....OYYYYYYO....",
                  "....OYYYYYYO....",
                  ".....OYYYYO.....",
                  ".....OO..OO.....",
                  "................",
                  "................",
                  "................",
                  "................"
                ]
              ],
              "sleep": [
                [
                  "...........BB...",
                  "............B...",
                  "...........BB...",
                  "................",
                  "................",
                  "....OOOOOOOO....",
                  "...OYYYYYYYYO...",
                  "..OYYYYYYYYYYO..",
                  "..OYYOOYYOOYYO..",
                  "..OYRYYYYYYRYO..",
                  "...OYYYYYYYYO...",
                  "....OOOOOOOO....",
                  "................",
                  "................",
                  "................",
                  "................"
                ]
              ],
              "hungry": [
                [
                  "................",
                  "....OOOOOOOO....",
                  "...OYYYYYYYYO...",
                  "..OYYYYYYYYYYO..",
                  "..OYYOOYYOOYYO..",
                  "..OYYBYYYYBYYO..",
                  "..OYYYYOOYYYYO..",
                  "...OYYYYYYYYO...",
                  "....OYYYYYYO....",
                  "....OYYYYYYO....",
                  ".....OO..OO.....",
                  "................",
                  "....BBBBBBBB....",
                  ".....BBBBBB.....",
                  "................",
                  "................"
                ]
              ]
            }
          }
        }

        【请为我创作的桌宠角色】：在这里替换为你想要的卡通形象（例如：马里奥路易吉 / 柴犬 / 柯基 / 宇航员 / 皮卡丘）
        """;

    private static string BuildPetsReadmeText() =>
        """
        502Clip 桌宠素材目录（.502pet v2 · 32×32 · 9 状态）
        ==================================================

        本目录已内置 11 套官方 32×32 多状态动画桌宠（elec-mouse、chomp-ball、pixel-cat、arcade-ghost、cyber-bot、happy-slime、pixel-mario、pixel-luigi、iron-hero、princess-zelda、wooden-fish）供参考学习。
        每套桌宠包含 9 种独立状态动画：
        - idle      ：待机活跃（操作或移入后短时活跃，随后保持清醒静态图，0% CPU）
        - react     ：交互欢呼（复制、粘贴、存入、截屏、收藏时触发）
        - drag      ：拖拽中（按住拖动悬浮条时触发）
        - feed      ：投喂美食（单击桌宠时触发）
        - full      ：幸福吃饱（累计投喂 30 次后触发，保持 1 分钟并缓慢消退，配合暖阳高速流光与星光彩粒）
        - pet       ：温柔抚摸（在桌宠上滚动鼠标滚轮时触发）
        - satisfied ：陶醉满足（累计抚摸 15 秒后触发，鼠标离开仍保持 1 分钟并缓慢消退，配合星云高速流光与星光彩粒）
        - sleep     ：静置休眠（10 分钟无操作后静态显示，0% CPU）
        - hungry    ：饿了不开心（30 分钟无互动后静态显示，单击投喂或滚轮抚摸即可恢复）

        如何添加自己的桌宠：
        1. 导入 .502pet：在 502Clip 右键桌宠 ->「管理桌宠...」-> 点击「导入 .502pet」或直接将 .502pet 文件拖入窗口即可使用。
        2. 修改参考素材：复制任意 .502pet 文件，修改文件名与 "id" 字段即可创建自己的角色。
        3. AI 自动创作：在「桌宠管理」中点击「复制 AI 创作提示词」，发给任意 AI 即可直接生成完整 9 状态的标准 .502pet 文件。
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
        else if (IsSupportedImageExtension(ext))
        {
            var imageData = ReadImageData(sourceFilePath);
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
                Fps = 8.0,
                BouncePx = ext == ".gif" ? 0.0 : 1.2,
                Image = imageData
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

    public GripPetDefinition SetCustomPetStateImage(string petId, GripPetState state, string imageFilePath)
    {
        if (string.IsNullOrWhiteSpace(imageFilePath) || !File.Exists(imageFilePath))
            throw new FileNotFoundException("Selected file does not exist.", imageFilePath);

        var ext = Path.GetExtension(imageFilePath).ToLowerInvariant();
        if (!IsSupportedImageExtension(ext))
            throw new InvalidDataException($"Unsupported image type: {ext}");

        var stateImage = ReadImageData(imageFilePath);
        string targetPath;
        GripPetDefinition pet;

        lock (_sync)
        {
            var existing = _customPets.FirstOrDefault(p => string.Equals(p.Id, petId, StringComparison.OrdinalIgnoreCase));
            if (existing is null || existing.IsBuiltIn)
                throw new InvalidOperationException("Only custom pets can bind per-state images.");

            pet = existing;
            pet.SchemaVersion = GripPetDefinition.CurrentSchemaVersion;
            pet.Mode = "image";
            pet.Image ??= new GripPetImageData
            {
                MimeType = stateImage.MimeType,
                Base64 = stateImage.Base64
            };
            pet.Image.StateImages ??= new Dictionary<string, GripPetImageData>(StringComparer.OrdinalIgnoreCase);

            var stateKey = GripPetStateNames.ToKey(state);
            pet.Image.StateImages[stateKey] = stateImage;

            if (state == GripPetState.Idle || string.IsNullOrWhiteSpace(pet.Image.Base64))
            {
                pet.Image.MimeType = stateImage.MimeType;
                pet.Image.Base64 = stateImage.Base64;
            }

            targetPath = !string.IsNullOrWhiteSpace(pet.SourceFilePath)
                ? pet.SourceFilePath!
                : Path.Combine(PetsDirectory, pet.Id + FileExtension);

            Directory.CreateDirectory(PetsDirectory);
            File.WriteAllText(targetPath, SerializePet(pet), Encoding.UTF8);
        }

        ReloadCustomPets();
        return GetActivePet(petId);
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
        bool needsFallback = pet is null
            || (string.Equals(pet.Mode, "pixel", StringComparison.OrdinalIgnoreCase)
                && (pet.Pixel is null || (pet.Pixel.Frames.Count == 0 && (pet.Pixel.States is null || pet.Pixel.States.Count == 0))));
        if (needsFallback)
            pet = TryParseTolerantPixelPet(cleaned) ?? pet;

        if (pet is null) return null;

        pet.Mode = string.IsNullOrWhiteSpace(pet.Mode) ? "dots" : pet.Mode.Trim().ToLowerInvariant();
        pet.Fps = Net48Compat.Clamp(pet.Fps <= 0 ? 8.0 : pet.Fps, 0.5, 24.0);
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
            "pixel" => pet.Pixel is { Width: >= 4, Height: >= 4 } && (pet.Pixel.Frames.Count > 0 || (pet.Pixel.States is { Count: > 0 } && pet.Pixel.States.Values.Any(v => v.Count > 0))),
            "svg_paths" => pet.SvgPaths is { ViewBoxWidth: > 0, ViewBoxHeight: > 0 } && (pet.SvgPaths.Frames.Count > 0 || (pet.SvgPaths.States is { Count: > 0 } && pet.SvgPaths.States.Values.Any(v => v.Count > 0))),
            "image" => pet.Image is not null && (!string.IsNullOrWhiteSpace(pet.Image.Base64) || (pet.Image.StateImages is { Count: > 0 } && pet.Image.StateImages.Values.Any(v => !string.IsNullOrWhiteSpace(v.Base64)))),
            _ => false
        };

        return valid ? pet : null;
    }

    public static string GetLocalizedName(GripPetDefinition pet) =>
        AppLocalization.IsEnglish
            ? (string.IsNullOrWhiteSpace(pet.NameEn) ? pet.Name : pet.NameEn)
            : (string.IsNullOrWhiteSpace(pet.Name) ? pet.NameEn : pet.Name);

    private static bool IsSupportedImageExtension(string ext) =>
        ext is ".gif" or ".png" or ".jpg" or ".jpeg" or ".bmp";

    private static GripPetImageData ReadImageData(string sourceFilePath)
    {
        var ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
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

        return new GripPetImageData
        {
            MimeType = mime,
            Base64 = Convert.ToBase64String(bytes)
        };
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
                else if (string.Equals(prop.Name, "states", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    pixel.States ??= new Dictionary<string, List<List<string>>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var stateProp in prop.Value.EnumerateObject())
                    {
                        if (stateProp.Value.ValueKind != JsonValueKind.Array) continue;
                        var list = new List<List<string>>();
                        CollectPixelFrames(stateProp.Value, list);
                        if (list.Count > 0)
                            pixel.States[stateProp.Name.Trim().ToLowerInvariant()] = list;
                    }
                }
            }

            if (pixel.Frames.Count == 0 && (pixel.States is null || pixel.States.Count == 0))
                return null;

            return new GripPetDefinition
            {
                SchemaVersion = ReadIntProp(root, "schemaVersion", GripPetDefinition.CurrentSchemaVersion),
                Id = ReadStringProp(root, "id") ?? string.Empty,
                Name = ReadStringProp(root, "name") ?? string.Empty,
                NameEn = ReadStringProp(root, "nameEn") ?? string.Empty,
                Author = ReadStringProp(root, "author") ?? string.Empty,
                Description = ReadStringProp(root, "description") ?? string.Empty,
                Mode = "pixel",
                Fps = ReadDoubleProp(root, "fps", 8.0),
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

        NormalizeFrameList(pixel.Frames, w);

        if (pixel.States is not null)
        {
            foreach (var list in pixel.States.Values)
                NormalizeFrameList(list, w);

            if (pixel.Frames.Count == 0)
            {
                if (pixel.States.TryGetValue(GripPetStateNames.Idle, out var idle) && idle.Count > 0)
                    pixel.Frames = idle;
                else
                {
                    var first = pixel.States.Values.FirstOrDefault(v => v.Count > 0);
                    if (first is not null)
                        pixel.Frames = first;
                }
            }
        }
    }

    private static void NormalizeFrameList(List<List<string>>? frames, int width)
    {
        if (frames is null) return;
        foreach (var frame in frames)
        {
            for (int i = 0; i < frame.Count; i++)
            {
                var row = frame[i] ?? string.Empty;
                while (row.Length > width && row.EndsWith(".", StringComparison.Ordinal))
                    row = row.Substring(0, row.Length - 1);
                if (row.Length > width)
                    row = row.Substring(0, width);
                else if (row.Length < width)
                    row = row.PadRight(width, '.');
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
}
