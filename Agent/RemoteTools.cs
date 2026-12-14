using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TalosDesk.Remote;

namespace TalosDesk.Agent;

/// <summary>
/// RDP/VNC 画面操作工具。
///
/// 【屏幕理解交给视觉模型】截屏 → 独立调 VisionModel 解析出文字与元素坐标 →
/// 结构化文本回给主模型。主模型可以是任意纯文本模型,不要求多模态。
/// 未配置视觉模型时这组工具不注册(见 AgentPanel),会话清单里也有标注。
///
/// 坐标口径:截屏按远端原始像素(超宽会等比缩到 1600 并在回执里说明比例),
/// 点击/按键直接走 IRemoteSession,不经过窗格缩放换算。
/// </summary>
public static class RemoteTools
{
    private const string ScreenshotSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "RDP/VNC 会话的 id 或标题" }
          },
          "required": ["session"]
        }
        """;

    private const string ClickSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "RDP/VNC 会话的 id 或标题" },
            "x": { "type": "integer", "description": "远端像素横坐标(以截屏回执给出的尺寸为准)" },
            "y": { "type": "integer", "description": "远端像素纵坐标" },
            "button": { "type": "string", "description": "left / right / middle,默认 left" },
            "double": { "type": "boolean", "description": "是否双击,默认 false" }
          },
          "required": ["session", "x", "y"]
        }
        """;

    private const string TypeSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "RDP/VNC 会话的 id 或标题" },
            "text": { "type": "string", "description": "要敲入的文本,支持中文;换行用 \\n" }
          },
          "required": ["session", "text"]
        }
        """;

    private const string KeySchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "RDP/VNC 会话的 id 或标题" },
            "keys": { "type": "string", "description": "组合键,用 + 连接,如 ctrl+alt+del、win+d、enter、f5" }
          },
          "required": ["session", "keys"]
        }
        """;

    private const string ScrollSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "RDP/VNC 会话的 id 或标题" },
            "x": { "type": "integer", "description": "滚轮作用点横坐标(截屏口径)" },
            "y": { "type": "integer", "description": "滚轮作用点纵坐标" },
            "delta": { "type": "integer", "description": "滚动量,正向上负向下;120 约一格,默认 -360(向下三格)" }
          },
          "required": ["session", "x", "y"]
        }
        """;

    private const string DragSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "RDP/VNC 会话的 id 或标题" },
            "x": { "type": "integer", "description": "起点横坐标(截屏口径)" },
            "y": { "type": "integer", "description": "起点纵坐标" },
            "x2": { "type": "integer", "description": "终点横坐标" },
            "y2": { "type": "integer", "description": "终点纵坐标" },
            "button": { "type": "string", "description": "left / right,默认 left" }
          },
          "required": ["session", "x", "y", "x2", "y2"]
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "remote_screenshot",
            "截取 RDP/VNC 远程桌面画面,由视觉模型解析出屏幕内容与可交互元素坐标。操作画面前先调它。",
            ScreenshotSchema),
        new ToolSpec("remote_click", "在 RDP/VNC 远程桌面的指定像素坐标点击鼠标。", ClickSchema),
        new ToolSpec("remote_type", "向 RDP/VNC 远程桌面敲入一段文本(焦点须已在目标输入框)。", TypeSchema),
        new ToolSpec("remote_key", "向 RDP/VNC 远程桌面发送组合键,如 ctrl+alt+del、enter。", KeySchema),
        new ToolSpec("remote_scroll", "在 RDP/VNC 远程桌面指定坐标滚动滚轮(翻列表/页面/文档)。", ScrollSchema),
        new ToolSpec("remote_drag", "在 RDP/VNC 远程桌面按住鼠标从起点拖到终点(拖图标/框选/拉滚动条)。", DragSchema),
    };

    private const string VisionPrompt = """
        你是远程桌面屏幕阅读器。这张截图来自一台远程主机。请输出:
        1. 屏幕内容概要(当前窗口/界面在做什么,关键文字);
        2. 可交互元素清单:按钮、输入框、图标、菜单项等,每项给出名称与中心像素坐标,
           格式如「确定按钮 (x=512, y=388)」,坐标必须落在图像尺寸内。
        用中文,简洁,不要猜测看不清的内容。
        """;

    public static async Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;

            var selector = args.TryGetProperty("session", out var s) ? s.GetString() : null;
            var session = HostSessions.Resolve(context.Sessions(), selector);
            if (session?.Remote is not { } pane)
                return $"没有这个 RDP/VNC 会话: {selector ?? "(未指定)"}";
            if (!pane.IsAlive)
                return "该远程会话已断开";

            return call.Function.Name switch
            {
                "remote_screenshot" => await ScreenshotAsync(pane, context.Settings, ct),
                "remote_click" => await ClickAsync(args, pane, ct),
                "remote_type" => await TypeAsync(args, pane, ct),
                "remote_key" => KeyCombo(args, pane),
                "remote_scroll" => Scroll(args, pane),
                "remote_drag" => await DragAsync(args, pane, ct),
                _ => $"没有这个工具: {call.Function.Name}",
            };
        }
        catch (OperationCanceledException)
        {
            return "已取消";
        }
        catch (Exception ex)
        {
            return $"画面操作失败: {ex.Message}";
        }
    }

    // ---- 截屏 + 视觉解析 ----

    private static async Task<string> ScreenshotAsync(RemotePane pane, Settings settings, CancellationToken ct)
    {
        if (!settings.IsVisionAvailable)
            return "当前模型不支持视觉输入,无法解析远程画面。请切换到支持视觉的模型或配置独立视觉端点。";

        // 位图在 UI 线程;超宽图等比缩到 1600 省 token,坐标口径随回执告知模型。
        var (png, width, height, scale) = pane.Dispatcher.Invoke(() => CaptureScaled(pane));
        if (png is null)
            return "远程画面还没就绪(刚连接或无信号)";

        var client = ChatClients.Create(settings.EffectiveVisionEndpoint());
        var prompt = VisionPrompt + $"\n图像尺寸:{width}×{height} 像素。";
        var description = await client.VisionAsync(png, prompt, ct);

        var scaleNote = scale < 1.0
            ? $"\n[注意] 截图已等比缩小到 {width}×{height}(比例 {scale:0.###}),点击坐标请按此尺寸给出,系统会自动换算回原始分辨率。"
            : "";

        // 存一份给用户看:面板把这张图直接挂在工具行下面,不用自己去翻临时目录。
        var shot = SaveShot(png);
        return description + scaleNote + "\n\n[截屏] " + shot;
    }

    /// <summary>截屏存档目录:%LOCALAPPDATA%\TalosDesk\shots(跟日志同目录)。</summary>
    internal static string ShotDirectory =>
        Path.Combine(Path.GetDirectoryName(AppLog.FilePath) ?? Path.GetTempPath(), "shots");

    /// <summary>只留最近 40 张:这些图都能重新截,堆着只会白吃磁盘。</summary>
    private const int KeepShots = 40;

    private static string SaveShot(byte[] png)
    {
        var dir = ShotDirectory;
        Directory.CreateDirectory(dir);

        var path = Path.Combine(dir, $"shot-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        File.WriteAllBytes(path, png);

        try
        {
            var stale = new DirectoryInfo(dir).GetFiles("shot-*.png")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(KeepShots);
            foreach (var file in stale)
                file.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 旧图清理失败不影响本次截屏
        }

        return path;
    }

    private static (byte[]? Png, int Width, int Height, double Scale) CaptureScaled(RemotePane pane)
    {
        var png = pane.CapturePng();
        if (png is null)
            return (null, 0, 0, 1);

        var decoder = BitmapDecoder.Create(
            new System.IO.MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;

        if (width <= 1600)
            return (png, width, height, 1);

        var scale = 1600.0 / width;
        var scaled = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(scaled));
        using var stream = new System.IO.MemoryStream();
        encoder.Save(stream);
        return (stream.ToArray(), scaled.PixelWidth, scaled.PixelHeight, scale);
    }

    // ---- 鼠标 ----

    private static async Task<string> ClickAsync(JsonElement args, RemotePane pane, CancellationToken ct)
    {
        if (!args.TryGetProperty("x", out var xv) || !xv.TryGetInt32(out var x)
            || !args.TryGetProperty("y", out var yv) || !yv.TryGetInt32(out var y))
            return "x/y 必须是整数像素坐标";

        var button = args.TryGetProperty("button", out var b) ? b.GetString() : "left";
        var mask = button switch { "right" => 4, "middle" => 2, _ => 1 };
        var twice = args.TryGetProperty("double", out var d) && d.ValueKind == JsonValueKind.True;

        // 模型给的是截屏口径坐标;截屏缩放过就换算回原始分辨率。
        var (width, _) = pane.ScreenSize;
        (x, y) = ScaleBack(x, y, width);

        var ok = await pane.Dispatcher.InvokeAsync(() => pane.AgentPointer(x, y, 0)).Task;
        if (!ok)
            return $"坐标 ({x},{y}) 超出画面或会话已断开";

        for (var i = 0; i < (twice ? 2 : 1); i++)
        {
            pane.Dispatcher.Invoke(() => pane.AgentPointer(x, y, mask));
            await Task.Delay(60, ct);
            pane.Dispatcher.Invoke(() => pane.AgentPointer(x, y, 0));
            if (twice && i == 0)
                await Task.Delay(80, ct);
        }

        return $"已{(twice ? "双击" : "点击")} ({x},{y}) [{button ?? "left"}]";
    }

    /// <summary>
    /// 截屏口径坐标 → 远端原始像素。截屏超宽会缩到 1600,
    /// 模型按缩小后的图给坐标,这里按比例还原。纯函数,单独钉测试。
    /// </summary>
    internal static (int X, int Y) ScaleBack(int x, int y, int screenWidth)
    {
        var shotWidth = Math.Min(screenWidth, 1600);
        if (screenWidth <= 1600 || shotWidth <= 0)
            return (x, y);

        var ratio = (double)screenWidth / shotWidth;
        return ((int)(x * ratio), (int)(y * ratio));
    }

    // ---- 键盘 ----

    private static async Task<string> TypeAsync(JsonElement args, RemotePane pane, CancellationToken ct)
    {
        var text = args.TryGetProperty("text", out var t) ? t.GetString() : null;
        if (string.IsNullOrEmpty(text))
            return "text 不能为空";
        if (text.Length > 2000)
            return "一次最多敲 2000 字符,请分段";

        // 分批走 UI:原先是每字符一次 InvokeAsync + 15ms,敲 2000 字要三十秒、
        // 排两千次派发。合成一批后同一个节奏降到几秒,远端事件队列也来得及消化。
        const int BatchKeys = 8;
        for (var offset = 0; offset < text.Length; offset += BatchKeys)
        {
            var batch = text.Substring(offset, Math.Min(BatchKeys, text.Length - offset));
            await pane.Dispatcher.InvokeAsync(() =>
            {
                foreach (var c in batch)
                {
                    var (keysym, needShift) = RemoteKeymap.CharToKeysym(c);
                    if (keysym == 0)
                        continue;

                    if (needShift)
                        pane.AgentKey(true, RemoteKeymap.ShiftL);
                    pane.AgentKey(true, keysym);
                    pane.AgentKey(false, keysym);
                    if (needShift)
                        pane.AgentKey(false, RemoteKeymap.ShiftL);
                }
            }).Task;

            await Task.Delay(15, ct);
        }

        return $"已敲入 {text.Length} 个字符";
    }

    private static string KeyCombo(JsonElement args, RemotePane pane)
    {
        var keys = args.TryGetProperty("keys", out var k) ? k.GetString() : null;
        if (string.IsNullOrWhiteSpace(keys))
            return "keys 不能为空";

        var (modifiers, main) = RemoteKeymap.ParseCombo(keys);
        if (main == 0)
            return $"无法识别的组合键: {keys}";

        pane.Dispatcher.Invoke(() =>
        {
            foreach (var mod in modifiers)
                pane.AgentKey(true, mod);
            pane.AgentKey(true, main);
            pane.AgentKey(false, main);
            for (var i = modifiers.Count - 1; i >= 0; i--)
                pane.AgentKey(false, modifiers[i]);
        });

        return $"已发送 {keys}";
    }

    // ---- 滚轮与拖拽 ----

    private static string Scroll(JsonElement args, RemotePane pane)
    {
        if (!args.TryGetProperty("x", out var xv) || !xv.TryGetInt32(out var x)
            || !args.TryGetProperty("y", out var yv) || !yv.TryGetInt32(out var y))
            return "x/y 必须是整数像素坐标";

        var delta = -360;
        if (args.TryGetProperty("delta", out var dv) && dv.TryGetInt32(out var d))
            delta = Math.Clamp(d, -1200, 1200);

        var (width, _) = pane.ScreenSize;
        (x, y) = ScaleBack(x, y, width);

        var ok = pane.Dispatcher.Invoke(() => pane.AgentWheel(x, y, delta));
        return ok
            ? $"已在 ({x},{y}) 滚动 {delta}(正向上)"
            : $"坐标 ({x},{y}) 超出画面或会话已断开";
    }

    /// <summary>
    /// 拖拽:起点按下 → 分步移动 → 终点抬起。步数随距离走(每 24px 一步,最少 6 步),
    /// 每步间隔 30ms —— 一步瞬移过去很多应用认不出拖拽(框选/拖图标都靠中间移动事件)。
    /// </summary>
    private static async Task<string> DragAsync(JsonElement args, RemotePane pane, CancellationToken ct)
    {
        if (!args.TryGetProperty("x", out var xv) || !xv.TryGetInt32(out var x)
            || !args.TryGetProperty("y", out var yv) || !yv.TryGetInt32(out var y)
            || !args.TryGetProperty("x2", out var x2v) || !x2v.TryGetInt32(out var x2)
            || !args.TryGetProperty("y2", out var y2v) || !y2v.TryGetInt32(out var y2))
            return "x/y/x2/y2 必须是整数像素坐标";

        var button = args.TryGetProperty("button", out var b) ? b.GetString() : "left";
        var mask = button == "right" ? 4 : 1;

        var (width, _) = pane.ScreenSize;
        (x, y) = ScaleBack(x, y, width);
        (x2, y2) = ScaleBack(x2, y2, width);

        var steps = Math.Max(6, (Math.Abs(x2 - x) + Math.Abs(y2 - y)) / 24);
        var ok = await pane.Dispatcher.InvokeAsync(() => pane.AgentPointer(x, y, mask)).Task;
        if (!ok)
            return $"起点 ({x},{y}) 超出画面或会话已断开";

        for (var i = 1; i <= steps; i++)
        {
            var px = x + (x2 - x) * i / steps;
            var py = y + (y2 - y) * i / steps;
            await pane.Dispatcher.InvokeAsync(() => pane.AgentPointer(px, py, mask)).Task;
            await Task.Delay(30, ct);
        }

        pane.Dispatcher.Invoke(() => pane.AgentPointer(x2, y2, 0));
        return $"已从 ({x},{y}) 拖到 ({x2},{y2}) [{button ?? "left"}]";
    }
}