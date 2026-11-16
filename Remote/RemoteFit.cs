namespace TalosDesk.Remote;

/// <summary>
/// 画面在窗格里的摆放:等比缩放 + 居中留白。
///
/// 画面按远端原始像素摆进宿主画布(Stretch.None),再靠 ScaleTransform 整体缩放。
/// 缩放交给合成器(GPU),不走 WPF 的 CPU 重采样 —— 后者每帧都要把整屏重算一遍,
/// 服务端一块块发贴片时就是每 16ms 重采样一次全屏,这是画面「顿」的真正来源。
///
/// <para>鼠标坐标换算和画面摆放必须用同一套口径,所以两边都从这里算。</para>
/// </summary>
internal static class RemoteFit
{
    /// <summary>
    /// 算出画面该缩放多少、四周该留多少白。
    /// </summary>
    /// <param name="hostWidth">宿主画布宽(DIP)。</param>
    /// <param name="hostHeight">宿主画布高(DIP)。</param>
    /// <param name="contentWidth">画面原始宽(远端像素)。</param>
    /// <param name="contentHeight">画面原始高(远端像素)。</param>
    /// <param name="scale">缩放比:DIP / 远端像素。</param>
    /// <param name="offsetX">左侧留白(DIP)。</param>
    /// <param name="offsetY">顶部留白(DIP)。</param>
    /// <param name="dpi">物理像素 / DIP。留白按它对齐到物理像素格,默认 1(96dpi)。</param>
    /// <returns>尺寸不合理(没量到、或画面还没来)时返回 false。</returns>
    internal static bool TryCompute(
        double hostWidth, double hostHeight,
        int contentWidth, int contentHeight,
        out double scale, out double offsetX, out double offsetY,
        double dpi = 1.0)
    {
        scale = 0;
        offsetX = 0;
        offsetY = 0;

        if (contentWidth <= 0 || contentHeight <= 0)
            return false;
        if (hostWidth <= 0 || hostHeight <= 0)
            return false;

        // 【★ 差一两个像素时按 1:1 摆,不缩放】
        // 远端分辨率要对齐偶数(H.264 的要求),宿主尺寸却常是奇数 ——
        // 于是满屏时总差着 1~2px。为这一两个像素算出 1.0008 这种缩放比,
        // GPU 就得把整幅画面双线性重采样一遍,文字从锐利变「略糊」
        // (实测:宿主 1195x763 / 远端 1194x762,比 mstsc 糊的根因就在这)。
        // 1:1 摆最多裁掉 2px,肉眼不可见;清晰比完整值钱。
        if (Math.Abs(hostWidth - contentWidth) <= 2 && Math.Abs(hostHeight - contentHeight) <= 2)
        {
            scale = 1;
        }
        else
        {
            // 等比缩放:取宽高两个比例里小的那个,保证整幅画面都放得下。
            scale = Math.Min(hostWidth / contentWidth, hostHeight / contentHeight);
            if (scale <= 0)
                return false;
        }

        // 留白:多出来的地方平分,画面正好居中。
        // 取整到物理像素格 —— 半像素的留白会让整幅画面落在像素缝上,
        // 合成器重采样又是一层糊。
        offsetX = SnapOffset((hostWidth - contentWidth * scale) / 2, dpi);
        offsetY = SnapOffset((hostHeight - contentHeight * scale) / 2, dpi);
        return true;
    }

    /// <summary>留白对齐到物理像素格:换算成物理像素取整,再换回 DIP。</summary>
    private static double SnapOffset(double offsetDip, double dpi) =>
        dpi > 0 ? Math.Round(offsetDip * dpi) / dpi : offsetDip;

    /// <summary>
    /// 窗格坐标 → 远端像素坐标。落在画面外返回 false。
    ///
    /// 画面按原始像素摆(1 远端像素 = 1 局部单位,位图是 96dpi 建的),
    /// 所以去掉留白再除以缩放比,就是远端像素。
    /// </summary>
    internal static bool TryToRemote(
        double hostWidth, double hostHeight,
        int contentWidth, int contentHeight,
        double pointX, double pointY,
        out int remoteX, out int remoteY,
        double dpi = 1.0)
    {
        remoteX = 0;
        remoteY = 0;

        if (!TryCompute(hostWidth, hostHeight, contentWidth, contentHeight,
                out var scale, out var offsetX, out var offsetY, dpi))
            return false;

        var px = (pointX - offsetX) / scale;
        var py = (pointY - offsetY) / scale;

        // 留白区点在画面外,不该发给远端。
        if (px < 0 || py < 0 || px >= contentWidth || py >= contentHeight)
            return false;

        remoteX = (int)px;
        remoteY = (int)py;
        return true;
    }

    /// <summary>
    /// 远端像素坐标 → 窗格坐标,和 <see cref="TryToRemote"/> 互逆。
    /// </summary>
    internal static bool TryToLocal(
        double hostWidth, double hostHeight,
        int contentWidth, int contentHeight,
        int remoteX, int remoteY,
        out double pointX, out double pointY,
        double dpi = 1.0)
    {
        pointX = 0;
        pointY = 0;

        if (!TryCompute(hostWidth, hostHeight, contentWidth, contentHeight,
                out var scale, out var offsetX, out var offsetY, dpi))
            return false;

        pointX = offsetX + remoteX * scale;
        pointY = offsetY + remoteY * scale;
        return true;
    }

    /// <summary>
    /// 窗格坐标 → 远端像素坐标,但用**已经摆上去的那套**缩放比和留白。
    ///
    /// 为什么要有这个重载:
    /// 画面摆好之后,缩放比会有一段时间和「按当前窗格尺寸算出来的理想缩放比」对不上
    /// (等远端换分辨率的那段锁定期)。这段时间里画面是按旧比例摆的,
    /// 鼠标点哪儿就得按旧比例换算 —— 用理想值算就会点偏。
    /// </summary>
    internal static bool TryToRemoteScaled(
        double scale, double offsetX, double offsetY,
        int contentWidth, int contentHeight,
        double pointX, double pointY,
        out int remoteX, out int remoteY)
    {
        remoteX = 0;
        remoteY = 0;

        if (scale <= 0 || contentWidth <= 0 || contentHeight <= 0)
            return false;

        var px = (pointX - offsetX) / scale;
        var py = (pointY - offsetY) / scale;

        if (px < 0 || py < 0 || px >= contentWidth || py >= contentHeight)
            return false;

        remoteX = (int)px;
        remoteY = (int)py;
        return true;
    }

    /// <summary>
    /// 远端像素坐标 → 窗格坐标,用已经摆上去的那套缩放比和留白(见 <see cref="TryToRemoteScaled"/>)。
    /// </summary>
    internal static bool TryToLocalScaled(
        double scale, double offsetX, double offsetY,
        int remoteX, int remoteY,
        out double pointX, out double pointY)
    {
        pointX = 0;
        pointY = 0;

        if (scale <= 0)
            return false;

        pointX = offsetX + remoteX * scale;
        pointY = offsetY + remoteY * scale;
        return true;
    }
}
