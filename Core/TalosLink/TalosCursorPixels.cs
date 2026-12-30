using TalosDesk.Remote;

namespace TalosDesk.TalosLink;

internal static class TalosCursorPixels
{
    /// <summary>
    /// 黑/白背景上的 DrawIconEx 结果还原为 straight alpha，兼容无 alpha 的 AND/XOR 掩码。
    /// 固定 RGBA 无法表达背景反色；反色点用黑色加白边保持在黑白桌面上的可辨识性。
    /// </summary>
    internal static RemotePointerShape Compose(byte[] black, byte[] white, int width, int height, int hx, int hy)
    {
        if (width is < 1 or > 256 || height is < 1 or > 256 || hx < 0 || hx >= width || hy < 0 || hy >= height ||
            black.Length != width * height * 4 || white.Length != black.Length)
            throw new InvalidDataException("光标合成尺寸非法");
        var pixels = new byte[black.Length];
        var inverted = new bool[width * height];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var inversion = white[i] < black[i] || white[i + 1] < black[i + 1] || white[i + 2] < black[i + 2];
            if (inversion) { pixels[i + 3] = 255; inverted[i / 4] = true; continue; }
            var difference = Math.Max(white[i] - black[i], Math.Max(white[i + 1] - black[i + 1], white[i + 2] - black[i + 2]));
            var alpha = 255 - difference;
            pixels[i + 3] = (byte)alpha;
            if (alpha == 0) continue;
            for (var c = 0; c < 3; c++) pixels[i + c] = (byte)Math.Min(255, (black[i + c] * 255 + alpha / 2) / alpha);
        }
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                if (!inverted[y * width + x]) continue;
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var nx = x + dx; var ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                        var at = (ny * width + nx) * 4;
                        if (pixels[at + 3] != 0) continue;
                        pixels[at] = pixels[at + 1] = pixels[at + 2] = pixels[at + 3] = 255;
                    }
            }
        return new(pixels, width, height, hx, hy);
    }
}
