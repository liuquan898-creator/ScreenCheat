using System.Drawing.Drawing2D;

namespace ScreenCheat;

/// <summary>
/// Draws one frame of the 小和尚 pet, an original character: a chibi monk sitting on a straw
/// cushion with his eyes closed, one hand raised in prayer, knocking a wooden fish with the
/// other. Every knock sends a "功德+1" drifting up, and now and then he opens one eye to check
/// on it. Everything is in logical units (Width × Height); the caller scales.
/// </summary>
internal static class MonkArt
{
    public const int Width = 168;
    public const int Height = 150;

    private static readonly Color Skin = Color.FromArgb(253, 228, 203);
    private static readonly Color SkinShade = Color.FromArgb(240, 200, 170);
    private static readonly Color Ink = Color.FromArgb(86, 52, 36);
    private static readonly Color Robe = Color.FromArgb(240, 156, 52);
    private static readonly Color RobeShade = Color.FromArgb(212, 116, 32);
    private static readonly Color RobeDeep = Color.FromArgb(170, 82, 24);
    private static readonly Color Sash = Color.FromArgb(168, 62, 42);
    private static readonly Color Gold = Color.FromArgb(255, 214, 96);
    private static readonly Color Collar = Color.FromArgb(250, 244, 232);
    private static readonly Color Bead = Color.FromArgb(98, 56, 38);
    private static readonly Color Straw = Color.FromArgb(222, 190, 122);
    private static readonly Color StrawShade = Color.FromArgb(176, 138, 76);
    private static readonly Color Lacquer = Color.FromArgb(204, 74, 46);
    private static readonly Color LacquerDark = Color.FromArgb(118, 34, 26);
    private static readonly Color Stick = Color.FromArgb(150, 100, 60);
    private static readonly Color MalletHead = Color.FromArgb(222, 180, 120);

    private static readonly Font MeritFont = new("Microsoft YaHei", 11f, FontStyle.Bold, GraphicsUnit.Pixel);
    private static readonly StringFormat Centered = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

    /// <summary>Seconds from one knock to the next.</summary>
    private const float Beat = 1.2f;

    /// <summary>How far into a beat the pet starts, so it appears with the mallet on its way up and knocks soon after.</summary>
    private const float Lead = 0.55f * Beat;

    /// <summary>He peeks once every this many knocks.</summary>
    private const int PeekEvery = 8;

    // The mallet's angle (degrees: 0 points right, -90 up) where it lands and at the top of the lift.
    private const float StruckAngle = -11, RaisedAngle = -64;

    /// <summary>Where the mallet lands on the wooden fish.</summary>
    private static readonly PointF Impact = new(121, 101);

    public static void Draw(Graphics g, float t)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;

        float since = (t + Lead) % Beat;            // seconds since the mallet last landed
        bool knocked = t - since >= 0;               // false until the first knock after appearing
        float hit = knocked ? MathF.Exp(-since * 9f) : 0; // 1 at the knock, dying away after it
        float bob = MathF.Sin(t * 1.9f) * 0.8f;      // breathing
        float nod = 1.8f * hit;                      // the head dips with each knock

        float angle = MalletAngle(since / Beat);
        float raised = (angle - StruckAngle) / (RaisedAngle - StruckAngle);
        var hand = new PointF(97 - raised, 105 - 4 * raised);

        DrawHalo(g, bob + nod, hit);
        DrawShadows(g);
        DrawStrawCushion(g);
        DrawWoodenFish(g, knocked ? since : 10);

        DrawRobe(g, bob);
        DrawSash(g, bob);
        DrawCollar(g, bob);
        DrawBeads(g, bob);
        DrawPrayingHand(g, bob);

        GraphicsState state = g.Save();
        g.TranslateTransform(0, bob + nod);
        DrawHead(g, Peeking(t));
        g.Restore(state);

        DrawSleeve(g, new PointF(77, 93 + bob), hand);
        DrawMallet(g, hand, angle);

