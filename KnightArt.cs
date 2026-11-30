using System.Drawing.Drawing2D;

namespace ScreenCheat;

/// <summary>
/// Draws one frame of the 暗骑士 pet, an original character: a chibi dark knight with silver hair,
/// small horns and violet-lit armour. She rests a greatsword on her shoulder, wrapped in a faint
/// violet aura, and every few seconds lifts it and cuts the air. Everything is in logical units
/// (Width × Height); the caller scales.
/// </summary>
internal static class KnightArt
{
    public const int Width = 170;
    public const int Height = 160;

    private static readonly Color Glow = Color.FromArgb(168, 92, 255);
    private static readonly Color GlowBright = Color.FromArgb(228, 200, 255);
    private static readonly Color GlowDeep = Color.FromArgb(104, 40, 178);
    private static readonly Color Flame = Color.FromArgb(132, 62, 224);
    private static readonly Color Armor = Color.FromArgb(42, 38, 54);
    private static readonly Color ArmorMid = Color.FromArgb(80, 74, 102);
    private static readonly Color ArmorLight = Color.FromArgb(152, 146, 180);
    private static readonly Color Cloth = Color.FromArgb(46, 24, 68);
    private static readonly Color CapeOuter = Color.FromArgb(26, 21, 34);
    private static readonly Color CapeLining = Color.FromArgb(88, 38, 136);
    private static readonly Color Hair = Color.FromArgb(236, 238, 246);
    private static readonly Color HairShade = Color.FromArgb(180, 185, 209);
    private static readonly Color Skin = Color.FromArgb(249, 234, 228);
    private static readonly Color Ink = Color.FromArgb(36, 22, 52);

    // The sword hand and the blade's angle (degrees: 0 points right, -90 up) at the poses the cut passes through.
    private static readonly PointF RestHand = new(80, 101), RaisedHand = new(93, 80), StruckHand = new(99, 101);
    private const float RestAngle = -60, RaisedAngle = -86, StruckAngle = 34;

    /// <summary>Seconds per loop: a long idle, then one cut.</summary>
    private const float Loop = 10f;

    /// <summary>The first cut comes this long after the pet appears, rather than a full idle later.</summary>
    private const float FirstCut = 3.5f;

    /// <param name="Hand">Where the sword hand is.</param>
    /// <param name="Angle">Which way the blade points from the hand.</param>
    /// <param name="Trail">Opacity of the cut's trail, 0 when there is none.</param>
    /// <param name="Power">How strongly the aura, eyes and blade glow, 0 at rest to 1 at the cut.</param>
    private readonly record struct Pose(PointF Hand, float Angle, float Trail, float Power);

    public static void Draw(Graphics g, float t)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        float bob = MathF.Sin(t * 2.1f) * 1.1f; // breathing: the upper body rises and falls
        Pose pose = PoseAt(t, bob);

        DrawHalo(g, t, pose.Power);
        DrawShadow(g);
        DrawRuneCircle(g, t, pose.Power);
        DrawFlames(g, t, pose.Power);

        GraphicsState state = g.Save();
        g.TranslateTransform(0, bob);
        DrawCape(g, t);
        DrawBackHair(g, t);
        g.Restore(state);

        DrawLegs(g);
        DrawSkirt(g);

        state = g.Save();
        g.TranslateTransform(0, bob);
        DrawTorso(g, t, pose.Power);
        DrawArm(g, new PointF(41, 87), new PointF(37, 111));
        g.Restore(state);

        DrawArm(g, new PointF(87, 87 + bob), pose.Hand);

        state = g.Save();
        g.TranslateTransform(0, bob);
        DrawPauldron(g, 42, -1);
        DrawPauldron(g, 86, 1);
        DrawGauntlet(g, new PointF(37, 112));
        DrawHead(g, t, pose.Power);
        g.Restore(state);

