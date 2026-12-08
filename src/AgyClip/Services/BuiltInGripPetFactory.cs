using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Builds all 6 built-in 32x32 multi-state (idle / react / drag / sleep) pixel-art desktop pets.
/// Each pet exports cleanly as a standard ".502pet" v2 JSON package into the sibling pets/ directory.
/// </summary>
internal static class BuiltInGripPetFactory
{
    public static List<GripPetDefinition> BuildBuiltInPets()
    {
        return
        [
            new GripPetDefinition
            {
                SchemaVersion = GripPetDefinition.CurrentSchemaVersion,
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
            BuildHappySlimePet(),
            BuildMarioPet(),
            BuildLuigiPet(),
            BuildIronManPet(),
            BuildZeldaPet(),
            BuildWoodenFishPet()
        ];
    }

    // -------------------------------------------------------------------------
    // 1. 电电鼠 (Spark Mouse) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildElecMousePet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#2B2118", // crisp dark warm outline
            ["K"] = "#1E1E22", // ear tips & deep eye
            ["Y"] = "#FFD426", // bright electric yellow
            ["L"] = "#FFF08A", // sunlit highlight yellow
            ["D"] = "#E8A60C", // warm shading yellow
            ["R"] = "#FF3B30", // rosy electric cheeks
            ["W"] = "#FFFFFF", // eye highlight & shine
            ["C"] = "#38BDF8", // electric cyan spark
            ["Z"] = "#FEF08A", // lightning glow
            ["P"] = "#FB7185", // cute mouth
            ["B"] = "#94A3B8"  // sleepy Zzz cool gray-blue
        };

