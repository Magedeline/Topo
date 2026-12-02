using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace CELMapViewer;

/// <summary>
/// Static art for vanilla entities that are more than one sprite: nine-slice blocks (zip movers, swap blocks, kevins…),
/// tiled platforms and the plain-coloured volumes (water, lightning, dream blocks). Draws nothing until the sprites are loaded.
/// </summary>
public static class EntityArt
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "zipMover", "swapBlock", "crushBlock", "moveBlock", "switchGate", "cassetteBlock", "jumpThru", "movingPlatform",
        "sinkingPlatform", "crumbleBlock", "dreamBlock", "seekerBarrier", "bounceBlock", "fireBarrier", "iceBlock", "invisibleBarrier", "starJumpBlock", "water", "lightning", "wallBooster",
    };

    public static bool Handles(string name) => Names.Contains(name);

    /// <summary>Draws the entity's art into <paramref name="r"/> (world units); false if it has none yet.</summary>
    public static bool Draw(Graphics g, Room room, BinElement e, RectangleF r)
    {
        if (r.Width < 1 || r.Height < 1) return false;
        switch (e.Name.ToLowerInvariant())
        {
            case "zipmover": return ZipMover(g, room, e, r);
            case "swapblock": return SwapBlock(g, room, e, r);
            case "crushblock": return Block(g, "objects/crushblock/block", r, "objects/crushblock/idle_face");
            case "moveblock": return MoveBlock(g, e, r);
            case "switchgate":
            {
                string sprite = e.Str("sprite", "block");
                if (sprite.Length == 0) sprite = "block";
                return Block(g, "objects/switchgate/" + sprite, r, "objects/switchgate/icon")
                    || Block(g, "objects/switchgate/block", r, "objects/switchgate/icon");
            }
            case "cassetteblock": return Cassette(g, e, r);
            case "jumpthru": return JumpThru(g, e, r);
            case "movingplatform" or "sinkingplatform": return Platform(g, e, r);
            case "crumbleblock": return Crumble(g, e, r);
            case "dreamblock": return Volume(g, r, Color.FromArgb(235, 0, 0, 0), Color.White, 1.5f);
            case "seekerbarrier": return Volume(g, r, Color.FromArgb(110, 0, 0, 0), Color.FromArgb(90, 255, 255, 255), 1);
            case "bouncebock" or "bounceblock": return Bounce(g, e, r);
            case "firebarrier": return Volume(g, r, Color.FromArgb(120, 255, 70, 30), Color.FromArgb(230, 255, 140, 70), 1);
            case "iceblock": return Volume(g, r, Color.FromArgb(120, 150, 220, 255), Color.FromArgb(230, 210, 240, 255), 1);
            case "invisiblebarrier": return Volume(g, r, Color.FromArgb(28, 255, 255, 255), Color.FromArgb(70, 255, 255, 255), 1);
            case "starjumpblock": return Volume(g, r, Color.FromArgb(70, 120, 150, 255), Color.FromArgb(210, 190, 210, 255), 1);
            case "water": return Volume(g, r, Color.FromArgb(110, 60, 130, 220), Color.FromArgb(200, 140, 190, 255), 1);
            case "lightning": return Volume(g, r, Color.FromArgb(50, 255, 235, 90), Color.FromArgb(230, 255, 235, 90), 1);
            case "wallbooster": return WallBooster(g, e, r);
        }
        return false;
    }

    private static bool Flag(BinElement e, string key, bool def) =>
        e.Find(key)?.Value is { } v ? Convert.ToBoolean(v, System.Globalization.CultureInfo.InvariantCulture) : def;

    private static Tex? S(string path) => EntityVisuals.Sprite(path);

    private static ImageAttributes Attr(float[]? tint = null, float alpha = 1)
    {
        var a = new ImageAttributes();
        a.SetWrapMode(WrapMode.TileFlipXY); // no bleeding from neighbouring atlas pixels at tile edges
        if (tint != null || alpha < 1)
        {
            float cr = tint?[0] ?? 1, cg = tint?[1] ?? 1, cb = tint?[2] ?? 1;
            a.SetColorMatrix(new ColorMatrix(new[]
            {
                new[] { cr, 0, 0, 0, 0f }, new[] { 0, cg, 0, 0, 0f }, new[] { 0, 0, cb, 0, 0f },
                new[] { 0, 0, 0, alpha, 0f }, new[] { 0, 0, 0, 0, 1f },
            }));
        }
        return a;
    }

    private static void Piece(Graphics g, Tex t, RectangleF dest, int sx, int sy, int sw, int sh, ImageAttributes a) =>
        g.DrawImage(t.Bitmap, Rectangle.Round(dest), sx, sy, sw, sh, GraphicsUnit.Pixel, a);

    /// <summary>Celeste's nine-slice for blocks: 8 px corners and edges, the middle tile repeated.</summary>
    /// <paramref name="size"/> &gt; 0 slices only the top-left size x size pixels (cassette blocks keep inner corners to the right and below).
    private static void NineSlice(Graphics g, Tex t, RectangleF r, ImageAttributes a, int size = 0)
    {
        int cols = Math.Max(1, (int)MathF.Round(r.Width / 8)), rows = Math.Max(1, (int)MathF.Round(r.Height / 8));
        int w = size > 0 ? Math.Min(size, t.W) : t.W, h = size > 0 ? Math.Min(size, t.H) : t.H;
        int last = Math.Max(8, w - 8), lastY = Math.Max(8, h - 8);
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < cols; i++)
            {
                int sx = cols == 1 ? 0 : i == 0 ? 0 : i == cols - 1 ? last : 8;
                int sy = rows == 1 ? 0 : j == 0 ? 0 : j == rows - 1 ? lastY : 8;
                Piece(g, t, new RectangleF(r.X + i * 8, r.Y + j * 8, 8, 8), sx, sy, 8, 8, a);
            }
    }

    private static void Centered(Graphics g, Tex t, float cx, float cy, ImageAttributes a) =>
        g.DrawImage(t.Bitmap, new Rectangle((int)MathF.Round(cx - t.W / 2f), (int)MathF.Round(cy - t.H / 2f), t.W, t.H),
            0, 0, t.W, t.H, GraphicsUnit.Pixel, a);

    private static bool Block(Graphics g, string block, RectangleF r, string? face = null, float[]? tint = null, int size = 0)
    {
        if (S(block) is not { } t) return false;
        using var a = Attr(tint);
        NineSlice(g, t, r, a, size);
        if (face != null && S(face) is { } f) Centered(g, f, r.X + r.Width / 2, r.Y + r.Height / 2, a);
        return true;
    }

    private static string Theme(BinElement e, string vanilla, string moon) =>
        e.Str("theme", "Normal").Equals("Moon", StringComparison.OrdinalIgnoreCase) ? moon : vanilla;

    private static PointF Node(Room room, BinElement e) =>
        e.Children.FirstOrDefault(c => c.Name == "node") is { } n ? new PointF(room.X + n.Num("x"), room.Y + n.Num("y")) : PointF.Empty;

    private static bool ZipMover(Graphics g, Room room, BinElement e, RectangleF r)
    {
        string dir = Theme(e, "objects/zipmover/", "objects/zipmover/moon/");
        if (S(dir + "block") is not { } block) return false;
        using var a = Attr();
        var cog = S(dir + "cog");
        if (e.Children.Any(c => c.Name == "node") && cog != null)
        {
            var to = Node(room, e);
            Centered(g, cog, r.X + r.Width / 2, r.Y + r.Height / 2, a);
            Centered(g, cog, to.X + r.Width / 2, to.Y + r.Height / 2, a);
        }
        NineSlice(g, block, r, a);
        if (S(dir + "light") is { } light)
            g.DrawImage(light.Bitmap, new Rectangle((int)MathF.Round(r.X + r.Width / 2 - light.W / 2f), (int)r.Y, light.W, light.H),
                0, 0, light.W, light.H, GraphicsUnit.Pixel, a);
        return true;
    }

    private static bool SwapBlock(Graphics g, Room room, BinElement e, RectangleF r)
    {
        string dir = Theme(e, "objects/swapblock/", "objects/swapblock/moon/");
        if (S(dir + "block") is not { } block) return false;
        if (e.Children.Any(c => c.Name == "node") && S(dir + "target") is { } target)
        {
            var to = Node(room, e);
            using var ghost = Attr(alpha: 0.55f);
            NineSlice(g, target, new RectangleF(to.X, to.Y, r.Width, r.Height), ghost);
        }
        using var a = Attr();
        NineSlice(g, block, r, a);
        if (S(dir + "midBlock") is { } mid) Centered(g, mid, r.X + r.Width / 2, r.Y + r.Height / 2, a);
        return true;
    }

    private static bool MoveBlock(Graphics g, BinElement e, RectangleF r)
    {
        if (S("objects/moveBlock/base") is not { } block) return false;
        using var a = Attr();
        NineSlice(g, block, r, a);
        if (S("objects/moveBlock/arrow") is { } arrow)
        {
            float rot = e.Str("direction", "Left").ToLowerInvariant() switch { "right" => 180f, "up" => 90f, "down" => 270f, _ => 0f };
            var state = g.Save();
            g.TranslateTransform(r.X + r.Width / 2, r.Y + r.Height / 2);
            g.RotateTransform(rot);
            Centered(g, arrow, 0, 0, a);
            g.Restore(state);
        }
        return true;
    }

    private static readonly float[][] CassetteColors =
    {
        new[] { 73 / 255f, 170 / 255f, 240 / 255f }, new[] { 240 / 255f, 73 / 255f, 190 / 255f },
        new[] { 252 / 255f, 220 / 255f, 58 / 255f }, new[] { 56 / 255f, 224 / 255f, 78 / 255f },
    };

    private static bool Bounce(Graphics g, BinElement e, RectangleF r)
    {
        string kind = Flag(e, "notCoreMode", false) ? "ice" : "fire";
        if (S($"objects/BumpBlockNew/{kind}") is not { } block) return false;
        using var a = Attr();
        NineSlice(g, block, r, a);
        if (S($"objects/BumpBlockNew/{kind}_center") is { } c) Centered(g, c, r.X + r.Width / 2, r.Y + r.Height / 2, a);
        return true;
    }

    private static bool Cassette(Graphics g, BinElement e, RectangleF r) =>
        Block(g, "objects/cassetteblock/solid", r, null, CassetteColors[Math.Clamp(e.Int("index"), 0, 3)], 24);

    private static bool JumpThru(Graphics g, BinElement e, RectangleF r)
    {
        string tex = e.Str("texture", "wood");
        if (tex.Length == 0 || tex == "default") tex = "wood";
        var t = S("objects/jumpthru/" + tex) ?? S("objects/jumpthru/wood");
        if (t == null) return false;
        using var a = Attr();
        int n = Math.Max(1, (int)MathF.Round(r.Width / 8));
        for (int i = 0; i < n; i++)
        {
            int sx = n == 1 ? 0 : i == 0 ? 0 : i == n - 1 ? 16 : 8;
            Piece(g, t, new RectangleF(r.X + i * 8, r.Y, 8, 8), Math.Min(sx, Math.Max(0, t.W - 8)), 0, 8, Math.Min(8, t.H), a);
        }
        return true;
    }

    private static bool Platform(Graphics g, BinElement e, RectangleF r)
    {
        string tex = e.Str("texture", "default");
        if (tex.Length == 0) tex = "default";
        var t = S("objects/woodPlatform/" + tex) ?? S("objects/woodPlatform/default");
        if (t == null) return false;
        using var a = Attr();
        int n = Math.Max(1, (int)MathF.Round(r.Width / 8)), cols = Math.Max(1, t.W / 8);
        for (int i = 0; i < n; i++)
        {
            int c = i == 0 ? 0 : i == n - 1 ? cols - 1 : cols > 2 ? 1 + (i - 1) % (cols - 2) : 0;
            Piece(g, t, new RectangleF(r.X + i * 8, r.Y, 8, 8), c * 8, 0, 8, Math.Min(8, t.H), a);
        }
        return true;
    }

    private static bool Crumble(Graphics g, BinElement e, RectangleF r)
    {
        string tex = e.Str("texture", "default");
        if (tex.Length == 0) tex = "default";
        if (S("objects/crumbleBlock/" + tex) is not { } t) return false;
        using var a = Attr();
        int n = Math.Max(1, (int)MathF.Round(r.Width / 8));
        for (int i = 0; i < n; i++)
            Piece(g, t, new RectangleF(r.X + i * 8, r.Y, 8, 8), 0, 0, Math.Min(8, t.W), Math.Min(8, t.H), a);
        return true;
    }

    private static bool Volume(Graphics g, RectangleF r, Color fill, Color border, float line)
    {
        using var b = new SolidBrush(fill);
        using var p = new Pen(border, line);
        g.FillRectangle(b, r);
        g.DrawRectangle(p, r.X, r.Y, r.Width, r.Height);
        return true;
    }

    private static bool WallBooster(Graphics g, BinElement e, RectangleF r)
    {
        string kind = Flag(e, "iceMode", false) ? "ice" : "fire";
        if (S($"objects/wallBooster/{kind}Top") is not { } top || S($"objects/wallBooster/{kind}Mid") is not { } mid) return false;
        var bottom = S($"objects/wallBooster/{kind}Bottom") ?? mid;
        using var a = Attr();
        var state = g.Save();
        if (!Flag(e, "left", true))
        {
            g.TranslateTransform(r.X + 4, 0);
            g.ScaleTransform(-1, 1);
            g.TranslateTransform(-(r.X + 4), 0);
        }
        int n = Math.Max(1, (int)MathF.Round(r.Height / 8));
        for (int i = 0; i < n; i++)
        {
            var t = i == 0 ? top : i == n - 1 ? bottom : mid;
            g.DrawImage(t.Bitmap, new Rectangle((int)r.X, (int)(r.Y + i * 8), 8, 8), 0, 0, Math.Min(8, t.W), Math.Min(8, t.H), GraphicsUnit.Pixel, a);
        }
        g.Restore(state);
        return true;
    }
}
