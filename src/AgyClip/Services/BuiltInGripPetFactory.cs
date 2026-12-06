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
            BuildHappySlimePet()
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
                Palette = palette,
                Frames = idleFrames,
                States = new Dictionary<string, List<List<string>>>
                {
                    [GripPetStateNames.Idle] = idleFrames,
                    [GripPetStateNames.React] = reactFrames,
                    [GripPetStateNames.Drag] = dragFrames,
                    [GripPetStateNames.Sleep] = sleepFrames
                },
                StateFps = new Dictionary<string, double>
                {
                    [GripPetStateNames.Idle] = idleFps,
                    [GripPetStateNames.React] = reactFps,
                    [GripPetStateNames.Drag] = dragFps,
                    [GripPetStateNames.Sleep] = 1.0
                }
            }
        };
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
