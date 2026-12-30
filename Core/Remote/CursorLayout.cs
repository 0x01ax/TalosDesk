namespace TalosDesk.Remote;

/// <summary>原生和叠加光标共用已分配的物理像素尺寸与热点，避免分数缩放的双重取整。</summary>
internal readonly record struct CursorLayout(int Width, int Height, int HotspotX, int HotspotY, double Dpi)
{
    internal double DipWidth => Width / Dpi;
    internal double DipHeight => Height / Dpi;
    internal double DipHotspotX => HotspotX / Dpi;
    internal double DipHotspotY => HotspotY / Dpi;
    internal static bool TryCreate(RemotePointerShape shape, double sx, double sy, double dpi, out CursorLayout layout)
    {
        layout = default;
        var w = shape.Width * sx * dpi; var h = shape.Height * sy * dpi;
        if (!double.IsFinite(w) || !double.IsFinite(h) || !double.IsFinite(dpi) || dpi <= 0 || w <= 0 || h <= 0 || w > 4096 || h > 4096 ||
            shape.Width <= 0 || shape.Height <= 0 || shape.HotspotX < 0 || shape.HotspotX >= shape.Width || shape.HotspotY < 0 || shape.HotspotY >= shape.Height)
            return false;
        var width = Math.Max(1, (int)Math.Round(w, MidpointRounding.AwayFromZero));
        var height = Math.Max(1, (int)Math.Round(h, MidpointRounding.AwayFromZero));
        var hx = Math.Clamp((int)Math.Round((double)shape.HotspotX * width / shape.Width, MidpointRounding.AwayFromZero), 0, width - 1);
        var hy = Math.Clamp((int)Math.Round((double)shape.HotspotY * height / shape.Height, MidpointRounding.AwayFromZero), 0, height - 1);
        layout = new(width, height, hx, hy, dpi); return true;
    }
}