        if (knocked)
        {
            DrawImpactMarks(g, since);
            DrawMerit(g, t, since);
        }
    }

    private static float MalletAngle(float u)
    {
        const float Bounced = StruckAngle - 9;
        if (u < 0.10f) // bounces off the wood
            return Lerp(StruckAngle, Bounced, EaseOut(u / 0.10f));
        if (u < 0.62f) // an unhurried lift
            return Lerp(Bounced, RaisedAngle, Smooth((u - 0.10f) / 0.52f));
        if (u < 0.84f) // a small wind-up at the top
            return RaisedAngle - 4 * MathF.Sin((u - 0.62f) / 0.22f * MathF.PI);
        float k = (u - 0.84f) / 0.16f; // the knock, speeding up
        return Lerp(RaisedAngle, StruckAngle, k * k);
    }

    /// <summary>True while he has one eye open, about a beat long, once every <see cref="PeekEvery"/> knocks.</summary>
    private static bool Peeking(float t)
    {
        float c = t % (Beat * PeekEvery);
        return c > Beat * 4.35f && c < Beat * 5.3f;
    }

    /// <summary>A golden disc of light behind the head, soft at the edge, brighter at each knock.</summary>
    private static void DrawHalo(Graphics g, float dy, float hit)
    {
        // No outline: a ring drawn around the head reads as a helmet.
        using var path = new GraphicsPath();
        path.AddEllipse(12, 8 + dy, 92, 92);
        using var brush = new PathGradientBrush(path)
        {
            CenterPoint = new PointF(58, 54 + dy),
            InterpolationColors = new ColorBlend
            {
                // From the rim inwards: nothing, a bright band just outside the head, fainter behind it.
                Colors = [Color.FromArgb(0, Gold), Color.FromArgb((int)(150 + 90 * hit), Gold), Color.FromArgb((int)(90 + 60 * hit), Gold)],
                Positions = [0f, 0.26f, 1f],
            },
        };
        g.FillPath(brush, path);
    }

    private static void DrawShadows(Graphics g)
    {
        using var brush = new SolidBrush(Color.FromArgb(60, 0, 0, 0));
        g.FillEllipse(brush, 8, 133, 100, 12);
        g.FillEllipse(brush, 104, 133, 50, 10);
    }

    /// <summary>The round straw cushion he sits on.</summary>
    private static void DrawStrawCushion(Graphics g)
    {
        var mat = new RectangleF(9, 122, 98, 20);
        using (var brush = new LinearGradientBrush(RectangleF.Inflate(mat, 0, 1), Straw, StrawShade, LinearGradientMode.Vertical))
            g.FillEllipse(brush, mat);
        using var weave = new Pen(Color.FromArgb(120, StrawShade), 0.9f);
        g.DrawEllipse(weave, 15, 124.5f, 86, 14);
        g.DrawEllipse(weave, 24, 127, 68, 8);
    }

    /// <summary>The wooden fish on its little cushion; it gives a little under each knock.</summary>
    /// <param name="since">Seconds since the last knock.</param>
    private static void DrawWoodenFish(Graphics g, float since)
    {
        using (var cushion = new LinearGradientBrush(new RectangleF(104, 126, 50, 14), Color.FromArgb(206, 52, 48), Color.FromArgb(150, 30, 34), LinearGradientMode.Vertical))
            g.FillEllipse(cushion, 105, 127, 48, 12);
        using (var rim = new Pen(Color.FromArgb(220, Gold), 1f))
            g.DrawArc(rim, 105, 127, 48, 12, 10, 160);

        // Squashed towards its base, then springing back.
        const float Base = 133.5f;
        float squash = 0.09f * MathF.Exp(-since * 14f) * MathF.Cos(since * 30f);
        GraphicsState state = g.Save();
        g.TranslateTransform(129, Base);
        g.ScaleTransform(1 + squash * 0.6f, 1 - squash);
        g.TranslateTransform(-129, -Base);

        var body = new RectangleF(109, 102, 40, 32);
        using (var wood = new LinearGradientBrush(RectangleF.Inflate(body, 0, 1), Lacquer, LacquerDark, LinearGradientMode.Vertical))
            g.FillEllipse(wood, body);
        using (var shine = new SolidBrush(Color.FromArgb(90, 255, 220, 200)))
            g.FillEllipse(shine, 116, 105.5f, 15, 6);

        // The slit it sounds through, ending in a round hole, and a carved gold line above it.
        using (var slit = new Pen(Color.FromArgb(58, 16, 14), 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(slit, 114, 108, 31, 17, 12, 150);
        using (var hole = new SolidBrush(Color.FromArgb(58, 16, 14)))
            g.FillEllipse(hole, 139.5f, 113.5f, 7, 7);
        using (var carve = new Pen(Color.FromArgb(200, Gold), 0.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawArc(carve, 112, 103.5f, 34, 20, 200, 140);
            g.DrawArc(carve, 117, 127, 24, 5, 20, 140);
        }
        g.Restore(state);
    }

    /// <summary>The robe: a seated mound, wide at the crossed legs.</summary>
    private static void DrawRobe(Graphics g, float bob)
    {
        using (var path = new GraphicsPath())
        {
            path.AddBezier(40, 86 + bob, 27, 95, 13, 114, 13, 126);
            path.AddBezier(13, 126, 13, 138, 103, 138, 103, 126);
            path.AddBezier(103, 126, 103, 114, 89, 95, 76, 86 + bob);
            path.CloseFigure();
            using var cloth = new LinearGradientBrush(new RectangleF(12, 84, 92, 54), Robe, RobeShade, LinearGradientMode.Vertical);
            g.FillPath(cloth, path);
        }

        // Crossed legs under the cloth: two knees and the fold between them.
        using (var knee = new SolidBrush(Color.FromArgb(70, 255, 214, 150)))
        {
            g.FillEllipse(knee, 16, 116, 30, 13);
            g.FillEllipse(knee, 70, 116, 30, 13);
        }
        using var fold = new Pen(Color.FromArgb(170, RobeDeep), 1.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(fold, 28, 108, 60, 20, 25, 130);
        g.DrawBezier(fold, 46, 128, 52, 124, 62, 124, 70, 129);
    }

    /// <summary>The outer sash, from one shoulder across to the other hip, with gold edges.</summary>
    private static void DrawSash(Graphics g, float bob)
    {
        PointF[] band = [new(37, 90 + bob), new(49, 84.5f + bob), new(93, 113), new(95, 124), new(80, 127), new(34, 100 + bob)];
        using (var cloth = new SolidBrush(Sash))
            g.FillPolygon(cloth, band);
        using var trim = new Pen(Color.FromArgb(220, Gold), 1f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(trim, band[1], band[2]);
        g.DrawLine(trim, band[5], band[4]);
        using var patch = new Pen(Color.FromArgb(120, Gold), 0.8f);
        g.DrawLine(patch, 52, 98 + bob, 60, 91.5f + bob);
        g.DrawLine(patch, 68, 112, 77, 102.5f);
    }

    private static void DrawCollar(Graphics g, float bob)
    {
        using (var inner = new SolidBrush(Collar))
            g.FillPolygon(inner, [new PointF(46, 83 + bob), new PointF(58, 97 + bob), new PointF(70, 83 + bob)]);
        using var lapel = new Pen(RobeDeep, 1.6f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLines(lapel, [new PointF(45, 84 + bob), new PointF(58, 98 + bob), new PointF(71, 84 + bob)]);
    }

    /// <summary>Prayer beads hanging from the neck.</summary>
    private static void DrawBeads(Graphics g, float bob)
    {
        using var bead = new SolidBrush(Bead);
        using var shine = new SolidBrush(Color.FromArgb(150, 236, 190, 150));
        for (int i = 0; i <= 12; i++)
        {
            float a = (12 + i * 13) * MathF.PI / 180;
            float x = 58 + 17 * MathF.Cos(a), y = 84 + bob + 17 * MathF.Sin(a);
            g.FillEllipse(bead, x - 2.1f, y - 2.1f, 4.2f, 4.2f);
            g.FillEllipse(shine, x - 1.2f, y - 1.4f, 1.5f, 1.5f);
        }
    }

    /// <summary>The arm on the left, its hand held upright in front of the chest.</summary>
    private static void DrawPrayingHand(Graphics g, float bob)
    {
        DrawSleeve(g, new PointF(39, 93 + bob), new PointF(50, 109 + bob));

        using var path = new GraphicsPath();
        path.AddBezier(51, 108 + bob, 49.5f, 100 + bob, 51, 91 + bob, 54.5f, 90 + bob);
        path.AddBezier(54.5f, 90 + bob, 58, 91 + bob, 58.5f, 100 + bob, 57.5f, 108 + bob);
        path.CloseFigure();
        using (var skin = new SolidBrush(Skin))
            g.FillPath(skin, path);
        using var line = new Pen(Color.FromArgb(170, 186, 130, 100), 0.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawPath(line, path);
        g.DrawBezier(line, 57.5f, 100 + bob, 60, 100 + bob, 60.5f, 104 + bob, 58, 106 + bob); // thumb
    }

    /// <summary>A wide sleeve from the shoulder to the wrist, with a turned-back cuff.</summary>
    private static void DrawSleeve(Graphics g, PointF shoulder, PointF wrist)
    {
        using (var edge = new Pen(RobeDeep, 12f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(edge, shoulder, wrist);
        using (var cloth = new Pen(Robe, 10f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(cloth, shoulder, wrist);
        using var cuff = new SolidBrush(Collar);
        g.FillEllipse(cuff, wrist.X - 4.6f, wrist.Y - 4.6f, 9.2f, 9.2f);
    }

    private static void DrawHead(Graphics g, bool peeking)
    {
        using (var ear = new SolidBrush(Skin))
        {
            g.FillEllipse(ear, 26, 50, 10, 15);
            g.FillEllipse(ear, 80, 50, 10, 15);
        }
        using (var inner = new Pen(Color.FromArgb(150, SkinShade), 1f))
        {
            g.DrawArc(inner, 28.5f, 53, 5, 8, 90, 180);
            g.DrawArc(inner, 82.5f, 53, 5, 8, 270, 180);
        }

        var head = new RectangleF(31, 28, 54, 54);
        using (var face = new LinearGradientBrush(RectangleF.Inflate(head, 0, 1), Skin, Color.FromArgb(247, 214, 186), LinearGradientMode.Vertical))
            g.FillEllipse(face, head);
        using (var shine = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
            g.FillEllipse(shine, 41, 33.5f, 13, 6);

        // Six ordination dots on the crown.
        using (var dot = new SolidBrush(Color.FromArgb(214, 158, 128)))
        {
            foreach (float y in new[] { 37.5f, 43.5f })
            {
                foreach (float x in new[] { 52f, 58f, 64f })
                    g.FillEllipse(dot, x - 1.25f, y - 1.25f, 2.5f, 2.5f);
            }
        }

        using (var brow = new Pen(Ink, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawLine(brow, 43, 53, 51, 51.3f);
            g.DrawLine(brow, 65, 51.3f, 73, 53);
        }

        // Eyes closed in calm; the one nearer the wooden fish opens for a peek.
        using (var lid = new Pen(Ink, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawArc(lid, 43, 54.5f, 10, 7, 15, 150);
            if (!peeking)
                g.DrawArc(lid, 63, 54.5f, 10, 7, 15, 150);
        }
        if (peeking)
        {
            using (var eye = new SolidBrush(Ink))
                g.FillEllipse(eye, 65, 54.5f, 7, 8);
            using var glint = new SolidBrush(Color.White);
            g.FillEllipse(glint, 68.6f, 55.8f, 2.4f, 2.4f);
        }

        using (var blush = new SolidBrush(Color.FromArgb(100, 255, 140, 130)))
        {
            g.FillEllipse(blush, 36, 62.5f, 10, 5.5f);
            g.FillEllipse(blush, 70, 62.5f, 10, 5.5f);
        }
        using var mouth = new Pen(Color.FromArgb(178, 96, 80), 1.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(mouth, 54.5f, 65, 7, 4.5f, 20, 140);
    }

    /// <summary>The mallet in his fist, drawn along <paramref name="angle"/> from the hand.</summary>
    private static void DrawMallet(Graphics g, PointF hand, float angle)
    {
        GraphicsState state = g.Save();
        g.TranslateTransform(hand.X, hand.Y);
        g.RotateTransform(angle);

        using (var stick = new Pen(Stick, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(stick, -7, 0, 21, 0);
        var head = new RectangleF(18.5f, -4.8f, 13, 9.6f);
        using (var wood = new LinearGradientBrush(RectangleF.Inflate(head, 0, 1), MalletHead, Color.FromArgb(176, 128, 76), LinearGradientMode.Vertical))
            g.FillEllipse(wood, head);
        using (var edge = new Pen(Color.FromArgb(150, Ink), 0.8f))
            g.DrawEllipse(edge, head);
        using (var band = new Pen(Sash, 1.6f))
            g.DrawLine(band, 20.5f, -3.4f, 20.5f, 3.4f);
        g.Restore(state);

        var fist = new RectangleF(hand.X - 4.4f, hand.Y - 4.4f, 8.8f, 8.8f);
        using (var skin = new SolidBrush(Skin))
            g.FillEllipse(skin, fist);
        using var line = new Pen(Color.FromArgb(170, 186, 130, 100), 0.9f);
        g.DrawEllipse(line, fist);
    }

    /// <summary>Three short strokes flying off the spot the mallet just hit.</summary>
    private static void DrawImpactMarks(Graphics g, float since)
    {
        const float Life = 0.3f;
        if (since >= Life)
            return;
        float k = since / Life;
        using var pen = new Pen(Color.FromArgb((int)(255 * (1 - k)), Gold), 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        foreach (float degrees in new[] { -160f, -112f, -64f })
        {
            float a = degrees * MathF.PI / 180;
            float from = 7 + 9 * k, to = from + 5;
            g.DrawLine(pen, Impact.X + from * MathF.Cos(a), Impact.Y + from * MathF.Sin(a), Impact.X + to * MathF.Cos(a), Impact.Y + to * MathF.Sin(a));
        }
    }

    /// <summary>"功德+1" for each recent knock, popping up over the wooden fish and drifting away upwards.</summary>
    private static void DrawMerit(Graphics g, float t, float since)
    {
        const float Life = 1.9f;
        int knock = (int)((t + Lead) / Beat);
        for (int back = 0; back * Beat + since < Life; back++)
        {
            float age = since + back * Beat;
            if (t - age < 0) // before the first knock
                break;
            int n = knock - back;
            float p = age / Life;
            float x = 133 + (n % 2 == 0 ? -2.5f : 2.5f) + 2 * MathF.Sin(age * 3f + n);
            float y = 82 - 48 * EaseOut(p);
            float alpha = p < 0.5f ? 1 : 1 - (p - 0.5f) / 0.5f;
            float pop = 0.6f + 0.4f * EaseOut(age / 0.14f); // grows into place rather than fading in

            using var path = new GraphicsPath();
            path.AddString("功德+1", MeritFont.FontFamily, (int)FontStyle.Bold, MeritFont.Size, PointF.Empty, Centered);
            GraphicsState state = g.Save();
            g.TranslateTransform(x, y);
            g.ScaleTransform(pop, pop);
            // A dark edge keeps it readable over whatever is on the desktop behind it.
            using (var edge = new Pen(Color.FromArgb((int)(220 * alpha), 112, 52, 18), 2.4f) { LineJoin = LineJoin.Round })
                g.DrawPath(edge, path);
            using (var fill = new SolidBrush(Color.FromArgb((int)(255 * alpha), Gold)))
                g.FillPath(fill, path);
            g.Restore(state);
        }
    }

    private static float Smooth(float x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    private static float EaseOut(float x)
    {
        x = Math.Clamp(x, 0, 1);
        return 1 - (1 - x) * (1 - x);
    }

    private static float Lerp(float a, float b, float k) => a + (b - a) * k;
}