        DrawTrail(g, pose);
        DrawSword(g, pose, t);
        DrawGauntlet(g, pose.Hand);
        DrawEmbers(g, t, pose.Power);
    }

    private static Pose PoseAt(float t, float bob)
    {
        float c = (t + 6.6f - FirstCut) % Loop; // 6.6 is where the loop's cut begins
        var rest = new PointF(RestHand.X, RestHand.Y + bob);
        if (c < 6.6f)
            return new(rest, RestAngle, 0, 0);
        if (c < 7.25f) // lift the sword off the shoulder, up beside the head
        {
            float k = Smooth((c - 6.6f) / 0.65f);
            return new(Lerp(rest, RaisedHand, k), Lerp(RestAngle, RaisedAngle, k), 0, 0.7f * k);
        }
        if (c < 7.45f) // a beat of stillness before the cut
            return new(RaisedHand, RaisedAngle, 0, 0.7f + 0.3f * (c - 7.25f) / 0.2f);
        if (c < 7.62f) // the cut, speeding up through the arc
        {
            float k = (c - 7.45f) / 0.17f;
            k *= k;
            return new(Lerp(RaisedHand, StruckHand, k), Lerp(RaisedAngle, StruckAngle, k), 1, 1);
        }
        if (c < 8.4f) // follow-through: hold while the trail fades
        {
            float fade = 1 - (c - 7.62f) / 0.78f;
            return new(StruckHand, StruckAngle, fade * fade, fade);
        }
        if (c < 9.2f) // back onto the shoulder
        {
            float k = Smooth((c - 8.4f) / 0.8f);
            return new(Lerp(StruckHand, rest, k), Lerp(StruckAngle, RestAngle, k), 0, 0);
        }
        return new(rest, RestAngle, 0, 0);
    }

    /// <summary>A soft violet glow behind her, brighter around the cut.</summary>
    private static void DrawHalo(Graphics g, float t, float power)
    {
        using var path = new GraphicsPath();
        path.AddEllipse(8, 24, 112, 130);
        int alpha = Math.Clamp((int)(44 + 12 * MathF.Sin(t * 1.6f) + 46 * power), 0, 255);
        using var brush = new PathGradientBrush(path)
        {
            CenterPoint = new PointF(64, 102),
            CenterColor = Color.FromArgb(alpha, Glow),
            SurroundColors = [Color.FromArgb(0, Glow)],
        };
        g.FillPath(brush, path);
    }

    private static void DrawShadow(Graphics g)
    {
        using var brush = new SolidBrush(Color.FromArgb(70, 0, 0, 0));
        g.FillEllipse(brush, 28, 140, 74, 10);
    }

    /// <summary>A thin ring on the ground with marks turning slowly around it.</summary>
    private static void DrawRuneCircle(Graphics g, float t, float power)
    {
        const float Cx = 64, Cy = 145, Rx = 46, Ry = 7.5f;
        int alpha = Math.Clamp((int)(70 + 25 * MathF.Sin(t * 2.4f) + 110 * power), 0, 255);
        using (var ring = new Pen(Color.FromArgb(alpha, Glow), 1f))
            g.DrawEllipse(ring, Cx - Rx, Cy - Ry, Rx * 2, Ry * 2);
        using (var inner = new Pen(Color.FromArgb(alpha / 2, Glow), 0.7f))
            g.DrawEllipse(inner, Cx - Rx + 7, Cy - Ry + 2, (Rx - 7) * 2, (Ry - 2) * 2);
        using var mark = new Pen(Color.FromArgb(alpha, GlowBright), 1f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        for (int i = 0; i < 12; i++)
        {
            float a = (i * 30 + t * 18) * MathF.PI / 180;
            float x = Cx + (Rx - 3.5f) * MathF.Cos(a), y = Cy + (Ry - 1) * MathF.Sin(a);
            g.DrawLine(mark, x - 1.4f, y, x + 1.4f, y);
        }
    }

    /// <summary>Dark violet flames licking up behind her.</summary>
    private static void DrawFlames(Graphics g, float t, float power)
    {
        const int Count = 16;
        const float Period = 1.9f;
        for (int i = 0; i < Count; i++)
        {
            float local = t + i * Period / Count;
            float p = local % Period / Period;
            float seed = Hash(i, (int)(local / Period));
            float x = 22 + seed * 84 + MathF.Sin(p * 5f + i) * 3f;
            float y = 146 - p * (40 + 18 * seed + 26 * power);
            float size = (9 + 7 * seed) * (1 - 0.65f * p);
            int alpha = Math.Clamp((int)((80 + 90 * power) * MathF.Sin(p * MathF.PI)), 0, 255);
            using var brush = new SolidBrush(Color.FromArgb(alpha, Flame));
            FillFlame(g, brush, x, y, size / 2, size * 1.9f, MathF.Sin(t * 4f + i) * 2f);
        }
    }

    /// <summary>A flame tongue: round at the bottom (centred on x, y), pointed at the top, the tip leaning sideways.</summary>
    private static void FillFlame(Graphics g, Brush brush, float x, float y, float r, float height, float lean)
    {
        using var path = new GraphicsPath();
        path.AddArc(x - r, y - r, 2 * r, 2 * r, 0, 180);
        path.AddBezier(x - r, y, x - r, y - height * 0.45f, x + lean - r * 0.2f, y - height * 0.7f, x + lean, y - height);
        path.AddBezier(x + lean, y - height, x + lean + r * 0.2f, y - height * 0.7f, x + r, y - height * 0.45f, x + r, y);
        path.CloseFigure();
        g.FillPath(brush, path);
    }

    /// <summary>A cape from the shoulders, violet lining showing along its ragged, swaying hem.</summary>
    private static void DrawCape(Graphics g, float t)
    {
        PointF[] Outline(float drop)
        {
            var points = new List<PointF> { new(46, 79), new(82, 79), new(100, 96), new(110, 126) };
            const int Teeth = 9;
            for (int i = 0; i <= Teeth; i++)
            {
                float u = i / (float)Teeth;
                float sway = MathF.Sin(t * 1.8f + u * 3f) * 2.2f;
                float y = 139 + drop + (i % 2 == 0 ? 3 : -4) + MathF.Sin(t * 2.3f + i) * 1.1f;
                points.Add(new PointF(112 - u * 96 + sway, y));
            }
            points.Add(new PointF(18, 126));
            points.Add(new PointF(28, 96));
            return [.. points];
        }

        using (var lining = new SolidBrush(CapeLining))
            g.FillPolygon(lining, Outline(3.5f));
        using var outer = new LinearGradientBrush(new RectangleF(16, 78, 98, 70), Color.FromArgb(52, 44, 66), CapeOuter, LinearGradientMode.Vertical);
        g.FillPolygon(outer, Outline(0));
    }

    /// <summary>Long hair falling behind her shoulders, swaying a little.</summary>
    private static void DrawBackHair(Graphics g, float t)
    {
        float sway = MathF.Sin(t * 1.5f) * 1.6f;
        PointF[] points =
        [
            new(38, 42), new(33, 70), new(32 + sway * 0.5f, 94),
            new(33 + sway, 114), new(40 + sway, 108), new(46 + sway, 117), new(53 + sway, 110),
            new(64 + sway, 118), new(75 + sway, 110), new(82 + sway, 117), new(88 + sway, 108), new(95 + sway, 114),
            new(96 + sway * 0.5f, 94), new(95, 70), new(90, 42),
        ];
        using var brush = new LinearGradientBrush(new RectangleF(30, 40, 70, 80), HairShade, Color.FromArgb(150, 156, 184), LinearGradientMode.Vertical);
        g.FillPolygon(brush, points);
    }

    private static void DrawLegs(Graphics g)
    {
        using (var leg = new LinearGradientBrush(new RectangleF(52, 122, 26, 22), ArmorMid, Armor, LinearGradientMode.Horizontal))
        {
            g.FillRectangle(leg, 54, 122, 8.5f, 20);
            g.FillRectangle(leg, 66.5f, 122, 8.5f, 20);
        }
        using (var knee = new SolidBrush(ArmorMid))
        {
            g.FillEllipse(knee, 53, 127, 10.5f, 6.5f);
            g.FillEllipse(knee, 65.5f, 127, 10.5f, 6.5f);
        }
        using (var boot = new SolidBrush(Armor))
        {
            g.FillEllipse(boot, 47.5f, 138.5f, 15.5f, 9);
            g.FillEllipse(boot, 66, 138.5f, 15.5f, 9);
        }
        using var shine = new Pen(Color.FromArgb(120, ArmorLight), 1f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(shine, 51, 141, 57, 140);
        g.DrawLine(shine, 72, 140, 78, 141);
    }

    /// <summary>Cloth skirt under two armour plates, with glowing trim.</summary>
    private static void DrawSkirt(Graphics g)
    {
        using (var cloth = new SolidBrush(Cloth))
            g.FillPolygon(cloth, [new PointF(47, 104), new PointF(81, 104), new PointF(93, 130), new PointF(35, 130)]);

        PointF[] left = [new(46, 104), new(63, 104), new(60, 127), new(36, 125)];
        PointF[] right = [new(65, 104), new(82, 104), new(92, 125), new(68, 127)];
        using var plate = new LinearGradientBrush(new RectangleF(34, 103, 60, 26), ArmorMid, Armor, LinearGradientMode.Vertical);
        using var trim = new Pen(Color.FromArgb(210, Glow), 1.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        foreach (PointF[] p in new[] { left, right })
        {
            g.FillPolygon(plate, p);
            g.DrawLine(trim, p[3], p[2]);
        }
    }

    private static void DrawTorso(Graphics g, float t, float power)
    {
        using (var neck = new SolidBrush(Armor))
            g.FillRectangle(neck, 57, 71, 14, 9);

        PointF[] plate = [new(49, 77), new(79, 77), new(85, 92), new(80, 108), new(48, 108), new(43, 92)];
        using (var brush = new LinearGradientBrush(new RectangleF(42, 76, 44, 33), ArmorMid, Armor, LinearGradientMode.Vertical))
            g.FillPolygon(brush, plate);
        using (var ridge = new Pen(Color.FromArgb(90, ArmorLight), 1f))
            g.DrawLine(ridge, 64, 86, 64, 104);
        using (var trim = new Pen(Color.FromArgb(220, Glow), 1.3f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLines(trim, [new PointF(50, 78), new PointF(64, 87), new PointF(78, 78)]);

        using (var belt = new SolidBrush(Color.FromArgb(30, 26, 40)))
            g.FillRectangle(belt, 46, 103, 36, 5);

        // A gem on the chest that pulses with the aura.
        float pulse = 0.5f + 0.5f * MathF.Sin(t * 3f);
        int glowAlpha = Math.Clamp((int)(60 + 50 * pulse + 120 * power), 0, 255);
        using (var halo = new SolidBrush(Color.FromArgb(glowAlpha, Glow)))
            g.FillEllipse(halo, 58, 89, 12, 12);
        using (var gem = new SolidBrush(Lerp(Glow, GlowBright, 0.3f * pulse + 0.7f * power)))
            g.FillPolygon(gem, [new PointF(64, 91), new PointF(67.5f, 95), new PointF(64, 99), new PointF(60.5f, 95)]);
    }

    private static void DrawArm(Graphics g, PointF from, PointF to)
    {
        using (var arm = new Pen(Armor, 8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(arm, from, to);
        using var shine = new Pen(Color.FromArgb(80, ArmorLight), 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(shine, from.X - 1.8f, from.Y, to.X - 1.8f, to.Y);
    }

    private static void DrawGauntlet(Graphics g, PointF at)
    {
        var fist = new RectangleF(at.X - 5, at.Y - 4.5f, 10, 9);
        using (var hand = new SolidBrush(ArmorMid))
            g.FillEllipse(hand, fist);
        using (var edge = new Pen(Armor, 1f))
            g.DrawEllipse(edge, fist);
        using var shine = new SolidBrush(Color.FromArgb(150, ArmorLight));
        g.FillEllipse(shine, at.X - 3.4f, at.Y - 3.2f, 3.6f, 2.6f);
    }

    /// <summary>A layered shoulder plate with a swept-back spike; <paramref name="side"/> is -1 for the left one.</summary>
    private static void DrawPauldron(Graphics g, float cx, float side)
    {
        using (var spike = new SolidBrush(Armor))
            g.FillPolygon(spike, [new PointF(cx + side * 2, 78), new PointF(cx + side * 15, 63), new PointF(cx + side * 11, 81)]);
        using (var lower = new SolidBrush(Armor))
            g.FillEllipse(lower, cx - 10.5f, 82, 21, 11);
        using (var plate = new LinearGradientBrush(new RectangleF(cx - 12, 74, 24, 17), ArmorLight, Armor, LinearGradientMode.Vertical))
            g.FillEllipse(plate, cx - 12, 74, 24, 16);
        using var trim = new Pen(Color.FromArgb(210, Glow), 1.1f);
        g.DrawArc(trim, cx - 12, 74, 24, 16, 25, 130);
    }

    private static void DrawHead(Graphics g, float t, float power)
    {
        using (var face = new SolidBrush(Skin))
            g.FillEllipse(face, 39, 25, 50, 50);
        DrawEyes(g, t, power);
        using (var mouth = new Pen(Color.FromArgb(160, 120, 86, 96), 1.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(mouth, 61.5f, 68.6f, 66.5f, 68.2f);

        DrawHorn(g, false);
        DrawHorn(g, true);
        DrawFringe(g);
        DrawSideLock(g, t, false);
        DrawSideLock(g, t, true);
        DrawCirclet(g, t, power);
    }

    /// <summary>Violet eyes under heavy lids that slope down towards the nose, for a stern look.</summary>
    private static void DrawEyes(Graphics g, float t, float power)
    {
        bool blink = t % 3.7f < 0.13f;
        using var lash = new Pen(Ink, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        foreach (float side in new[] { -1f, 1f })
        {
            float cx = 64 + side * 9.5f;
            if (blink)
            {
                g.DrawLine(lash, cx - 5, 57.5f, cx + 5, 57.5f);
                continue;
            }

            int glowAlpha = Math.Clamp((int)(40 + 130 * power), 0, 255);
            using (var glow = new SolidBrush(Color.FromArgb(glowAlpha, Glow)))
                g.FillEllipse(glow, cx - 7.5f, 50, 15, 15);
            var iris = new RectangleF(cx - 4.6f, 51.5f, 9.2f, 11f);
            using (var brush = new LinearGradientBrush(RectangleF.Inflate(iris, 0, 1), Lerp(Glow, GlowBright, power), GlowDeep, LinearGradientMode.Vertical))
                g.FillEllipse(brush, iris);
            using (var pupil = new SolidBrush(Ink))
                g.FillEllipse(pupil, cx - 1.3f, 54.5f, 2.6f, 6.2f);
            using (var shine = new SolidBrush(Color.FromArgb(235, 255, 255, 255)))
                g.FillEllipse(shine, cx - side * 1.6f - 1.3f, 53.6f, 2.6f, 2.6f);

            // Hide the top of the iris above the lid, then draw the lid itself.
            var outer = new PointF(cx + side * 5.8f, 51.2f);
            var inner = new PointF(cx - side * 5.2f, 53.4f);
            using (var skin = new SolidBrush(Skin))
                g.FillPolygon(skin, [new PointF(outer.X, 46), new PointF(inner.X, 46), inner, outer]);
            g.DrawLine(lash, outer, inner);
            using var flick = new Pen(Ink, 1.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(flick, outer, new PointF(outer.X + side * 1.8f, outer.Y - 1.4f));
        }
    }

    /// <summary>A small dark horn curving up and out from the hair; <paramref name="right"/> mirrors it.</summary>
    private static void DrawHorn(Graphics g, bool right)
    {
        PointF P(float x, float y) => new(right ? 128 - x : x, y);
        using var path = new GraphicsPath();
        path.AddBezier(P(54, 32), P(52, 23), P(47, 15), P(41, 10));
        path.AddBezier(P(41, 10), P(43, 18), P(44, 26), P(46, 34));
        path.CloseFigure();
        using (var brush = new LinearGradientBrush(new RectangleF(38, 8, 18, 28), ArmorMid, Ink, LinearGradientMode.Vertical))
            g.FillPath(brush, path);
        using var shine = new Pen(Color.FromArgb(110, ArmorLight), 0.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawBezier(shine, P(51, 30), P(49.5f, 24), P(46, 18), P(42.5f, 12.5f));
    }

    /// <summary>Hair over the top of the head, ending in pointed bangs across the forehead.</summary>
    private static void DrawFringe(Graphics g)
    {
        using var path = new GraphicsPath();
        path.AddArc(35, 19, 58, 54, 180, 180);
        path.AddLines(
        [
            new PointF(93, 46), new PointF(92, 59),
            new PointF(87.5f, 48), new PointF(84.5f, 54), new PointF(80.5f, 45), new PointF(76.5f, 52.5f),
            new PointF(72.5f, 44), new PointF(68.5f, 50.5f), new PointF(64, 43), new PointF(59.5f, 50.5f),
            new PointF(55.5f, 44), new PointF(51.5f, 52.5f), new PointF(47.5f, 45), new PointF(43.5f, 54),
            new PointF(40.5f, 48), new PointF(36, 59), new PointF(35, 46),
        ]);
        path.CloseFigure();
        using (var brush = new LinearGradientBrush(new RectangleF(34, 18, 60, 42), Hair, HairShade, LinearGradientMode.Vertical))
            g.FillPath(brush, path);

        // Strand lines and a sheen across the crown.
        using (var strand = new Pen(Color.FromArgb(120, 150, 156, 184), 0.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawBezier(strand, 64, 26, 61, 33, 58, 40, 55.5f, 44);
            g.DrawBezier(strand, 64, 26, 67, 33, 70, 40, 72.5f, 44);
            g.DrawBezier(strand, 52, 30, 48, 36, 45, 42, 43.5f, 50);
            g.DrawBezier(strand, 76, 30, 80, 36, 83, 42, 84.5f, 50);
        }
        using var sheen = new Pen(Color.FromArgb(170, 255, 255, 255), 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(sheen, 44, 25, 40, 26, 205, 45);
        g.DrawArc(sheen, 44, 25, 40, 26, 290, 45);
    }

    /// <summary>A long lock framing the face, down past the chin; <paramref name="right"/> mirrors it.</summary>
    private static void DrawSideLock(Graphics g, float t, bool right)
    {
        float sway = MathF.Sin(t * 1.5f + (right ? 0.8f : 0)) * 0.9f;
        PointF P(float x, float y) => new(right ? 128 - x : x, y);
        PointF[] points = [P(35.5f, 46), P(43.5f, 51), P(44, 63), P(42.5f + sway, 75), P(39 + sway, 85), P(36.5f + sway, 75), P(34, 61)];
        using (var brush = new LinearGradientBrush(new RectangleF(32, 45, 14, 41), Hair, HairShade, LinearGradientMode.Vertical))
            g.FillPolygon(brush, points);
        using var strand = new Pen(Color.FromArgb(110, 150, 156, 184), 0.7f);
        g.DrawLine(strand, P(39.5f, 52), P(39.5f + sway, 78));
    }

    /// <summary>A dark band across the head with a violet gem.</summary>
    private static void DrawCirclet(Graphics g, float t, float power)
    {
        using (var band = new Pen(Armor, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(band, 40, 31, 48, 20, 200, 140);
        float pulse = 0.5f + 0.5f * MathF.Sin(t * 3f + 1f);
        using (var halo = new SolidBrush(Color.FromArgb(Math.Clamp((int)(50 + 60 * pulse + 120 * power), 0, 255), Glow)))
            g.FillEllipse(halo, 59.5f, 26.5f, 9, 9);
        using var gem = new SolidBrush(Lerp(Glow, GlowBright, 0.4f * pulse + 0.6f * power));
        g.FillPolygon(gem, [new PointF(64, 28), new PointF(66.3f, 31), new PointF(64, 34), new PointF(61.7f, 31)]);
    }

    /// <summary>The crescent left in the air by the cut, around the sword hand.</summary>
    private static void DrawTrail(Graphics g, Pose pose)
    {
        float sweep = pose.Angle - RaisedAngle;
        if (pose.Trail <= 0.01f || sweep < 3)
            return;

        // Layers that start further along the arc and stack up, so the trail fades out towards its tail.
        foreach ((float from, int alpha) in new[] { (0f, 36), (0.2f, 30), (0.4f, 30), (0.6f, 32), (0.8f, 34) })
        {
            using var fill = new SolidBrush(Color.FromArgb((int)(alpha * pose.Trail), Glow));
            g.FillPolygon(fill, TrailBand(pose.Hand, sweep, from));
        }
        PointF[] edge = TrailBand(pose.Hand, sweep, 0.3f)[..(TrailSteps + 1)];
        using var pen = new Pen(Color.FromArgb((int)(235 * pose.Trail), GlowBright), 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLines(pen, edge);
    }

    private const int TrailSteps = 16;

    /// <summary>
    /// The trail from fraction <paramref name="from"/> of the sweep to the blade: the outer edge
    /// (the first TrailSteps + 1 points), then back along the inner edge. Thin at the tail, widest at the blade.
    /// </summary>
    private static PointF[] TrailBand(PointF hand, float sweep, float from)
    {
        const float Outer = 63, Thickness = 16;
        var points = new PointF[(TrailSteps + 1) * 2];
        for (int i = 0; i <= TrailSteps; i++)
        {
            float u = from + (1 - from) * i / TrailSteps;
            float a = (RaisedAngle + sweep * u) * MathF.PI / 180;
            float inner = Outer - Thickness * MathF.Pow(u, 0.7f);
            points[i] = new PointF(hand.X + Outer * MathF.Cos(a), hand.Y + Outer * MathF.Sin(a));
            points[points.Length - 1 - i] = new PointF(hand.X + inner * MathF.Cos(a), hand.Y + inner * MathF.Sin(a));
        }
        return points;
    }

    /// <summary>The greatsword, drawn along the pose's angle from the hand: blade, guard, grip, pommel.</summary>
    private static void DrawSword(Graphics g, Pose pose, float t)
    {
        GraphicsState state = g.Save();
        g.TranslateTransform(pose.Hand.X, pose.Hand.Y);
        g.RotateTransform(pose.Angle);

        PointF[] blade = [new(7, -4.6f), new(50, -4.6f), new(61, 0), new(50, 4.6f), new(7, 4.6f)];
        using (var aura = new Pen(Color.FromArgb(Math.Clamp((int)(55 + 110 * pose.Power), 0, 255), Glow), 4.5f) { LineJoin = LineJoin.Round })
            g.DrawPolygon(aura, blade);
        using (var steel = new LinearGradientBrush(new RectangleF(0, -5, 62, 10), Color.FromArgb(78, 72, 98), Color.FromArgb(26, 22, 34), LinearGradientMode.Vertical))
            g.FillPolygon(steel, blade);
        using (var edge = new Pen(Color.FromArgb(180, ArmorLight), 0.8f) { LineJoin = LineJoin.Round })
            g.DrawLines(edge, [new PointF(7, -4.1f), new PointF(50, -4.1f), new PointF(60, 0)]);

        // A glowing groove down the blade, crossed by rune marks.
        int pulse = (int)(170 + 60 * MathF.Sin(t * 3.1f) + 60 * pose.Power);
        using (var groove = new Pen(Color.FromArgb(Math.Clamp(pulse, 0, 255), Glow), 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(groove, 11, 0, 46, 0);
        using (var rune = new Pen(Color.FromArgb(Math.Clamp(pulse - 20, 0, 255), GlowBright), 0.8f))
        {
            for (int i = 0; i < 5; i++)
                g.DrawLine(rune, 14 + i * 7.5f, -1.8f, 16 + i * 7.5f, 1.8f);
        }

        // Guard with forward-swept tips and a gem.
        PointF[] guard = [new(2.5f, -12.5f), new(8.5f, -9.5f), new(8.5f, 9.5f), new(2.5f, 12.5f), new(5, 0)];
        using (var brush = new SolidBrush(Armor))
            g.FillPolygon(brush, guard);
        using (var shine = new Pen(Color.FromArgb(140, ArmorLight), 0.8f))
            g.DrawLine(shine, 8.5f, -9.5f, 8.5f, 9.5f);
        using (var gem = new SolidBrush(Lerp(Glow, GlowBright, pose.Power)))
            g.FillEllipse(gem, 4.2f, -2.2f, 4.4f, 4.4f);

        // Wrapped grip and pommel.
        using (var grip = new SolidBrush(Color.FromArgb(58, 34, 80)))
            g.FillRectangle(grip, -12, -2.3f, 15, 4.6f);
        using (var wrap = new Pen(Color.FromArgb(120, 20, 12, 30), 0.8f))
        {
            for (float x = -10; x < 3; x += 3)
                g.DrawLine(wrap, x, -2.3f, x + 1.5f, 2.3f);
        }
        using (var pommel = new SolidBrush(Armor))
            g.FillEllipse(pommel, -17.5f, -3.6f, 7.2f, 7.2f);
        using (var stone = new SolidBrush(Glow))
            g.FillEllipse(stone, -15.4f, -1.5f, 3, 3);

        g.Restore(state);
    }

    /// <summary>Small sparks drifting up on either side of her (never across her face), brighter during the cut.</summary>
    private static void DrawEmbers(Graphics g, float t, float power)
    {
        const int Count = 9;
        const float Period = 3.4f;
        for (int i = 0; i < Count; i++)
        {
            float local = t + i * Period / Count;
            float p = local % Period / Period;
            float seed = Hash(i + 40, (int)(local / Period));
            float x = (seed < 0.4f ? 20 + seed * 40 : 88 + (seed - 0.4f) * 60) + MathF.Sin(p * 6f + i * 1.7f) * 3f;
            float y = 140 - p * (90 + 20 * seed);
            float size = 1.5f + 1.3f * seed;
            int alpha = Math.Clamp((int)((150 + 100 * power) * MathF.Sin(p * MathF.PI)), 0, 255);
            using var brush = new SolidBrush(Color.FromArgb(alpha, GlowBright));
            g.FillPolygon(brush, [new PointF(x, y - size), new PointF(x + size * 0.6f, y), new PointF(x, y + size), new PointF(x - size * 0.6f, y)]);
        }
    }

    private static float Smooth(float x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    private static float Lerp(float a, float b, float k) => a + (b - a) * k;

    private static PointF Lerp(PointF a, PointF b, float k) => new(Lerp(a.X, b.X, k), Lerp(a.Y, b.Y, k));

    private static Color Lerp(Color a, Color b, float k)
    {
        k = Math.Clamp(k, 0, 1);
        return Color.FromArgb((int)Lerp(a.R, b.R, k), (int)Lerp(a.G, b.G, k), (int)Lerp(a.B, b.B, k));
    }

    /// <summary>A repeatable pseudo-random number in [0, 1] for particle <paramref name="i"/> in round <paramref name="round"/>.</summary>
    private static float Hash(int i, int round)
    {
        uint h = (uint)(i * 73856093) ^ (uint)(round * 19349663);
        h ^= h >> 13;
        h *= 0x5bd1e995;
        h ^= h >> 15;
        return (h & 0xFFFF) / 65535f;
    }
}