        List<string> DrawMouse(int bodyDy, int earSkew, bool blink, bool happyEyes, bool spark, bool dragPose, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            if (sleepPose)
            {
                // Curled sleepy ball with drooped ears
                c.FillEllipse(16, 22, 10, 7, 'Y');
                c.FillEllipse(16, 24, 9, 4, 'D');
                c.FillEllipse(15, 19, 6, 3, 'L');
                // Drooped ears
                c.FillTriangle(7, 17, 3, 21, 9, 22, 'Y');
                c.FillTriangle(4, 20, 3, 21, 6, 21, 'K');
                c.FillTriangle(25, 17, 29, 21, 23, 22, 'Y');
                c.FillTriangle(28, 20, 29, 21, 26, 21, 'K');
                c.AddOutline('O');
                // Closed peaceful eyes & rosy cheeks
                c.DrawLine(11, 21, 13, 21, 'K');
                c.DrawLine(19, 21, 21, 21, 'K');
                c.FillRect(9, 22, 2, 2, 'R');
                c.FillRect(21, 22, 2, 2, 'R');
                c.Set(16, 22, 'P');
                // Floating Zzz
                c.DrawZzz(22, 7, 'B');
                c.DrawSmallZ(18, 11, 'C');
                return c.ToRows();
            }

            int cy = 17 + bodyDy;
            // Ears (long pointed electric mouse ears)
            int lEarTipX = 5 + earSkew;
            int rEarTipX = 26 - earSkew;
            int earTipY = dragPose ? 2 : 3 + bodyDy;
            c.FillTriangle(lEarTipX, earTipY, 8, cy - 4, 13, cy - 6, 'Y');
            c.FillTriangle(lEarTipX, earTipY, lEarTipX + 2, earTipY + 4, lEarTipX + 4, earTipY + 2, 'K');
            c.FillTriangle(rEarTipX, earTipY, 23, cy - 4, 18, cy - 6, 'Y');
            c.FillTriangle(rEarTipX, earTipY, rEarTipX - 2, earTipY + 4, rEarTipX - 4, earTipY + 2, 'K');

            // Lightning tail peeking on right
            int tailShift = (phase % 2 == 0) ? 0 : 1;
            c.DrawThickLine(23, cy + 5, 27, cy + 1 - tailShift, 'D');
            c.DrawThickLine(26, cy + 1 - tailShift, 29, cy - 3 - tailShift, 'Y');

            // Round chubby head + torso
            c.FillEllipse(16, cy + 5, 8, 6, 'Y');
            c.FillEllipse(16, cy + 8, 7, 3, 'D');
            c.FillEllipse(16, cy - 1, 9, 7, 'Y');
            c.FillEllipse(14, cy - 4, 5, 3, 'L');

            // Little paws & dangling feet
            if (dragPose)
            {
                int kick = (phase % 2 == 0) ? -1 : 1;
                c.FillEllipse(11, cy + 10 + kick, 2, 3, 'D');
                c.FillEllipse(20, cy + 10 - kick, 2, 3, 'D');
                // Arms flailing out
                c.FillEllipse(7, cy + 3 - kick, 2, 2, 'Y');
                c.FillEllipse(25, cy + 3 + kick, 2, 2, 'Y');
            }
            else
            {
                c.FillEllipse(11, cy + 10, 2, 2, 'D');
                c.FillEllipse(20, cy + 10, 2, 2, 'D');
            }

            c.AddOutline('O');

            // Cheeks
            c.FillEllipse(10, cy + 2, 2, 2, 'R');
            c.FillEllipse(22, cy + 2, 2, 2, 'R');
            if (spark)
            {
                c.Set(10, cy + 1, 'Z');
                c.Set(22, cy + 1, 'Z');
            }

            // Eyes
            if (happyEyes)
            {
                // ^ ^ happy eyes
                c.Set(11, cy - 1, 'K'); c.Set(12, cy - 2, 'K'); c.Set(13, cy - 1, 'K');
                c.Set(18, cy - 1, 'K'); c.Set(19, cy - 2, 'K'); c.Set(20, cy - 1, 'K');
            }
            else if (blink)
            {
                c.DrawLine(11, cy - 1, 13, cy - 1, 'K');
                c.DrawLine(18, cy - 1, 20, cy - 1, 'K');
            }
            else
            {
                c.FillRect(11, cy - 3, 3, 3, 'K');
                c.FillRect(18, cy - 3, 3, 3, 'K');
                c.Set(11, cy - 3, 'W');
                c.Set(18, cy - 3, 'W');
            }

            // Cute nose + mouth
            c.Set(16, cy, 'K');
            if (happyEyes || spark)
            {
                c.FillRect(15, cy + 1, 2, 2, 'P');
            }
            else
            {
                c.Set(15, cy + 1, 'O');
                c.Set(17, cy + 1, 'O');
            }

            // Spark FX
            if (spark)
            {
                c.DrawSparkle(3, 8 + (phase % 2) * 3, phase % 2 == 0 ? 'C' : 'Z');
                c.DrawSparkle(28, 7 + ((phase + 1) % 2) * 3, phase % 2 == 0 ? 'Z' : 'C');
                c.DrawBolt(2, 19, 'C');
                c.DrawBolt(28, 18, 'Z');
            }
            else if (dragPose)
            {
                // Motion wind streaks
                c.DrawLine(2, 10 + (phase % 2) * 2, 5, 10 + (phase % 2) * 2, 'C');
                c.DrawLine(27, 13 + ((phase + 1) % 2) * 2, 30, 13 + ((phase + 1) % 2) * 2, 'C');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawMouse(0, 0, false, false, false, false, false, 0),
            DrawMouse(0, 1, false, false, false, false, false, 1),
            DrawMouse(-1, 1, false, false, false, false, false, 2),
            DrawMouse(0, 0, true, false, false, false, false, 3),
            DrawMouse(0, -1, false, false, false, false, false, 4),
            DrawMouse(1, 0, false, false, false, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawMouse(1, -1, false, false, true, false, false, 0),
            DrawMouse(-2, 1, false, true, true, false, false, 1),
            DrawMouse(-3, 2, false, true, true, false, false, 2),
            DrawMouse(-2, 1, false, true, true, false, false, 3),
            DrawMouse(0, 0, false, true, true, false, false, 4),
            DrawMouse(0, 0, false, false, true, false, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawMouse(-1, -1, false, false, false, true, false, 0),
            DrawMouse(-2, 0, false, false, false, true, false, 1),
            DrawMouse(-1, 1, false, false, false, true, false, 2),
            DrawMouse(-2, 0, true, false, false, true, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawMouse(0, 0, true, false, false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "elec-mouse", "电电鼠", "Spark Mouse",
            "32×32 高清多状态电电鼠：待机抖耳眨眼、交互蹦跳放电、拖拽悬空蹬腿、闲置打盹休眠",
            palette, 8.0, 1.2, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 7.5, reactFps: 10.0, dragFps: 10.0);
    }

    // -------------------------------------------------------------------------
    // 2. 吃豆小子 (Chomp Ball) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildChompBallPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#2B2118",
            ["Y"] = "#FFCA18",
            ["L"] = "#FFF29C",
            ["D"] = "#E09600",
            ["K"] = "#1E1E22",
            ["W"] = "#FFFFFF",
            ["R"] = "#FF5A5F",
            ["C"] = "#38BDF8",
            ["G"] = "#FDE047",
            ["B"] = "#94A3B8"
        };

        List<string> DrawChomp(int dy, int mouthOpen, int pelletX, bool blink, bool goggles, bool sparkle, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            int cx = 14;
            int cy = 16 + dy;

            if (sleepPose)
            {
                c.FillEllipse(16, 19, 10, 9, 'Y');
                c.FillEllipse(16, 22, 9, 5, 'D');
                c.FillEllipse(13, 14, 5, 3, 'L');
                c.AddOutline('O');
                c.DrawLine(13, 17, 16, 17, 'K');
                c.Set(18, 19, 'R'); c.Set(19, 19, 'R');
                c.DrawZzz(23, 6, 'B');
                c.DrawSmallZ(19, 10, 'C');
                return c.ToRows();
            }

            c.FillEllipse(cx, cy, 10, 10, 'Y');
            c.FillEllipse(cx, cy + 4, 9, 5, 'D');
            c.FillEllipse(cx - 3, cy - 5, 4, 2, 'L');

            // Carve chomping mouth wedge on the right
            if (mouthOpen > 0)
            {
                for (int dx = 0; dx <= 12; dx++)
                {
                    int halfH = (dx * mouthOpen) / 9;
                    for (int m = -halfH; m <= halfH; m++)
                        c.Set(cx + dx, cy + m, '.');
                }
            }

            c.AddOutline('O');

            // Eye or racing goggles
            if (goggles)
            {
                c.FillRect(cx - 2, cy - 6, 8, 4, 'O');
                c.FillRect(cx - 1, cy - 5, 6, 2, 'C');
                c.Set(cx, cy - 5, 'W');
                // Speed lines behind
                c.DrawLine(1, cy - 4 + (phase % 2), 4, cy - 4 + (phase % 2), 'C');
                c.DrawLine(0, cy + 1, 3, cy + 1, 'G');
                c.DrawLine(1, cy + 5 - (phase % 2), 4, cy + 5 - (phase % 2), 'C');
            }
            else if (blink)
            {
                c.DrawLine(cx - 1, cy - 4, cx + 2, cy - 4, 'K');
            }
            else
            {
                c.FillRect(cx - 1, cy - 6, 3, 3, 'K');
                c.Set(cx - 1, cy - 6, 'W');
            }

            // Rosy cheek
            c.FillRect(cx - 4, cy + 1, 2, 2, 'R');

            // Energy pellets
            if (pelletX > 0 && pelletX < 30)
            {
                c.FillEllipse(pelletX, cy, 2, 2, 'G');
                c.Set(pelletX - 1, cy - 1, 'W');
            }

            if (sparkle)
            {
                c.DrawSparkle(26, 7 + (phase % 2) * 2, 'G');
                c.DrawSparkle(5, 6 + ((phase + 1) % 2) * 2, 'C');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawChomp(0, 2, 27, false, false, false, false, 0),
            DrawChomp(0, 3, 27, false, false, false, false, 1),
            DrawChomp(-1, 2, 27, false, false, false, false, 2),
            DrawChomp(0, 1, 27, true, false, false, false, 3),
            DrawChomp(0, 2, 27, false, false, false, false, 4),
            DrawChomp(1, 3, 27, false, false, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawChomp(0, 6, 26, false, false, true, false, 0),
            DrawChomp(-1, 8, 23, false, false, true, false, 1),
            DrawChomp(-2, 4, 20, false, false, true, false, 2),
            DrawChomp(-1, 1, 0, false, false, true, false, 3),
            DrawChomp(0, 7, 27, false, false, true, false, 4),
            DrawChomp(0, 3, 25, false, false, true, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawChomp(-1, 5, 0, false, true, false, false, 0),
            DrawChomp(0, 7, 0, false, true, false, false, 1),
            DrawChomp(1, 4, 0, false, true, false, false, 2),
            DrawChomp(0, 6, 0, false, true, false, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawChomp(0, 0, 0, true, false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "chomp-ball", "吃豆小子", "Chomp Ball",
            "32×32 高清吃豆小子：待机轻嚼、交互猛吃能量豆、拖拽护目镜冲刺、闲置微笑休眠",
            palette, 8.0, 1.0, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 7.0, reactFps: 10.5, dragFps: 10.0);
    }

    // -------------------------------------------------------------------------
    // 3. 像素橘猫 (Pixel Cat) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildPixelCatPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#3A2316", // warm brown outline
            ["A"] = "#F59E3F", // ginger orange main
            ["L"] = "#FDE0A6", // cream highlight
            ["D"] = "#D97719", // ginger tabby stripe
            ["C"] = "#FFF8EB", // cream muzzle & belly
            ["P"] = "#FF7BA0", // pink ears, nose & hearts
            ["K"] = "#1E1E22", // eyes
            ["W"] = "#FFFFFF", // eye highlight
            ["B"] = "#94A3B8"  // Zzz
        };

        List<string> DrawCat(int dy, int tailPhase, bool blink, bool heartReact, bool dragPose, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            if (sleepPose)
            {
                // Cozy curled cat loaf
                c.FillEllipse(16, 22, 10, 6, 'A');
                c.FillEllipse(16, 24, 9, 3, 'D');
                c.FillEllipse(12, 19, 6, 5, 'A');
                c.FillTriangle(7, 13, 7, 18, 11, 16, 'A');
                c.FillTriangle(17, 13, 17, 18, 13, 16, 'A');
                c.Set(8, 15, 'P'); c.Set(16, 15, 'P');
                c.AddOutline('O');
                c.DrawLine(9, 20, 11, 20, 'K');
                c.DrawLine(13, 20, 15, 20, 'K');
                c.Set(12, 21, 'P');
                c.DrawZzz(21, 7, 'B');
                c.DrawSmallZ(18, 11, 'B');
                return c.ToRows();
            }

            int cy = 16 + dy;

            // Swishing curled tail on right
            int tx = 25 + (tailPhase % 3 == 0 ? 0 : tailPhase % 3 == 1 ? 1 : -1);
            c.DrawThickLine(22, cy + 7, tx, cy + 3, 'A');
            c.DrawThickLine(tx, cy + 3, tx + 1, cy - 1, 'D');
            c.Set(tx + 1, cy - 2, 'C');

            // Pointy cat ears
            c.FillTriangle(7, cy - 11, 7, cy - 4, 13, cy - 6, 'A');
            c.FillTriangle(25, cy - 11, 25, cy - 4, 19, cy - 6, 'A');
            c.FillTriangle(8, cy - 9, 8, cy - 5, 11, cy - 6, 'P');
            c.FillTriangle(24, cy - 9, 24, cy - 5, 21, cy - 6, 'P');

            // Body & chubby head
            c.FillEllipse(16, cy + 6, 8, 6, 'A');
            c.FillEllipse(16, cy + 7, 5, 4, 'C');
            c.FillEllipse(16, cy - 1, 9, 7, 'A');
            c.FillEllipse(16, cy + 2, 5, 3, 'C');
            // Tabby forehead stripes
            c.DrawLine(16, cy - 7, 16, cy - 5, 'D');
            c.DrawLine(13, cy - 6, 14, cy - 5, 'D');
            c.DrawLine(19, cy - 6, 18, cy - 5, 'D');

            // Paws
            if (heartReact)
            {
                c.FillEllipse(8, cy + 2, 2, 2, 'C');
                c.FillEllipse(24, cy + 2, 2, 2, 'C');
            }
            else if (dragPose)
            {
                int swing = phase % 2 == 0 ? -1 : 1;
                c.FillEllipse(12 + swing, cy + 11, 2, 2, 'C');
                c.FillEllipse(20 + swing, cy + 11, 2, 2, 'C');
            }
            else
            {
                c.FillEllipse(12, cy + 11, 2, 2, 'C');
                c.FillEllipse(20, cy + 11, 2, 2, 'C');
            }

            c.AddOutline('O');

            // Eyes
            if (heartReact)
            {
                c.Set(11, cy - 1, 'K'); c.Set(12, cy - 2, 'K'); c.Set(13, cy - 1, 'K');
                c.Set(19, cy - 1, 'K'); c.Set(20, cy - 2, 'K'); c.Set(21, cy - 1, 'K');
            }
            else if (blink)
            {
                c.DrawLine(11, cy - 1, 13, cy - 1, 'K');
                c.DrawLine(19, cy - 1, 21, cy - 1, 'K');
            }
            else
            {
                c.FillRect(11, cy - 3, 3, 3, 'K');
                c.FillRect(19, cy - 3, 3, 3, 'K');
                c.Set(11, cy - 3, 'W');
                c.Set(19, cy - 3, 'W');
            }

            // Pink nose & whiskers
            c.Set(16, cy + 1, 'P');
            c.Set(15, cy + 2, 'O'); c.Set(17, cy + 2, 'O');
            c.Set(9, cy + 1, 'P'); c.Set(23, cy + 1, 'P');

            if (heartReact)
            {
                c.DrawHeart(3, 4 + (phase % 2), 'P');
                c.DrawHeart(24, 3 + ((phase + 1) % 2), 'P');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawCat(0, 0, false, false, false, false, 0),
            DrawCat(0, 1, false, false, false, false, 1),
            DrawCat(-1, 2, false, false, false, false, 2),
            DrawCat(0, 1, true, false, false, false, 3),
            DrawCat(0, 0, false, false, false, false, 4),
            DrawCat(1, 2, false, false, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawCat(1, 1, false, true, false, false, 0),
            DrawCat(-2, 2, false, true, false, false, 1),
            DrawCat(-3, 0, false, true, false, false, 2),
            DrawCat(-2, 1, false, true, false, false, 3),
            DrawCat(0, 2, false, true, false, false, 4),
            DrawCat(0, 0, false, true, false, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawCat(-1, 0, false, false, true, false, 0),
            DrawCat(-2, 1, false, false, true, false, 1),
            DrawCat(-1, 2, false, false, true, false, 2),
            DrawCat(-2, 1, true, false, true, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawCat(0, 0, true, false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "pixel-cat", "像素橘猫", "Pixel Cat",
            "32×32 高清像素橘猫：待机摇尾眨眼、交互举爪冒爱心、拖拽晃爪、闲置蜷缩打盹",
            palette, 7.5, 1.0, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 7.0, reactFps: 9.5, dragFps: 9.5);
    }

    // -------------------------------------------------------------------------
    // 4. 小幽灵 (Arcade Ghost) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildArcadeGhostPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#3B1D36",
            ["G"] = "#FF6B6B", // vivid coral ghost
            ["L"] = "#FFA8A8", // soft highlight
            ["D"] = "#E04848", // deeper bottom shade
            ["W"] = "#FFFFFF", // big white eyes
            ["B"] = "#1D4ED8", // glossy blue pupils
            ["C"] = "#38BDF8", // sparkles & nightcap
            ["Y"] = "#FDE047", // stars
            ["P"] = "#F472B6", // blush
            ["Z"] = "#94A3B8"
        };

        List<string> DrawGhost(int dy, int pupilDx, int wavePhase, bool reactStar, bool dragZoom, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            int cy = 15 + dy;

            // Dome head + skirt body
            c.FillEllipse(16, cy - 2, 9, 9, 'G');
            c.FillRect(7, cy - 2, 19, 11, 'G');
            c.FillEllipse(13, cy - 6, 4, 2, 'L');
            c.FillRect(7, cy + 5, 19, 4, 'D');

            // Animated scalloped bottom skirt
            for (int x = 7; x <= 25; x++)
            {
                double wave = Math.Sin((x - 7 + wavePhase * 2.2) * 0.65);
                if (wave > 0.2)
                    c.Set(x, cy + 9, 'D');
                if (wave > 0.6)
                    c.Set(x, cy + 10, 'D');
                if (wave < -0.5)
                    c.Set(x, cy + 8, '.');
            }

            if (sleepPose)
            {
                // Cute blue nightcap
                c.FillTriangle(9, cy - 9, 23, cy - 9, 25, cy - 13, 'C');
                c.FillEllipse(26, cy - 13, 2, 2, 'W');
            }

            c.AddOutline('O');

            if (sleepPose)
            {
                c.DrawLine(11, cy - 1, 14, cy - 1, 'O');
                c.DrawLine(18, cy - 1, 21, cy - 1, 'O');
                c.FillRect(10, cy + 1, 2, 1, 'P');
                c.FillRect(20, cy + 1, 2, 1, 'P');
                c.DrawZzz(22, 4, 'Z');
                return c.ToRows();
            }

            // Big retro arcade eyes
            c.FillEllipse(12, cy - 1, 3, 3, 'W');
            c.FillEllipse(20, cy - 1, 3, 3, 'W');
            c.FillRect(12 + pupilDx, cy - 1, 2, 2, 'B');
            c.FillRect(20 + pupilDx, cy - 1, 2, 2, 'B');

            if (reactStar)
            {
                c.FillRect(9, cy + 2, 2, 1, 'P');
                c.FillRect(21, cy + 2, 2, 1, 'P');
                c.DrawSparkle(3, 6 + (phase % 2) * 2, 'Y');
                c.DrawSparkle(28, 7 + ((phase + 1) % 2) * 2, 'C');
            }
            else if (dragZoom)
            {
                c.DrawLine(1, cy - 2 + (phase % 2), 5, cy - 2 + (phase % 2), 'C');
                c.DrawLine(2, cy + 4 - (phase % 2), 5, cy + 4 - (phase % 2), 'Y');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawGhost(0, 0, 0, false, false, false, 0),
            DrawGhost(-1, 1, 1, false, false, false, 1),
            DrawGhost(-1, 1, 2, false, false, false, 2),
            DrawGhost(0, 0, 3, false, false, false, 3),
            DrawGhost(1, -1, 4, false, false, false, 4),
            DrawGhost(0, -1, 5, false, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawGhost(-1, 0, 0, true, false, false, 0),
            DrawGhost(-3, 1, 1, true, false, false, 1),
            DrawGhost(-3, -1, 2, true, false, false, 2),
            DrawGhost(-2, 1, 3, true, false, false, 3),
            DrawGhost(-1, 0, 4, true, false, false, 4),
            DrawGhost(0, 0, 5, true, false, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawGhost(-1, 1, 0, false, true, false, 0),
            DrawGhost(-2, 1, 2, false, true, false, 1),
            DrawGhost(-1, 1, 4, false, true, false, 2),
            DrawGhost(0, 1, 5, false, true, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawGhost(1, 0, 0, false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "arcade-ghost", "小幽灵", "Arcade Ghost",
            "32×32 高清复古小幽灵：待机波浪悬浮张望、交互星光雀跃、拖拽加速飘移、闲置睡帽打盹",
            palette, 8.0, 1.5, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 8.0, reactFps: 10.0, dragFps: 11.0);
    }

    // -------------------------------------------------------------------------
    // 5. 像素小机器 (Cyber Bot) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildCyberBotPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#1E293B", // dark navy outline
            ["M"] = "#E2E8F0", // brushed silver white
            ["S"] = "#94A3B8", // cool steel shadow
            ["W"] = "#FFFFFF", // bright sheen
            ["V"] = "#0F172A", // glossy dark visor
            ["C"] = "#22D3EE", // neon cyan LED
            ["G"] = "#34D399", // emerald LED
            ["P"] = "#FB7185", // heart LED
            ["F"] = "#FB923C", // jet thruster orange
            ["Y"] = "#FDE047"  // thruster core
        };

        List<string> DrawBot(int dy, string faceMode, bool antennaBright, bool jetFlame, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            int cy = 16 + dy;

            // Antenna
            c.DrawLine(16, cy - 11, 16, cy - 8, 'S');
            c.FillEllipse(16, cy - 12, 2, 2, antennaBright ? (phase % 2 == 0 ? 'C' : 'G') : 'S');

            // Ear pods
            c.FillRect(5, cy - 4, 2, 6, 'S');
            c.FillRect(25, cy - 4, 2, 6, 'S');

            // Rounded head & torso
            c.FillRect(7, cy - 8, 18, 13, 'M');
            c.FillRect(8, cy - 7, 16, 2, 'W');
            c.FillRect(7, cy + 2, 18, 3, 'S');
            c.FillRect(10, cy + 5, 12, 6, 'M');
            c.FillRect(10, cy + 9, 12, 2, 'S');

            if (!jetFlame)
            {
                c.FillRect(11, cy + 11, 3, 2, 'S');
                c.FillRect(18, cy + 11, 3, 2, 'S');
            }

            c.AddOutline('O');

            // Dark visor screen
            c.FillRect(9, cy - 5, 14, 7, 'V');

            if (sleepPose)
            {
                // Dim crescent moon icon on visor
                c.Set(15, cy - 3, 'C'); c.Set(14, cy - 2, 'C'); c.Set(14, cy - 1, 'C'); c.Set(15, cy, 'C');
                c.DrawZzz(23, 3, 'S');
                return c.ToRows();
            }

            if (faceMode == "heart")
            {
                c.DrawHeart(13, cy - 4, 'P');
                c.DrawSparkle(3, 6 + (phase % 2) * 2, 'C');
                c.DrawSparkle(28, 7 + ((phase + 1) % 2) * 2, 'G');
            }
            else if (faceMode == "blink")
            {
                c.DrawLine(11, cy - 2, 14, cy - 2, 'C');
                c.DrawLine(18, cy - 2, 21, cy - 2, 'C');
            }
            else if (faceMode == "happy")
            {
                c.Set(11, cy - 1, 'G'); c.Set(12, cy - 2, 'G'); c.Set(13, cy - 1, 'G');
                c.Set(18, cy - 1, 'G'); c.Set(19, cy - 2, 'G'); c.Set(20, cy - 1, 'G');
            }
            else
            {
                c.FillRect(11, cy - 3, 3, 3, 'C');
                c.FillRect(18, cy - 3, 3, 3, 'C');
                c.Set(11, cy - 3, 'W');
                c.Set(18, cy - 3, 'W');
            }

            // Chest LED core
            c.FillRect(15, cy + 7, 2, 2, antennaBright ? 'C' : 'G');

            // Thruster flames while dragging
            if (jetFlame)
            {
                int fl = 3 + (phase % 2) * 2;
                c.FillTriangle(11, cy + 12, 15, cy + 12, 13, cy + 12 + fl, 'F');
                c.FillTriangle(17, cy + 12, 21, cy + 12, 19, cy + 12 + fl, 'F');
                c.Set(13, cy + 13, 'Y');
                c.Set(19, cy + 13, 'Y');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawBot(0, "normal", true, false, false, 0),
            DrawBot(0, "normal", false, false, false, 1),
            DrawBot(-1, "normal", true, false, false, 2),
            DrawBot(0, "blink", true, false, false, 3),
            DrawBot(0, "normal", false, false, false, 4),
            DrawBot(1, "happy", true, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawBot(0, "happy", true, false, false, 0),
            DrawBot(-2, "heart", true, false, false, 1),
            DrawBot(-3, "heart", true, false, false, 2),
            DrawBot(-2, "heart", true, false, false, 3),
            DrawBot(-1, "happy", true, false, false, 4),
            DrawBot(0, "happy", true, false, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawBot(-2, "happy", true, true, false, 0),
            DrawBot(-3, "normal", true, true, false, 1),
            DrawBot(-2, "happy", true, true, false, 2),
            DrawBot(-3, "normal", true, true, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawBot(1, "sleep", false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "cyber-bot", "像素小机器", "Cyber Bot",
            "32×32 高清像素小机器：待机霓虹闪烁、交互爱心屏幕、拖拽喷射推进、闲置月牙休眠",
            palette, 8.0, 1.0, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 7.5, reactFps: 10.0, dragFps: 11.0);
    }

    // -------------------------------------------------------------------------
    // 6. 元气史莱姆 (Happy Slime) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildHappySlimePet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#0C4A6E", // deep ocean outline
            ["S"] = "#38BDF8", // aqua jelly body
            ["L"] = "#BAE6FD", // translucent top sheen
            ["D"] = "#0284C7", // deeper jelly base
            ["W"] = "#FFFFFF", // bright gloss highlight
            ["K"] = "#0F172A", // eyes
            ["P"] = "#FB7185", // rosy blush
            ["Y"] = "#FDE047", // star droplets
            ["B"] = "#94A3B8"  // Zzz
        };

        List<string> DrawSlime(int rx, int ry, int cy, bool blink, bool happy, bool sparkle, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            c.FillEllipse(16, cy, rx, ry, 'S');
            c.FillEllipse(16, cy + Math.Max(2, ry / 2), Math.Max(4, rx - 1), Math.Max(2, ry / 2), 'D');
            c.FillEllipse(13, cy - Math.Max(2, ry / 2), Math.Max(3, rx / 2), Math.Max(2, ry / 3), 'L');
            // Flatten bottom slightly when grounded
            if (!sleepPose && ry <= 10)
                c.FillRect(16 - rx + 2, cy + ry - 2, (rx - 2) * 2 + 1, 2, 'D');

            c.AddOutline('O');

            // Glossy jelly highlight
            c.FillRect(11, cy - Math.Max(2, ry / 2), 2, 2, 'W');

            if (sleepPose)
            {
                c.DrawLine(11, cy, 13, cy, 'K');
                c.DrawLine(19, cy, 21, cy, 'K');
                c.FillRect(10, cy + 1, 2, 1, 'P');
                c.FillRect(20, cy + 1, 2, 1, 'P');
                // Sleep bubble
                c.FillEllipse(22, cy - 2, 2, 2, 'L');
                c.Set(21, cy - 3, 'W');
                c.DrawZzz(22, 6, 'B');
                return c.ToRows();
            }

            if (happy)
            {
                c.Set(11, cy, 'K'); c.Set(12, cy - 1, 'K'); c.Set(13, cy, 'K');
                c.Set(19, cy, 'K'); c.Set(20, cy - 1, 'K'); c.Set(21, cy, 'K');
                c.FillRect(15, cy + 1, 2, 2, 'P');
            }
            else if (blink)
            {
                c.DrawLine(11, cy, 13, cy, 'K');
                c.DrawLine(19, cy, 21, cy, 'K');
            }
            else
            {
                c.FillRect(11, cy - 1, 2, 3, 'K');
                c.FillRect(19, cy - 1, 2, 3, 'K');
                c.Set(11, cy - 1, 'W');
                c.Set(19, cy - 1, 'W');
            }

            c.FillRect(9, cy + 2, 2, 1, 'P');
            c.FillRect(21, cy + 2, 2, 1, 'P');

            if (sparkle)
            {
                c.DrawSparkle(4, 7 + (phase % 2) * 2, 'Y');
                c.DrawSparkle(27, 6 + ((phase + 1) % 2) * 2, 'L');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawSlime(10, 8, 19, false, false, false, false, 0),
            DrawSlime(11, 7, 20, false, false, false, false, 1),
            DrawSlime(10, 8, 19, false, false, false, false, 2),
            DrawSlime(9, 9, 18, true, false, false, false, 3),
            DrawSlime(10, 8, 19, false, false, false, false, 4),
            DrawSlime(11, 7, 20, false, false, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawSlime(12, 6, 21, false, true, true, false, 0),
            DrawSlime(8, 10, 15, false, true, true, false, 1),
            DrawSlime(9, 9, 12, false, true, true, false, 2),
            DrawSlime(9, 9, 15, false, true, true, false, 3),
            DrawSlime(12, 6, 21, false, true, true, false, 4),
            DrawSlime(10, 8, 19, false, true, true, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawSlime(8, 11, 16, false, false, false, false, 0),
            DrawSlime(7, 12, 16, false, false, false, false, 1),
            DrawSlime(8, 11, 16, false, true, false, false, 2),
            DrawSlime(9, 10, 16, false, false, false, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawSlime(12, 6, 22, true, false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "happy-slime", "元气史莱姆", "Happy Slime",
            "32×32 高清果冻史莱姆：待机 Q 弹呼吸、交互高跳星屑、拖拽水滴拉长、闲置摊平吐泡",
            palette, 8.0, 1.0, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 7.5, reactFps: 10.5, dragFps: 10.0);
    }

    // -------------------------------------------------------------------------
    // 7. 马里奥 (Mario) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildMarioPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#231915", // dark warm outline
            ["R"] = "#E52521", // Mario signature red
            ["L"] = "#FF6B63", // cap highlight red
            ["B"] = "#1D4ED8", // royal blue overalls
            ["D"] = "#1E3A8A", // deep overalls shade
            ["S"] = "#FFB88C", // warm peach skin
            ["H"] = "#5C3317", // brown hair, mustache & boots
            ["K"] = "#18181B", // eyes
            ["W"] = "#FFFFFF", // white gloves & cap badge
            ["Y"] = "#FFD426", // gold buttons & coin
            ["C"] = "#38BDF8", // wind/speed accent
            ["Z"] = "#94A3B8"  // Zzz
        };

        List<string> DrawMario(int dy, bool blink, bool jumpCoin, bool dragFly, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            int cy = 16 + dy;

            if (sleepPose)
            {
                // Sitting cozy with red cap pulled gently forward
                c.FillEllipse(16, 15, 8, 5, 'R');
                c.FillRect(9, 16, 15, 2, 'R');
                c.FillRect(14, 12, 4, 3, 'W');
                c.Set(15, 13, 'R'); c.Set(16, 13, 'R');
                c.FillEllipse(16, 20, 6, 4, 'S');
                c.FillRect(10, 18, 2, 3, 'H'); c.FillRect(20, 18, 2, 3, 'H');
                c.FillEllipse(16, 25, 7, 4, 'B');
                c.FillRect(10, 24, 3, 2, 'R'); c.FillRect(19, 24, 3, 2, 'R');
                c.FillEllipse(11, 28, 3, 2, 'H'); c.FillEllipse(21, 28, 3, 2, 'H');
                c.AddOutline('O');
                c.DrawLine(12, 19, 14, 19, 'K');
                c.DrawLine(18, 19, 20, 19, 'K');
                c.FillRect(13, 21, 6, 2, 'H'); // mustache
                c.Set(13, 25, 'Y'); c.Set(19, 25, 'Y');
                c.DrawZzz(23, 5, 'Z');
                c.DrawSmallZ(20, 9, 'Z');
                return c.ToRows();
            }

            // Red peaked cap
            c.FillEllipse(16, cy - 8, 8, 4, 'R');
            c.FillRect(8, cy - 7, 17, 3, 'R');
            c.FillEllipse(14, cy - 10, 4, 1, 'L');
            c.FillRect(14, cy - 10, 4, 3, 'W');
            c.Set(15, cy - 9, 'R'); c.Set(16, cy - 9, 'R');

            // Face & sideburns
            c.FillEllipse(16, cy - 2, 7, 5, 'S');
            c.FillRect(9, cy - 4, 2, 4, 'H');
            c.FillRect(21, cy - 4, 2, 4, 'H');

            // Arms + white gloves
            if (jumpCoin)
            {
                // Right arm punched high in classic coin-hit jump
                c.FillRect(21, cy - 6, 3, 7, 'R');
                c.FillEllipse(23, cy - 8, 2, 2, 'W');
                c.FillRect(7, cy + 4, 4, 3, 'R');
                c.FillEllipse(7, cy + 6, 2, 2, 'W');
            }
            else if (dragFly)
            {
                int flap = phase % 2 == 0 ? -1 : 1;
                c.FillRect(6, cy + 2 + flap, 5, 3, 'R');
                c.FillEllipse(5, cy + 3 + flap, 2, 2, 'W');
                c.FillRect(21, cy + 2 - flap, 5, 3, 'R');
                c.FillEllipse(27, cy + 3 - flap, 2, 2, 'W');
            }
            else
            {
                int armBob = phase % 2 == 0 ? 0 : 1;
                c.FillRect(8, cy + 3 + armBob, 3, 5, 'R');
                c.FillEllipse(8, cy + 8 + armBob, 2, 2, 'W');
                c.FillRect(21, cy + 3 - armBob, 3, 5, 'R');
                c.FillEllipse(24, cy + 8 - armBob, 2, 2, 'W');
            }

            // Overalls torso
            c.FillRect(11, cy + 2, 10, 8, 'B');
            c.FillRect(11, cy + 7, 10, 3, 'D');
            c.FillRect(11, cy + 2, 3, 3, 'R');
            c.FillRect(18, cy + 2, 3, 3, 'R');

            // Legs & brown boots
            if (jumpCoin || dragFly)
            {
                int kick = phase % 2 == 0 ? -1 : 1;
                c.FillRect(11, cy + 9 + kick, 4, 3, 'B');
                c.FillRect(17, cy + 9 - kick, 4, 3, 'B');
                c.FillEllipse(11, cy + 12 + kick, 3, 2, 'H');
                c.FillEllipse(20, cy + 12 - kick, 3, 2, 'H');
            }
            else
            {
                c.FillRect(11, cy + 9, 4, 3, 'B');
                c.FillRect(17, cy + 9, 4, 3, 'B');
                c.FillEllipse(12, cy + 12, 3, 2, 'H');
                c.FillEllipse(20, cy + 12, 3, 2, 'H');
            }

            c.AddOutline('O');

            // Gold buttons on overalls
            c.FillRect(13, cy + 5, 2, 2, 'Y');
            c.FillRect(17, cy + 5, 2, 2, 'Y');

            // Eyes & classic mustache
            if (blink)
            {
                c.DrawLine(12, cy - 3, 14, cy - 3, 'K');
                c.DrawLine(18, cy - 3, 20, cy - 3, 'K');
            }
            else
            {
                c.FillRect(12, cy - 4, 2, 3, 'K');
                c.FillRect(18, cy - 4, 2, 3, 'K');
                c.Set(12, cy - 4, 'W');
                c.Set(18, cy - 4, 'W');
            }
            // Big round nose & thick mustache
            c.FillRect(15, cy - 2, 2, 2, 'S');
            c.FillRect(12, cy, 8, 2, 'H');
            c.Set(11, cy + 1, 'H'); c.Set(20, cy + 1, 'H');

            // Floating gold coin & sparkles on jump react
            if (jumpCoin)
            {
                int coinY = 4 - (phase % 2);
                c.FillEllipse(24, coinY, 2, 3, 'Y');
                c.DrawLine(24, coinY - 1, 24, coinY + 1, 'W');
                c.DrawSparkle(5, 6 + (phase % 2) * 2, 'Y');
            }
            else if (dragFly)
            {
                c.DrawLine(1, cy - 3 + (phase % 2), 4, cy - 3 + (phase % 2), 'C');
                c.DrawLine(1, cy + 8 - (phase % 2), 4, cy + 8 - (phase % 2), 'Y');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawMario(0, false, false, false, false, 0),
            DrawMario(0, false, false, false, false, 1),
            DrawMario(-1, false, false, false, false, 2),
            DrawMario(0, true, false, false, false, 3),
            DrawMario(0, false, false, false, false, 4),
            DrawMario(1, false, false, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawMario(1, false, false, false, false, 0),
            DrawMario(-2, false, true, false, false, 1),
            DrawMario(-3, false, true, false, false, 2),
            DrawMario(-3, false, true, false, false, 3),
            DrawMario(-1, false, true, false, false, 4),
            DrawMario(0, false, true, false, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawMario(-1, false, false, true, false, 0),
            DrawMario(-2, false, false, true, false, 1),
            DrawMario(-1, false, false, true, false, 2),
            DrawMario(-2, true, false, true, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawMario(0, true, false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "pixel-mario", "马里奥", "Mario",
            "32×32 高清像素马里奥：待机轻晃眨眼、交互挥拳顶金币跳跃、拖拽展臂飞行、闲置拉帽打盹",
            palette, 8.0, 1.2, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 7.5, reactFps: 10.5, dragFps: 10.0);
    }

    // -------------------------------------------------------------------------
    // 8. 路易吉 (Luigi) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildLuigiPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#1B2118", // deep outline
            ["G"] = "#00A84B", // Luigi emerald green
            ["L"] = "#4ADE80", // green cap highlight
            ["B"] = "#1E3A8A", // deep indigo overalls
            ["D"] = "#172554", // dark overalls shade
            ["S"] = "#FFBF94", // warm skin
            ["H"] = "#4A2811", // sleek dark mustache & hair
            ["K"] = "#18181B", // eyes
            ["W"] = "#FFFFFF", // white gloves & emblem
            ["Y"] = "#FACC15", // gold buttons & star
            ["C"] = "#38BDF8", // sweat drop / wind
            ["Z"] = "#94A3B8"  // Zzz
        };

        List<string> DrawLuigi(int dy, bool blink, bool flutterJump, bool dragScared, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            int cy = 16 + dy;

            if (sleepPose)
            {
                c.FillEllipse(16, 14, 7, 5, 'G');
                c.FillRect(10, 15, 13, 2, 'G');
                c.FillRect(14, 11, 4, 3, 'W');
                c.Set(15, 12, 'G'); c.Set(15, 13, 'G'); c.Set(16, 13, 'G');
                c.FillEllipse(16, 19, 6, 4, 'S');
                c.FillEllipse(16, 25, 6, 4, 'B');
                c.FillRect(11, 24, 2, 2, 'G'); c.FillRect(19, 24, 2, 2, 'G');
                c.FillEllipse(12, 28, 3, 2, 'H'); c.FillEllipse(20, 28, 3, 2, 'H');
                c.AddOutline('O');
                c.DrawLine(12, 19, 14, 19, 'K');
                c.DrawLine(18, 19, 20, 19, 'K');
                c.FillRect(13, 21, 6, 1, 'H');
                c.Set(13, 25, 'Y'); c.Set(19, 25, 'Y');
                c.DrawZzz(23, 5, 'Z');
                c.DrawSmallZ(20, 9, 'Z');
                return c.ToRows();
            }

            // Slightly taller/slimmer Luigi green cap
            c.FillEllipse(16, cy - 9, 7, 4, 'G');
            c.FillRect(9, cy - 8, 15, 3, 'G');
            c.FillEllipse(14, cy - 11, 3, 1, 'L');
            c.FillRect(14, cy - 11, 4, 3, 'W');
            c.Set(15, cy - 10, 'G'); c.Set(15, cy - 9, 'G'); c.Set(16, cy - 9, 'G');

            // Slightly elongated oval face & sideburns
            c.FillEllipse(16, cy - 2, 6, 5, 'S');
            c.FillRect(10, cy - 5, 2, 4, 'H');
            c.FillRect(20, cy - 5, 2, 4, 'H');

            // Arms + white gloves
            if (dragScared || flutterJump)
            {
                int wave = phase % 2 == 0 ? -1 : 1;
                c.FillRect(7, cy - 2 + wave, 4, 5, 'G');
                c.FillEllipse(7, cy - 3 + wave, 2, 2, 'W');
                c.FillRect(21, cy - 2 - wave, 4, 5, 'G');
                c.FillEllipse(25, cy - 3 - wave, 2, 2, 'W');
            }
            else
            {
                int armBob = phase % 2 == 0 ? 0 : 1;
                c.FillRect(9, cy + 3 + armBob, 2, 6, 'G');
                c.FillEllipse(9, cy + 9 + armBob, 2, 2, 'W');
                c.FillRect(21, cy + 3 - armBob, 2, 6, 'G');
                c.FillEllipse(23, cy + 9 - armBob, 2, 2, 'W');
            }

            // Slimmer tall overalls torso
            c.FillRect(11, cy + 2, 10, 8, 'B');
            c.FillRect(11, cy + 7, 10, 3, 'D');
            c.FillRect(11, cy + 2, 3, 3, 'G');
            c.FillRect(18, cy + 2, 3, 3, 'G');

            // Flutter-kicking legs on react / drag
            if (flutterJump || dragScared)
            {
                int kick = phase % 2 == 0 ? -2 : 2;
                c.FillRect(11, cy + 9 + (kick > 0 ? 1 : -1), 3, 3, 'B');
                c.FillRect(18, cy + 9 - (kick > 0 ? 1 : -1), 3, 3, 'B');
                c.FillEllipse(11, cy + 12 + (kick > 0 ? 1 : -1), 3, 2, 'H');
                c.FillEllipse(20, cy + 12 - (kick > 0 ? 1 : -1), 3, 2, 'H');
            }
            else
            {
                c.FillRect(12, cy + 9, 3, 3, 'B');
                c.FillRect(17, cy + 9, 3, 3, 'B');
                c.FillEllipse(12, cy + 12, 3, 2, 'H');
                c.FillEllipse(20, cy + 12, 3, 2, 'H');
            }

            c.AddOutline('O');

            // Gold buttons
            c.FillRect(13, cy + 5, 2, 2, 'Y');
            c.FillRect(17, cy + 5, 2, 2, 'Y');

            // Eyes & sleek curved mustache
            if (blink)
            {
                c.DrawLine(13, cy - 3, 14, cy - 3, 'K');
                c.DrawLine(18, cy - 3, 19, cy - 3, 'K');
            }
            else
            {
                c.FillRect(13, cy - 5, 2, 3, 'K');
                c.FillRect(17, cy - 5, 2, 3, 'K');
                c.Set(13, cy - 5, 'W');
                c.Set(17, cy - 5, 'W');
            }
            c.FillRect(13, cy, 6, 1, 'H');
            c.Set(12, cy - 1, 'H'); c.Set(19, cy - 1, 'H');

            if (flutterJump)
            {
                c.DrawSparkle(4, 5 + (phase % 2) * 2, 'L');
                c.DrawSparkle(27, 6 + ((phase + 1) % 2) * 2, 'Y');
            }
            else if (dragScared)
            {
                // Cute panic sweat drop
                c.FillRect(24, cy - 7 + (phase % 2), 2, 3, 'C');
                c.Set(24, cy - 7 + (phase % 2), 'W');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawLuigi(0, false, false, false, false, 0),
            DrawLuigi(0, false, false, false, false, 1),
            DrawLuigi(-1, false, false, false, false, 2),
            DrawLuigi(0, true, false, false, false, 3),
            DrawLuigi(0, false, false, false, false, 4),
            DrawLuigi(1, false, false, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawLuigi(1, false, false, false, false, 0),
            DrawLuigi(-2, false, true, false, false, 1),
            DrawLuigi(-3, false, true, false, false, 2),
            DrawLuigi(-3, false, true, false, false, 3),
            DrawLuigi(-2, false, true, false, false, 4),
            DrawLuigi(0, false, true, false, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawLuigi(-1, false, false, true, false, 0),
            DrawLuigi(-2, false, false, true, false, 1),
            DrawLuigi(-1, false, false, true, false, 2),
            DrawLuigi(-2, true, false, true, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawLuigi(0, true, false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "pixel-luigi", "路易吉", "Luigi",
            "32×32 高清像素路易吉：待机轻摆眨眼、交互经典双腿扑腾高跳、拖拽慌张挥手、闲置静坐打盹",
            palette, 8.0, 1.2, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 7.5, reactFps: 11.0, dragFps: 11.0);
    }

    // -------------------------------------------------------------------------
    // 9. 钢铁侠 (Iron Hero) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildIronManPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#1F1215", // armor outline
            ["R"] = "#C81D25", // crimson armor red
            ["D"] = "#7F1D1D", // dark crimson shade
            ["L"] = "#FF6B6B", // glossy armor highlight
            ["G"] = "#FACC15", // metallic gold faceplate & trim
            ["A"] = "#CA8A04", // gold shadow
            ["C"] = "#22D3EE", // glowing arc reactor & eyes
            ["W"] = "#FFFFFF", // bright energy core
            ["F"] = "#FB923C", // jet flame orange
            ["Z"] = "#94A3B8"  // standby Zzz
        };

        List<string> DrawIronMan(int dy, bool eyesBright, bool repulsorBlast, bool rocketFly, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            int cy = 15 + dy;

            // Iconic crimson & gold helmet
            c.FillEllipse(16, cy - 5, 8, 7, 'R');
            c.FillRect(9, cy - 9, 14, 2, 'L');
            // Gold faceplate with forehead notch
            c.FillRect(11, cy - 8, 10, 9, 'G');
            c.FillRect(14, cy - 10, 4, 3, 'R'); // crimson brow center strip
            c.FillRect(12, cy - 1, 8, 2, 'A'); // chin line

            // Armored shoulders & chestplate
            c.FillEllipse(8, cy + 4, 3, 3, 'R');
            c.FillEllipse(24, cy + 4, 3, 3, 'R');
            c.FillRect(10, cy + 2, 12, 9, 'R');
            c.FillRect(10, cy + 8, 12, 3, 'D');
            c.FillRect(12, cy + 9, 8, 1, 'G'); // waist gold trim

            // Arms & gauntlets
            if (repulsorBlast)
            {
                c.FillRect(5, cy + 3, 5, 3, 'G');
                c.FillRect(22, cy + 3, 5, 3, 'G');
                c.FillEllipse(4, cy + 4, 2, 2, 'R');
                c.FillEllipse(28, cy + 4, 2, 2, 'R');
            }
            else
            {
                c.FillRect(7, cy + 5, 3, 5, 'G');
                c.FillRect(22, cy + 5, 3, 5, 'G');
                c.FillRect(7, cy + 8, 3, 2, 'R');
                c.FillRect(22, cy + 8, 3, 2, 'R');
            }

            // Armored legs
            c.FillRect(11, cy + 10, 4, 4, 'G');
            c.FillRect(17, cy + 10, 4, 4, 'G');
            c.FillRect(11, cy + 12, 4, 2, 'R');
            c.FillRect(17, cy + 12, 4, 2, 'R');

            c.AddOutline('O');

            // Glowing Arc Reactor on chest
            c.FillRect(14, cy + 4, 4, 3, sleepPose ? 'A' : 'C');
            if (!sleepPose)
            {
                c.Set(15, cy + 5, 'W');
                c.Set(16, cy + 5, 'W');
            }

            // Helmet glowing LED eyes
            if (sleepPose)
            {
                c.DrawLine(12, cy - 4, 14, cy - 4, 'O');
                c.DrawLine(18, cy - 4, 20, cy - 4, 'O');
                c.DrawZzz(23, 3, 'Z');
                return c.ToRows();
            }

            char eyeCol = eyesBright ? 'W' : 'C';
            c.FillRect(11, cy - 5, 4, 2, 'C');
            c.FillRect(17, cy - 5, 4, 2, 'C');
            c.DrawLine(12, cy - 5, 13, cy - 5, eyeCol);
            c.DrawLine(18, cy - 5, 19, cy - 5, eyeCol);

            // Repulsor energy bursts on React
            if (repulsorBlast)
            {
                int glow = phase % 2 == 0 ? 2 : 3;
                c.FillEllipse(2, cy + 4, glow, glow, 'C');
                c.Set(2, cy + 4, 'W');
                c.FillEllipse(29, cy + 4, glow, glow, 'C');
                c.Set(29, cy + 4, 'W');
                c.DrawSparkle(5, 5 + (phase % 2) * 2, 'G');
                c.DrawSparkle(26, 4 + ((phase + 1) % 2) * 2, 'C');
            }

            // Boot thruster jets on Drag (and tiny hover flicker on Idle)
            if (rocketFly)
            {
                int fl = 4 + (phase % 2) * 2;
                c.FillTriangle(11, cy + 14, 15, cy + 14, 13, cy + 14 + fl, 'F');
                c.FillTriangle(17, cy + 14, 21, cy + 14, 19, cy + 14 + fl, 'F');
                c.DrawLine(13, cy + 14, 13, cy + 16, 'W');
                c.DrawLine(19, cy + 14, 19, cy + 16, 'W');
            }
            else if (phase % 2 == 0 && !repulsorBlast)
            {
                c.Set(13, cy + 15, 'C');
                c.Set(19, cy + 15, 'C');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawIronMan(0, true, false, false, false, 0),
            DrawIronMan(-1, true, false, false, false, 1),
            DrawIronMan(-1, false, false, false, false, 2),
            DrawIronMan(0, true, false, false, false, 3),
            DrawIronMan(1, true, false, false, false, 4),
            DrawIronMan(0, false, false, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawIronMan(0, true, true, false, false, 0),
            DrawIronMan(-2, true, true, false, false, 1),
            DrawIronMan(-3, true, true, false, false, 2),
            DrawIronMan(-2, true, true, false, false, 3),
            DrawIronMan(-1, true, true, false, false, 4),
            DrawIronMan(0, true, true, false, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawIronMan(-2, true, false, true, false, 0),
            DrawIronMan(-3, true, false, true, false, 1),
            DrawIronMan(-2, false, false, true, false, 2),
            DrawIronMan(-3, true, false, true, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawIronMan(1, false, false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "iron-hero", "钢铁侠", "Iron Hero",
            "32×32 高清像素钢铁侠：待机反应堆脉冲悬浮、交互掌心冲击波充能、拖拽双脚喷射飞行、闲置低功耗待机",
            palette, 8.5, 1.3, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 8.0, reactFps: 11.0, dragFps: 12.0);
    }

    // -------------------------------------------------------------------------
    // 10. 塞尔达公主 (Princess Zelda) — 32x32 · 4 States
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildZeldaPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#342246", // soft royal plum outline
            ["H"] = "#F7D05A", // golden blonde hair
            ["L"] = "#FFF2B2", // bright hair & magic highlight
            ["D"] = "#C99728", // golden hair shade & tiara
            ["S"] = "#FFD8BE", // fair porcelain skin
            ["P"] = "#8B5CF6", // royal lavender gown
            ["V"] = "#6D28D9", // deeper royal purple trim
            ["W"] = "#FFFFFF", // ivory gown front & eye shine
            ["C"] = "#0EA5E9", // sapphire tiara gem & blue eyes
            ["R"] = "#FB7185", // rosy blush
            ["Y"] = "#FDE047", // golden Triforce light magic
            ["Z"] = "#94A3B8"  // sleepy Zzz
        };

        List<string> DrawZelda(int dy, int hairSway, bool blink, bool triforceCast, bool magicFloat, bool sleepPose, int phase)
        {
            var c = new PixelCanvas32();
            int cy = 16 + dy;

            // Long flowing golden hair behind head & shoulders
            c.FillEllipse(16, cy - 3, 9, 8, 'H');
            c.FillRect(8 + hairSway, cy - 2, 4, 12, 'H');
            c.FillRect(20 + hairSway, cy - 2, 4, 12, 'H');
            c.FillRect(9 + hairSway, cy + 6, 2, 4, 'D');
            c.FillRect(21 + hairSway, cy + 6, 2, 4, 'D');
            c.FillEllipse(14, cy - 8, 4, 2, 'L');

            // Pointy Hylian ears peeking through hair
            c.DrawLine(6, cy - 2, 8, cy - 1, 'S');
            c.DrawLine(25, cy - 2, 23, cy - 1, 'S');

            // Royal purple & ivory gown
            c.FillTriangle(16, cy + 2, 7, cy + 13, 25, cy + 13, 'P');
            c.FillTriangle(16, cy + 4, 11, cy + 13, 21, cy + 13, 'W');
            c.FillRect(10, cy + 12, 12, 2, 'V');
            // Golden royal waist sash
            c.FillRect(12, cy + 4, 8, 2, 'D');
            c.Set(15, cy + 4, 'Y'); c.Set(16, cy + 4, 'Y');

            // Graceful sleeves/hands
            if (triforceCast)
            {
                c.FillRect(7, cy + 1, 4, 3, 'P');
                c.FillRect(21, cy + 1, 4, 3, 'P');
                c.FillRect(6, cy, 2, 2, 'S');
                c.FillRect(24, cy, 2, 2, 'S');
            }
            else
            {
                c.FillRect(9, cy + 4, 3, 4, 'P');
                c.FillRect(20, cy + 4, 3, 4, 'P');
            }

            // Face
            c.FillEllipse(16, cy - 2, 6, 5, 'S');
            // Side bangs framing forehead
            c.DrawLine(10, cy - 6, 13, cy - 4, 'H');
            c.DrawLine(22, cy - 6, 19, cy - 4, 'H');

            // Golden royal tiara + sapphire gem
            c.DrawLine(11, cy - 8, 21, cy - 8, 'D');
            c.FillTriangle(14, cy - 8, 18, cy - 8, 16, cy - 12, 'Y');
            c.Set(16, cy - 9, 'C');

            c.AddOutline('O');

            // Rosy cheeks
            c.Set(11, cy, 'R');
            c.Set(21, cy, 'R');

            if (sleepPose)
            {
                c.DrawLine(12, cy - 2, 14, cy - 2, 'O');
                c.DrawLine(18, cy - 2, 20, cy - 2, 'O');
                c.DrawZzz(23, 4, 'Z');
                c.DrawSmallZ(20, 8, 'Y');
                return c.ToRows();
            }

            // Expressive royal blue eyes
            if (blink)
            {
                c.DrawLine(12, cy - 2, 14, cy - 2, 'O');
                c.DrawLine(18, cy - 2, 20, cy - 2, 'O');
            }
            else
            {
                c.FillRect(12, cy - 3, 2, 3, 'C');
                c.FillRect(18, cy - 3, 2, 3, 'C');
                c.Set(12, cy - 3, 'W');
                c.Set(18, cy - 3, 'W');
            }

            // Golden Triforce & light magic sparkles on React
            if (triforceCast)
            {
                int ty = 3 + (phase % 2);
                c.Set(26, ty, 'Y');
                c.Set(25, ty + 1, 'Y'); c.Set(27, ty + 1, 'Y');
                c.DrawLine(24, ty + 2, 28, ty + 2, 'Y');
                c.Set(26, ty + 1, 'L');
                c.DrawSparkle(4, 6 + (phase % 2) * 2, 'Y');
                c.DrawSparkle(27, 13 + ((phase + 1) % 2) * 2, 'L');
            }
            else if (magicFloat)
            {
                // Levitating fairy aura sparkles beneath gown
                c.DrawSparkle(8 + (phase % 2) * 3, cy + 13, 'Y');
                c.DrawSparkle(23 - (phase % 2) * 3, cy + 13, 'C');
                c.DrawSparkle(4, cy - 3 + (phase % 2) * 2, 'L');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawZelda(0, 0, false, false, false, false, 0),
            DrawZelda(0, 1, false, false, false, false, 1),
            DrawZelda(-1, 1, false, false, false, false, 2),
            DrawZelda(0, 0, true, false, false, false, 3),
            DrawZelda(0, -1, false, false, false, false, 4),
            DrawZelda(1, 0, false, false, false, false, 5)
        };

        var reactFrames = new List<List<string>>
        {
            DrawZelda(0, 0, false, true, false, false, 0),
            DrawZelda(-1, 1, false, true, false, false, 1),
            DrawZelda(-2, 0, false, true, false, false, 2),
            DrawZelda(-2, -1, false, true, false, false, 3),
            DrawZelda(-1, 0, false, true, false, false, 4),
            DrawZelda(0, 0, false, true, false, false, 5)
        };

        var dragFrames = new List<List<string>>
        {
            DrawZelda(-1, 1, false, false, true, false, 0),
            DrawZelda(-2, 1, false, false, true, false, 1),
            DrawZelda(-1, -1, false, false, true, false, 2),
            DrawZelda(-2, 0, true, false, true, false, 3)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawZelda(1, 0, true, false, false, true, 0)
        };

        return CreateBuiltInPixelPet(
            "princess-zelda", "塞尔达公主", "Princess Zelda",
            "32×32 高清像素塞尔达公主：待机金发轻摇眨眼、交互释放金色三角圣光、拖拽魔法星辉悬浮、闲置静谧休眠",
            palette, 7.5, 1.1, idleFrames, reactFrames, dragFrames, sleepFrames,
            idleFps: 7.0, reactFps: 9.5, dragFps: 9.5);
    }

    // -------------------------------------------------------------------------
    // 11. 功德木鱼 (Wooden Fish) — 32x32 · 7 States (Bespoke Knock & Merit +1)
    // -------------------------------------------------------------------------
    private static GripPetDefinition BuildWoodenFishPet()
    {
        var palette = new Dictionary<string, string>
        {
            ["O"] = "#231710", // crisp dark ink outline
            ["W"] = "#9C5525", // sandalwood midtone
            ["H"] = "#C87D44", // warm carved wood highlight
            ["S"] = "#663313", // deep carved wood shadow
            ["L"] = "#EAA86C", // polished wood specular sheen
            ["C"] = "#3B1B0A", // hollow mouth slit
            ["R"] = "#C92F2F", // royal crimson cushion
            ["D"] = "#8C1A1A", // crimson cushion shadow
            ["G"] = "#F6C945", // gold embroidery & merit glow
            ["Y"] = "#FFF2A6", // bright merit flash / sparkle
            ["M"] = "#D99B5E", // mallet stick
            ["P"] = "#F3E3C8", // mallet padded head
            ["K"] = "#FF7AA2", // cozy zen pet sparkle
            ["Z"] = "#94A3B8", // calm zZ / dust tint
            ["T"] = "#38BDF8"  // waiting teardrop
        };

        List<string> DrawWoodenFish(
            int fishSquash,
            int fishLift,
            int malletMode, // 0=poised high, 1=raising, 2=striking down, 3=rebound, 4=resting aside, 5=drag bounce
            bool meritRipple,
            int plusOneOffsetY, // <0 hidden, >=0 visible at row
            bool polishGlow,
            int polishPhase,
            bool sleeping,
            bool hungry)
        {
            var c = new PixelCanvas32();
            int fy = 17 + fishSquash - fishLift; // wooden fish center Y

            // Embroidered crimson & gold cushion at bottom (anchored unless lifted on drag)
            int cy = 26 - (fishLift > 1 ? 1 : 0);
            c.FillEllipse(14, cy, 11, 3, 'O');
            c.FillEllipse(14, cy, 10, 2, 'R');
            c.DrawLine(6, cy + 1, 22, cy + 1, 'D');
            c.Set(7, cy, 'G');
            c.Set(11, cy, 'G');
            c.Set(15, cy, 'G');
            c.Set(19, cy, 'G');
            c.Set(22, cy, 'G');
            // Cute gold tassels on left/right cushion corners
            c.FillRect(3, cy + 1, 2, 2, 'G');
            c.FillRect(24, cy + 1, 2, 2, 'G');

            // Carved Wooden Fish main body (rounded dome, wide & chubby)
            int rx = 9 + fishSquash;
            int ry = 7 - fishSquash;
            c.FillEllipse(14, fy, rx + 1, ry + 1, 'O');
            c.FillEllipse(14, fy, rx, ry, 'W');

            // Top dome warm wood highlight & glossy sheen
            c.FillEllipse(13, fy - 2, Math.Max(4, rx - 3), Math.Max(2, ry - 4), 'H');
            c.FillRect(10, fy - ry + 2, 5, 1, 'L');
            c.Set(9, fy - ry + 3, 'L');

            // Bottom carved wood shadow
            c.DrawLine(8, fy + ry - 1, 20, fy + ry - 1, 'S');
            c.DrawLine(9, fy + ry - 2, 19, fy + ry - 2, 'S');

            // Classic carved fish-mouth acoustic slit on left side + circular resonant eye-hole
            c.FillRect(5, fy + 1, 8, 2, 'C');
            c.FillEllipse(13, fy + 1, 2, 2, 'C');
            c.Set(13, fy + 1, 'O');
            c.DrawLine(6, fy, 11, fy, 'S');
            c.DrawLine(6, fy + 3, 12, fy + 3, 'S');

            // Carved fish scales / zen eye detail on right flank
            c.FillEllipse(19, fy - 1, 1, 1, 'S');
            c.Set(19, fy - 1, hungry ? 'T' : (sleeping ? 'S' : 'G'));
            c.DrawLine(17, fy + 2, 20, fy + 2, 'S');
            c.DrawLine(18, fy + 3, 21, fy + 3, 'S');

            // Polished sheen sweep during wheel petting
            if (polishGlow)
            {
                int sx = 9 + (polishPhase % 3) * 3;
                c.DrawLine(sx, fy - 4, sx + 2, fy - 2, 'Y');
                c.DrawSparkle(5, 8 + (polishPhase % 2), 'K');
                c.DrawSparkle(24, 9 + ((polishPhase + 1) % 2), 'G');
                if (polishPhase % 2 == 0)
                    c.DrawHeart(23, 3, 'K');
            }

            // Golden merit shockwave halo on strike
            if (meritRipple)
            {
                c.DrawLine(10, fy - ry - 2, 18, fy - ry - 2, 'Y');
                c.Set(8, fy - ry - 1, 'G');
                c.Set(20, fy - ry - 1, 'G');
                c.DrawSparkle(5, 7, 'Y');
                c.DrawSparkle(26, 7, 'G');
            }

            // Floating gold "+1" pixel glyph rising upward on knock!
            if (plusOneOffsetY >= 0)
            {
                int py = plusOneOffsetY;
                // '+' at x=10..12
                c.Set(11, py, 'Y');
                c.Set(10, py + 1, 'Y');
                c.Set(11, py + 1, 'G');
                c.Set(12, py + 1, 'Y');
                c.Set(11, py + 2, 'Y');
                // '1' at x=15..16
                c.Set(15, py, 'Y');
                c.Set(16, py, 'G');
                c.Set(16, py + 1, 'Y');
                c.Set(16, py + 2, 'G');
                c.Set(15, py + 2, 'G');
                c.Set(17, py + 2, 'G');
            }

            // Wooden Mallet (木鱼槌)
            if (malletMode == 0) // poised gently above right
            {
                c.DrawLine(20, 9, 28, 4, 'O');
                c.DrawLine(20, 10, 28, 5, 'M');
                c.FillEllipse(19, 10, 3, 2, 'O');
                c.FillEllipse(19, 10, 2, 1, 'P');
            }
            else if (malletMode == 1) // raised high before strike
            {
                c.DrawLine(21, 6, 29, 2, 'O');
                c.DrawLine(21, 7, 29, 3, 'M');
                c.FillEllipse(20, 7, 3, 2, 'O');
                c.FillEllipse(20, 7, 2, 1, 'P');
            }
            else if (malletMode == 2) // STRIKE! hitting dome
            {
                c.DrawLine(17, fy - ry - 1, 28, fy - ry - 5, 'O');
                c.DrawLine(17, fy - ry, 28, fy - ry - 4, 'M');
                c.FillEllipse(16, fy - ry, 3, 2, 'O');
                c.FillEllipse(16, fy - ry, 2, 1, 'P');
                c.Set(15, fy - ry - 2, 'Y');
                c.Set(18, fy - ry - 2, 'Y');
            }
            else if (malletMode == 3) // lively rebound
            {
                c.DrawLine(19, 8, 28, 3, 'O');
                c.DrawLine(19, 9, 28, 4, 'M');
                c.FillEllipse(18, 9, 3, 2, 'O');
                c.FillEllipse(18, 9, 2, 1, 'P');
            }
            else if (malletMode == 4) // resting peacefully beside cushion
            {
                c.DrawLine(22, 23, 29, 17, 'O');
                c.DrawLine(22, 24, 29, 18, 'M');
                c.FillEllipse(22, 23, 2, 2, 'O');
                c.FillEllipse(22, 23, 1, 1, 'P');
            }
            else // drag bouncing mallet
            {
                c.DrawLine(21, 8 - (fishLift % 2), 29, 5 - (fishLift % 2), 'O');
                c.DrawLine(21, 9 - (fishLift % 2), 29, 6 - (fishLift % 2), 'M');
                c.FillEllipse(20, 9 - (fishLift % 2), 3, 2, 'O');
                c.FillEllipse(20, 9 - (fishLift % 2), 2, 1, 'P');
            }

            if (sleeping)
            {
                c.DrawZzz(21, 4, 'Z');
            }
            else if (hungry)
            {
                // Tiny waiting sweatdrop + cobweb corner lines when ignored 30m
                c.DrawLine(3, 5, 7, 5, 'Z');
                c.DrawLine(4, 6, 6, 8, 'Z');
                c.FillRect(19, fy + 1, 1, 2, 'T');
                c.Set(19, fy + 3, 'Y');
            }

            return c.ToRows();
        }

        var idleFrames = new List<List<string>>
        {
            DrawWoodenFish(0, 0, 0, false, -1, false, 0, false, false),
            DrawWoodenFish(0, 0, 0, false, -1, false, 0, false, false),
            DrawWoodenFish(0, 0, 3, false, -1, false, 0, false, false),
            DrawWoodenFish(0, 0, 0, false, -1, false, 0, false, false),
            DrawWoodenFish(0, 0, 1, false, -1, false, 0, false, false),
            DrawWoodenFish(0, 0, 0, false, -1, false, 0, false, false)
        };

        var knockFrames = new List<List<string>>
        {
            DrawWoodenFish(0, 0, 1, false, -1, false, 0, false, false),
            DrawWoodenFish(1, 0, 2, true,  4,  false, 0, false, false),
            DrawWoodenFish(1, 0, 2, true,  3,  false, 0, false, false),
            DrawWoodenFish(0, 0, 3, true,  2,  false, 0, false, false),
            DrawWoodenFish(0, 0, 0, false, 1,  false, 0, false, false),
            DrawWoodenFish(0, 0, 0, false, 0,  false, 0, false, false)
        };

        var petFrames = new List<List<string>>
        {
            DrawWoodenFish(0, 0, 4, false, -1, true, 0, false, false),
            DrawWoodenFish(0, 0, 4, false, -1, true, 1, false, false),
            DrawWoodenFish(0, 0, 4, false, -1, true, 2, false, false),
            DrawWoodenFish(0, 0, 4, false, -1, true, 1, false, false),
            DrawWoodenFish(0, 0, 4, false, -1, true, 0, false, false),
            DrawWoodenFish(0, 0, 4, false, -1, true, 2, false, false)
        };

        var dragFrames = new List<List<string>>
        {
            DrawWoodenFish(0, 2, 5, false, -1, false, 0, false, false),
            DrawWoodenFish(0, 3, 5, false, -1, false, 0, false, false),
            DrawWoodenFish(0, 2, 5, false, -1, false, 0, false, false),
            DrawWoodenFish(0, 1, 5, false, -1, false, 0, false, false)
        };

        var sleepFrames = new List<List<string>>
        {
            DrawWoodenFish(0, 0, 4, false, -1, false, 0, true, false)
        };

        var hungryFrames = new List<List<string>>
        {
            DrawWoodenFish(0, 0, 4, false, -1, false, 0, false, true)
        };

        // Full (30 knocks -> Merit Overflow radiant golden aura!)
        var fullFrames = new List<List<string>>(6);
        for (int i = 0; i < 6; i++)
        {
            var baseRows = DrawWoodenFish(i % 2 == 0 ? 1 : 0, i % 3 == 1 ? 1 : 0, 3, true, Math.Max(0, 4 - i), false, 0, false, false);
            var c = PixelCanvas32.FromRows(baseRows);
            c.DrawSparkle(4, 4 + (i % 2), 'Y');
            c.DrawSparkle(26, 4 + ((i + 1) % 2), 'G');
            c.DrawSparkle(15, 2 + (i % 2), 'Y');
            if (i % 2 == 0)
            {
                c.DrawLine(6, 12, 8, 10, 'G');
                c.DrawLine(23, 10, 25, 12, 'G');
            }
            fullFrames.Add(c.ToRows());
        }

        // Satisfied (30s polishing -> Serene golden zen glow + floating hearts!)
        var satisfiedFrames = new List<List<string>>(6);
        for (int i = 0; i < 6; i++)
        {
            var baseRows = DrawWoodenFish(0, i % 2, 4, false, -1, true, i % 3, false, false);
            var c = PixelCanvas32.FromRows(baseRows);
            int hY = 5 - (i % 3);
            c.DrawHeart(3, hY, 'K');
            c.DrawHeart(23, hY + 1, 'K');
            c.DrawSparkle(14 + (i % 3), 3, 'Y');
            c.DrawSparkle(7, 13 - (i % 2), 'G');
            satisfiedFrames.Add(c.ToRows());
        }

        return new GripPetDefinition
        {
            SchemaVersion = GripPetDefinition.CurrentSchemaVersion,
            Id = "wooden-fish",
            Name = "功德木鱼",
            NameEn = "Wooden Fish",
            Author = "SoonpySii",
            Description = "32×32 敲木鱼桌宠：点击敲击冒金色功德 +1、滚轮擦拭抛光、满 30 击功德圆满、抚摸 30 秒禅意满足",
            Mode = "pixel",
            Fps = 8.0,
            BouncePx = 0.8,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 32,
                Height = 32,
                Palette = palette,
                Frames = idleFrames,
                States = new Dictionary<string, List<List<string>>>
                {
                    [GripPetStateNames.Idle] = idleFrames,
                    [GripPetStateNames.React] = knockFrames,
                    [GripPetStateNames.Drag] = dragFrames,
                    [GripPetStateNames.Sleep] = sleepFrames,
                    [GripPetStateNames.Feed] = knockFrames,
                    [GripPetStateNames.Pet] = petFrames,
                    [GripPetStateNames.Hungry] = hungryFrames,
                    [GripPetStateNames.Full] = fullFrames,
                    [GripPetStateNames.Satisfied] = satisfiedFrames
                },
                StateFps = new Dictionary<string, double>
                {
                    [GripPetStateNames.Idle] = 4.5,
                    [GripPetStateNames.React] = 11.0,
                    [GripPetStateNames.Drag] = 9.0,
                    [GripPetStateNames.Sleep] = 1.0,
                    [GripPetStateNames.Feed] = 12.0,
                    [GripPetStateNames.Pet] = 8.0,
                    [GripPetStateNames.Hungry] = 1.0,
                    [GripPetStateNames.Full] = 7.5,
                    [GripPetStateNames.Satisfied] = 6.5
                }
            }
        };
    }

    private static GripPetDefinition CreateBuiltInPixelPet(
        string id,
        string name,
        string nameEn,
        string description,
        Dictionary<string, string> palette,
        double defaultFps,
        double bouncePx,
        List<List<string>> idleFrames,
        List<List<string>> reactFrames,
        List<List<string>> dragFrames,
        List<List<string>> sleepFrames,
        double idleFps,
        double reactFps,
        double dragFps)
    {
        // Merge reserved lowercase interactive-FX palette entries (guaranteed zero collision with uppercase sprite keys)
        var fullPalette = new Dictionary<string, string>(palette, StringComparer.Ordinal)
        {
            ["o"] = "#1E1B24", // FX crisp dark outline
            ["h"] = "#FF5C8A", // affectionate heart pink
            ["j"] = "#FF9EB8", // soft heart highlight / blush
            ["g"] = "#FDE047", // joyful gold sparkle
            ["w"] = "#FFFFFF", // bright specular shine
            ["q"] = "#38BDF8", // sad teardrop cyan / energy core
            ["u"] = "#64748B", // gloomy mood lines & bowl rim
            ["v"] = "#334155", // empty bowl shadow
            ["m"] = "#FFD4A8", // gentle petting hand warm peach
            ["f"] = ResolveTreatPrimaryColor(id),
            ["e"] = ResolveTreatAccentColor(id)
        };

        var feedFrames = BuildFeedFrames(id, idleFrames, reactFrames);
        var petFrames = BuildPettingFrames(idleFrames, reactFrames);
        var hungryFrames = BuildHungryFrames(idleFrames);
        var fullFrames = BuildFullFrames(id, idleFrames, reactFrames);
        var satisfiedFrames = BuildSatisfiedFrames(idleFrames, reactFrames);

        return new GripPetDefinition
        {
            SchemaVersion = GripPetDefinition.CurrentSchemaVersion,
            Id = id,
            Name = name,
            NameEn = nameEn,
            Author = "SoonpySii",
            Description = description,
            Mode = "pixel",
            Fps = defaultFps,
            BouncePx = bouncePx,
            IsBuiltIn = true,
            Pixel = new GripPetPixelData
            {
                Width = 32,
                Height = 32,
                Palette = fullPalette,
                Frames = idleFrames,
                States = new Dictionary<string, List<List<string>>>
                {
                    [GripPetStateNames.Idle] = idleFrames,
                    [GripPetStateNames.React] = reactFrames,
                    [GripPetStateNames.Drag] = dragFrames,
                    [GripPetStateNames.Sleep] = sleepFrames,
                    [GripPetStateNames.Feed] = feedFrames,
                    [GripPetStateNames.Pet] = petFrames,
                    [GripPetStateNames.Hungry] = hungryFrames,
                    [GripPetStateNames.Full] = fullFrames,
                    [GripPetStateNames.Satisfied] = satisfiedFrames
                },
                StateFps = new Dictionary<string, double>
                {
                    [GripPetStateNames.Idle] = idleFps,
                    [GripPetStateNames.React] = reactFps,
                    [GripPetStateNames.Drag] = dragFps,
                    [GripPetStateNames.Sleep] = 1.0,
                    [GripPetStateNames.Feed] = 9.5,
                    [GripPetStateNames.Pet] = 8.5,
                    [GripPetStateNames.Hungry] = 1.0,
                    [GripPetStateNames.Full] = 6.5,
                    [GripPetStateNames.Satisfied] = 6.0
                }
            }
        };
    }

    private static string ResolveTreatPrimaryColor(string id) => id switch
    {
        "pixel-cat" => "#38BDF8",      // tasty blue fish
        "pixel-luigi" => "#22C55E",    // 1-UP green mushroom
        "cyber-bot" => "#34D399",      // green energy battery
        "iron-hero" => "#22D3EE",      // glowing arc energy core
        "princess-zelda" => "#FF4D6D", // royal heart container
        "happy-slime" => "#FB923C",    // juicy citrus candy
        _ => "#EF4444"                 // red berry / mushroom / cherry
    };

    private static string ResolveTreatAccentColor(string id) => id switch
    {
        "pixel-mario" or "pixel-luigi" => "#FFF4E6", // mushroom spots & stem
        "pixel-cat" => "#BAE6FD",                    // fish belly highlight
        "cyber-bot" or "iron-hero" => "#FDE047",     // electric bolt accent
        "princess-zelda" => "#FACC15",               // golden rim
        _ => "#4ADE80"                               // fresh green leaf
    };

    private static List<List<string>> BuildFeedFrames(string id, List<List<string>> idleFrames, List<List<string>> reactFrames)
    {
        var frames = new List<List<string>>(6);
        for (int i = 0; i < 6; i++)
        {
            // Expectant -> munching -> joyful full bounce
            var baseFrame = i switch
            {
                0 => idleFrames[0],
                1 => idleFrames[Math.Min(5, idleFrames.Count - 1)],
                2 => idleFrames[Math.Min(2, idleFrames.Count - 1)],
                3 => reactFrames[Math.Min(1, reactFrames.Count - 1)],
                4 => reactFrames[Math.Min(2, reactFrames.Count - 1)],
                _ => reactFrames[Math.Min(4, reactFrames.Count - 1)]
            };

            int shiftY = i is 1 or 3 ? 1 : (i == 4 ? -1 : 0);
            var c = PixelCanvas32.FromRows(baseFrame, shiftX: 0, shiftY: shiftY);

            if (i == 0)
            {
                // Treat flying in from top-right
                DrawThemedTreat(c, id, 24, 9);
                c.DrawSparkle(28, 5, 'g');
            }
            else if (i == 1)
            {
                // Treat approaching mouth
                DrawThemedTreat(c, id, 21, 13);
            }
            else if (i == 2)
            {
                // Chomp! Crumb & happy sparkles around mouth
                DrawThemedTreat(c, id, 18, 16);
                c.Set(22, 13, 'g');
                c.Set(23, 18, 'f');
            }
            else if (i == 3)
            {
                // Yummy chew + rosy blush glow + floating crumbs
                c.FillRect(8, 15, 2, 1, 'j');
                c.FillRect(22, 15, 2, 1, 'j');
                c.DrawSparkle(5, 8, 'g');
                c.DrawSparkle(26, 9, 'g');
            }
            else if (i == 4)
            {
                // Full & delighted: heart + gold stars!
                c.DrawHeart(23, 3, 'h');
                c.Set(24, 4, 'j');
                c.DrawSparkle(4, 6, 'g');
                c.DrawSparkle(27, 12, 'g');
            }
            else
            {
                // Satisfied glowing finish
                c.DrawHeart(22, 2, 'h');
                c.Set(23, 3, 'j');
                c.DrawSparkle(6, 5, 'g');
            }

            frames.Add(c.ToRows());
        }
        return frames;
    }

    private static List<List<string>> BuildPettingFrames(List<List<string>> idleFrames, List<List<string>> reactFrames)
    {
        var frames = new List<List<string>>(6);
        for (int i = 0; i < 6; i++)
        {
            // Cozy happy squinting/cuddle sway while being gently petted by mouse wheel
            var baseFrame = i switch
            {
                0 => idleFrames[Math.Min(3, idleFrames.Count - 1)],
                1 => reactFrames[Math.Min(4, reactFrames.Count - 1)],
                2 => idleFrames[Math.Min(3, idleFrames.Count - 1)],
                3 => reactFrames[Math.Min(1, reactFrames.Count - 1)],
                4 => idleFrames[Math.Min(3, idleFrames.Count - 1)],
                _ => reactFrames[Math.Min(5, reactFrames.Count - 1)]
            };

            int shiftX = i is 1 or 4 ? 1 : (i is 2 or 5 ? -1 : 0);
            int shiftY = i % 2 == 0 ? 1 : 0; // gentle cozy squish downward
            var c = PixelCanvas32.FromRows(baseFrame, shiftX, shiftY);

            // Soft gentle petting hand/palm stroking across the top
            int handX = 12 + (i % 4 == 0 ? -2 : i % 4 == 1 ? 1 : i % 4 == 2 ? 3 : 0);
            int handY = 2 + (i % 2);
            c.FillRect(handX, handY, 6, 3, 'm');
            c.DrawLine(handX - 1, handY + 1, handX - 1, handY + 2, 'o');
            c.DrawLine(handX + 6, handY + 1, handX + 6, handY + 2, 'o');
            c.DrawLine(handX, handY - 1, handX + 5, handY - 1, 'o');
            c.DrawLine(handX, handY + 3, handX + 5, handY + 3, 'o');
            c.Set(handX + 1, handY, 'w');

            // Rising affectionate pink hearts on both sides
            int h1Y = 9 - (i % 3) * 2;
            int h2Y = 12 - ((i + 1) % 3) * 2;
            c.DrawHeart(2, h1Y, 'h');
            c.Set(3, h1Y + 1, 'j');
            c.DrawHeart(24, h2Y, 'h');
            c.Set(25, h2Y + 1, 'j');

            if (i % 2 == 1)
                c.DrawSparkle(5, 3, 'j');

            frames.Add(c.ToRows());
        }
        return frames;
    }

    private static List<List<string>> BuildHungryFrames(List<List<string>> idleFrames)
    {
        // Static sulky/hungry pose (shown after 30 minutes of no interaction, 0% CPU)
        var baseFrame = idleFrames[0];
        var c = PixelCanvas32.FromRows(baseFrame, shiftX: -1, shiftY: 2);

        // Gloomy vertical manga-style depression lines top-left
        c.DrawLine(3, 3, 3, 9, 'u');
        c.DrawLine(5, 2, 5, 8, 'u');
        c.DrawLine(7, 3, 7, 7, 'u');

        // Sad shiny blue teardrop near cheek/eye
        c.FillRect(9, 13, 2, 3, 'q');
        c.Set(9, 13, 'w');
        c.Set(10, 16, 'q');

        // Empty little food bowl bottom-right (visual cue to click & feed!)
        c.DrawLine(22, 26, 29, 26, 'o');
        c.FillRect(22, 27, 8, 2, 'u');
        c.FillRect(23, 29, 6, 1, 'v');
        c.DrawLine(21, 27, 21, 29, 'o');
        c.DrawLine(30, 27, 30, 29, 'o');
        c.DrawLine(22, 30, 29, 30, 'o');
        c.DrawLine(23, 27, 28, 27, 'w'); // empty inner rim glint

        // Tiny dizzy hunger grumble dot above bowl
        c.Set(26, 22, 'u');
        c.Set(25, 23, 'u');
        c.Set(27, 23, 'u');
        c.Set(26, 24, 'u');

        return new List<List<string>> { c.ToRows() };
    }

    private static List<List<string>> BuildFullFrames(string id, List<List<string>> idleFrames, List<List<string>> reactFrames)
    {
        // Triggered after 30 feeds: cozy full belly sway + rosy cheeks + brimming golden food bowl + rising golden stars & soft bubble!
        var frames = new List<List<string>>(6);
        for (int i = 0; i < 6; i++)
        {
            var baseFrame = i % 2 == 0
                ? reactFrames[Math.Min(4, reactFrames.Count - 1)]
                : idleFrames[Math.Min(3, idleFrames.Count - 1)];

            int shiftX = i is 1 or 4 ? 1 : (i is 2 or 5 ? -1 : 0);
            int shiftY = i % 2 == 0 ? 1 : 0; // relaxed full belly settle
            var c = PixelCanvas32.FromRows(baseFrame, shiftX, shiftY);

            // Warm rosy full cheeks
            c.FillRect(7, 16 + shiftY, 2, 1, 'j');
            c.FillRect(23, 16 + shiftY, 2, 1, 'j');

            // Brimming happy food bowl bottom-right (contrast to empty hungry bowl!)
            c.DrawLine(22, 26, 29, 26, 'o');
            c.FillRect(22, 27, 8, 2, 'g');
            c.FillRect(23, 29, 6, 1, 'e');
            c.DrawLine(21, 27, 21, 29, 'o');
            c.DrawLine(30, 27, 30, 29, 'o');
            c.DrawLine(22, 30, 29, 30, 'o');
            // Heaping treat mound inside bowl
            c.FillRect(24, 24, 4, 2, 'f');
            c.Set(25, 23, 'w');
            c.Set(27, 24, 'e');

            // Cozy floating golden satisfaction stars & warm burp bubble
            int starY = 6 - (i % 3) * 2;
            c.DrawSparkle(5, starY + 2, 'g');
            c.DrawSparkle(26, starY, 'g');
            if (i % 2 == 0)
            {
                c.DrawHeart(13, 2, 'h');
                c.Set(14, 3, 'j');
            }
            else
            {
                // Cute tiny full-belly bubble floating up-left
                c.FillEllipse(7, 10 - (i % 2), 2, 2, 'w');
                c.Set(7, 10 - (i % 2), 'j');
                c.DrawSparkle(16, 3, 'g');
            }

            frames.Add(c.ToRows());
        }
        return frames;
    }

    private static List<List<string>> BuildSatisfiedFrames(List<List<string>> idleFrames, List<List<string>> reactFrames)
    {
        // Triggered after 30s petting: blissful glowing cuddle sway + twin floating hearts + radiant stardust halo (holds 1 min & fades slowly)
        var frames = new List<List<string>>(6);
        for (int i = 0; i < 6; i++)
        {
            var baseFrame = i switch
            {
                0 or 3 => reactFrames[Math.Min(4, reactFrames.Count - 1)],
                1 or 4 => idleFrames[Math.Min(3, idleFrames.Count - 1)],
                _ => reactFrames[Math.Min(2, reactFrames.Count - 1)]
            };

            int shiftX = i is 0 or 1 ? 1 : (i is 3 or 4 ? -1 : 0);
            int shiftY = i % 2 == 0 ? 1 : 0;
            var c = PixelCanvas32.FromRows(baseFrame, shiftX, shiftY);

            // Warm blissful blush glow
            c.FillRect(7, 15 + shiftY, 2, 2, 'j');
            c.FillRect(23, 15 + shiftY, 2, 2, 'j');

            // Floating cascade of affectionate pink hearts + sparkle crown
            int hLeftY = 8 - (i % 3) * 2;
            int hRightY = 10 - ((i + 1) % 3) * 2;
            c.DrawHeart(2, hLeftY, 'h');
            c.Set(3, hLeftY + 1, 'j');
            c.DrawHeart(24, hRightY, 'h');
            c.Set(25, hRightY + 1, 'j');

            if (i % 2 == 0)
            {
                c.DrawHeart(13, 2, 'h');
                c.Set(14, 3, 'w');
                c.DrawSparkle(8, 3, 'g');
                c.DrawSparkle(23, 3, 'g');
            }
            else
            {
                c.DrawSparkle(15, 2, 'g');
                c.DrawSparkle(4, 15, 'j');
                c.DrawSparkle(27, 14, 'j');
            }

            frames.Add(c.ToRows());
        }
        return frames;
    }

    private static void DrawThemedTreat(PixelCanvas32 c, string id, int cx, int cy)
    {
        if (id is "pixel-mario" or "pixel-luigi")
        {
            // Classic pixel mushroom
            c.FillEllipse(cx, cy - 1, 3, 2, 'f');
            c.Set(cx - 1, cy - 2, 'w');
            c.Set(cx + 1, cy - 1, 'w');
            c.FillRect(cx - 2, cy + 1, 4, 2, 'e');
            c.DrawLine(cx - 2, cy - 3, cx + 2, cy - 3, 'o');
        }
        else if (id == "pixel-cat")
        {
            // Cute pixel fish treat
            c.FillEllipse(cx, cy, 3, 2, 'f');
            c.Set(cx - 1, cy, 'e');
            c.Set(cx + 1, cy - 1, 'o');
            c.FillTriangle(cx + 3, cy, cx + 5, cy - 2, cx + 5, cy + 2, 'f');
        }
        else if (id is "cyber-bot" or "iron-hero")
        {
            // Glowing energy cell / arc crystal
            c.FillRect(cx - 2, cy - 2, 5, 5, 'o');
            c.FillRect(cx - 1, cy - 1, 3, 3, 'f');
            c.Set(cx, cy, 'w');
            c.Set(cx, cy - 3, 'e');
        }
        else if (id == "princess-zelda")
        {
            // Royal Heart Container
            c.DrawHeart(cx - 2, cy - 2, 'f');
            c.Set(cx - 1, cy - 1, 'w');
            c.Set(cx, cy - 3, 'e');
        }
        else
        {
            // Sweet plump berry / apple with green leaf
            c.FillEllipse(cx, cy, 3, 3, 'f');
            c.Set(cx - 1, cy - 1, 'w');
            c.DrawLine(cx, cy - 3, cx + 2, cy - 4, 'e');
            c.Set(cx + 1, cy - 3, 'e');
        }
    }

    /// <summary>
    /// Precision 32x32 pixel-art rasterizer for clean, crisp built-in sprites.
    /// </summary>
    private sealed class PixelCanvas32
    {
        private const int Size = 32;
        private readonly char[,] _grid = new char[Size, Size];

        public PixelCanvas32()
        {
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                    _grid[y, x] = '.';
        }

        public static PixelCanvas32 FromRows(IReadOnlyList<string> rows, int shiftX = 0, int shiftY = 0)
        {
            var c = new PixelCanvas32();
            int maxY = Math.Min(Size, rows.Count);
            for (int y = 0; y < maxY; y++)
            {
                var row = rows[y];
                int maxX = Math.Min(Size, row.Length);
                for (int x = 0; x < maxX; x++)
                {
                    char ch = row[x];
                    if (ch != '.' && ch != ' ')
                        c.Set(x + shiftX, y + shiftY, ch);
                }
            }
            return c;
        }

        public void Set(int x, int y, char ch)
        {
            if (x >= 0 && x < Size && y >= 0 && y < Size)
                _grid[y, x] = ch;
        }

        public void FillRect(int x, int y, int w, int h, char ch)
        {
            for (int py = y; py < y + h; py++)
                for (int px = x; px < x + w; px++)
                    Set(px, py, ch);
        }

        public void FillEllipse(int cx, int cy, int rx, int ry, char ch)
        {
            if (rx <= 0 || ry <= 0) return;
            double rx2 = rx * rx;
            double ry2 = ry * ry;
            for (int y = cy - ry; y <= cy + ry; y++)
            {
                for (int x = cx - rx; x <= cx + rx; x++)
                {
                    double dx = x - cx;
                    double dy = y - cy;
                    if ((dx * dx) / rx2 + (dy * dy) / ry2 <= 1.05)
                        Set(x, y, ch);
                }
            }
        }

        public void FillTriangle(int x1, int y1, int x2, int y2, int x3, int y3, char ch)
        {
            int minX = Math.Max(0, Math.Min(x1, Math.Min(x2, x3)));
            int maxX = Math.Min(Size - 1, Math.Max(x1, Math.Max(x2, x3)));
            int minY = Math.Max(0, Math.Min(y1, Math.Min(y2, y3)));
            int maxY = Math.Min(Size - 1, Math.Max(y1, Math.Max(y2, y3)));

            static int Edge(int ax, int ay, int bx, int by, int px, int py) =>
                (px - ax) * (by - ay) - (py - ay) * (bx - ax);

            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    int e1 = Edge(x1, y1, x2, y2, x, y);
                    int e2 = Edge(x2, y2, x3, y3, x, y);
                    int e3 = Edge(x3, y3, x1, y1, x, y);
                    bool hasNeg = e1 < 0 || e2 < 0 || e3 < 0;
                    bool hasPos = e1 > 0 || e2 > 0 || e3 > 0;
                    if (!(hasNeg && hasPos))
                        Set(x, y, ch);
                }
            }
        }

        public void DrawLine(int x0, int y0, int x1, int y1, char ch)
        {
            int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
            int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
            int err = dx + dy;
            while (true)
            {
                Set(x0, y0, ch);
                if (x0 == x1 && y0 == y1) break;
                int e2 = 2 * err;
                if (e2 >= dy) { err += dy; x0 += sx; }
                if (e2 <= dx) { err += dx; y0 += sy; }
            }
        }

        public void DrawThickLine(int x0, int y0, int x1, int y1, char ch)
        {
            DrawLine(x0, y0, x1, y1, ch);
            DrawLine(x0 + 1, y0, x1 + 1, y1, ch);
            DrawLine(x0, y0 + 1, x1, y1 + 1, ch);
        }

        public void AddOutline(char outlineCh)
        {
            var copy = (char[,])_grid.Clone();
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    if (copy[y, x] != '.') continue;
                    bool neighborFilled =
                        (x > 0 && copy[y, x - 1] != '.') ||
                        (x < Size - 1 && copy[y, x + 1] != '.') ||
                        (y > 0 && copy[y - 1, x] != '.') ||
                        (y < Size - 1 && copy[y + 1, x] != '.');
                    if (neighborFilled)
                        _grid[y, x] = outlineCh;
                }
            }
        }

        public void DrawSparkle(int cx, int cy, char ch)
        {
            Set(cx, cy, ch);
            Set(cx - 1, cy, ch); Set(cx + 1, cy, ch);
            Set(cx, cy - 1, ch); Set(cx, cy + 1, ch);
        }

        public void DrawHeart(int x, int y, char ch)
        {
            Set(x + 1, y, ch); Set(x + 3, y, ch);
            FillRect(x, y + 1, 5, 1, ch);
            FillRect(x + 1, y + 2, 3, 1, ch);
            Set(x + 2, y + 3, ch);
        }

        public void DrawBolt(int x, int y, char ch)
        {
            Set(x + 1, y, ch);
            Set(x, y + 1, ch); Set(x + 1, y + 1, ch); Set(x + 2, y + 1, ch);
            Set(x + 1, y + 2, ch);
            Set(x, y + 3, ch);
        }

        public void DrawZzz(int x, int y, char ch)
        {
            DrawLine(x, y, x + 3, y, ch);
            Set(x + 2, y + 1, ch);
            Set(x + 1, y + 2, ch);
            DrawLine(x, y + 3, x + 3, y + 3, ch);
        }

        public void DrawSmallZ(int x, int y, char ch)
        {
            DrawLine(x, y, x + 2, y, ch);
            Set(x + 1, y + 1, ch);
            DrawLine(x, y + 2, x + 2, y + 2, ch);
        }

        public List<string> ToRows()
        {
            var rows = new List<string>(Size);
            var buf = new char[Size];
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                    buf[x] = _grid[y, x];
                rows.Add(new string(buf));
            }
            return rows;
        }
    }
}
