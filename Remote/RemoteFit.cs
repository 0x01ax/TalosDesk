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
        // (实测:宿主 1195x763 / 远端 1194x762,比系统自带远程桌面糊的根因就在这)。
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

    /// <summary>
    /// 整窗适配:横纵轴分别按宿主尺寸缩放,不留黑边也不裁画面。
    ///
    /// 只给无法协商改分辨率的 VNC 用。远端分辨率比例和窗格差得较多时画面会被
    /// 拉扁或拉高,但完整桌面、任务栏和四角都看得见,鼠标也必须按两轴分别换算。
    /// </summary>
    internal static bool TryComputeStretch(
        double hostWidth, double hostHeight,
        int contentWidth, int contentHeight,
        out double scaleX, out double scaleY, out double offsetX, out double offsetY)
    {
        scaleX = scaleY = offsetX = offsetY = 0;

        if (contentWidth <= 0 || contentHeight <= 0 || hostWidth <= 0 || hostHeight <= 0)
            return false;

        scaleX = hostWidth / contentWidth;
        scaleY = hostHeight / contentHeight;
        return scaleX > 0 && scaleY > 0;
    }

    /// <summary>留白对齐到物理像素格:换算成物理像素取整,再换回 DIP。</summary>
    private static double SnapOffset(double offsetDip, double dpi) =>
        dpi > 0 ? Math.Round(offsetDip * dpi) / dpi : offsetDip;

    /// <summary>
    /// 实际像素(1:1)模式的摆放:1 远端像素 = 1 设备像素。
    ///
    /// 位图是 96dpi 建的(1 像素 = 1 DIP),所以 WPF 单位缩放比就是 DPI 的倒数:
    /// 100% 缩放屏上是 1.0,高 DPI 屏上也不会被系统再拉一道。
    /// 画面比窗格小时居中;大时按平移量摆,并 Clamp 到「两头都不露边」的范围里。
    ///
    /// <para>和 <see cref="TryCompute"/> 一样,鼠标换算与画面摆放共用这一套口径。</para>
    /// </summary>
    /// <param name="panX">水平平移量(DIP,往右拖为正)。</param>
    /// <param name="panY">垂直平移量(DIP,往下拖为正)。</param>
    /// <param name="overflow">画面是否比窗格大(大了才需要平移手势)。</param>
    internal static bool TryComputeActualPixels(
        double hostWidth, double hostHeight,
        int contentWidth, int contentHeight,
        double panX, double panY,
        out double scale, out double offsetX, out double offsetY,
        out bool overflow,
        double dpi = 1.0)
    {
        scale = 0;
        offsetX = 0;
        offsetY = 0;
        overflow = false;

        if (contentWidth <= 0 || contentHeight <= 0)
            return false;
        if (hostWidth <= 0 || hostHeight <= 0)
            return false;
        if (dpi <= 0)
            return false;

        scale = 1 / dpi;
        var contentW = contentWidth * scale;
        var contentH = contentHeight * scale;
        overflow = contentW > hostWidth || contentH > hostHeight;

        offsetX = contentW <= hostWidth
            ? (hostWidth - contentW) / 2
            : Math.Clamp(panX, hostWidth - contentW, 0);
        offsetY = contentH <= hostHeight
            ? (hostHeight - contentH) / 2
            : Math.Clamp(panY, hostHeight - contentH, 0);
        return true;
    }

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
        out int remoteX, out int remoteY) =>
        TryToRemoteScaled(scale, scale, offsetX, offsetY,
            contentWidth, contentHeight, pointX, pointY, out remoteX, out remoteY);

    /// <summary>横纵轴缩放比不同的坐标换算,供 VNC 整窗适配使用。</summary>
    internal static bool TryToRemoteScaled(
        double scaleX, double scaleY, double offsetX, double offsetY,
        int contentWidth, int contentHeight,
        double pointX, double pointY,
        out int remoteX, out int remoteY)
    {
        remoteX = 0;
        remoteY = 0;

        if (scaleX <= 0 || scaleY <= 0 || contentWidth <= 0 || contentHeight <= 0)
            return false;

        var px = (pointX - offsetX) / scaleX;
        var py = (pointY - offsetY) / scaleY;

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
        out double pointX, out double pointY) =>
        TryToLocalScaled(scale, scale, offsetX, offsetY, remoteX, remoteY, out pointX, out pointY);

    /// <summary>横纵轴缩放比不同的反换算,和 <see cref="TryToRemoteScaled"/> 的整窗适配重载互逆。</summary>
    internal static bool TryToLocalScaled(
        double scaleX, double scaleY, double offsetX, double offsetY,
        int remoteX, int remoteY,
        out double pointX, out double pointY)
    {
        pointX = 0;
        pointY = 0;

        if (scaleX <= 0 || scaleY <= 0)
            return false;

        pointX = offsetX + remoteX * scaleX;
        pointY = offsetY + remoteY * scaleY;
        return true;
    }
}
