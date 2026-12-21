using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using TalosDesk.Hosts;
using TalosDesk.Platform;
using TalosDesk.Remote;

namespace TalosDesk.Rdp;

// cliprdr 文本/图片/HTML 剪贴板与文件取回(由 RdpClient.cs 拆出)。
public sealed partial class RdpClient : IRemoteSession
{
    // ---- cliprdr:文本剪贴板(MS-RDPECLIP)----

    /// <summary>
    /// 剪贴板通道的状态机。五条来路:
    ///   · 服务端报能力集(CB_CLIP_CAPS 0x0007)→ 只记下它支持的摆法,一条都不回;
    ///   · 服务端报就绪(CB_MONITOR_READY 0x0001)→ 按规范第 3/4/5 步依次回能力集、临时目录、
    ///     本机格式表;这三条才是初始化收尾,服务端等最后那条等不到就再不出声;
    ///   · 服务端报格式表 → 远端复制了东西:先应答 OK,再按文本去要内容;
    ///   · 服务端给内容 → 交 <see cref="ClipboardFromRemote"/> 写进本机剪贴板;
    ///   · 服务端来要内容 → 本机有文本就给,没有就如实回 FAIL。
    /// </summary>
    private void HandleCliprdr(byte[] pdu)
    {
        if (!_clipboardEnabled)
            return;
        if (!RdpCliprdr.TryRead(pdu, out var msg))
        {
            _log($"RDP cliprdr 报文读不出头部({pdu.Length} 字节),丢弃: " +
                Convert.ToHexString(pdu.AsSpan(0, Math.Min(16, pdu.Length))));
            return;
        }

        switch (msg.MsgType)
        {
            case RdpCliprdr.MsgCapabilities:
            {
                // 初始化序列(MS-RDPECLIP 1.3.2.1)的第 1 步:服务端报能力集。
                // 这里**只记不发** —— 客户端的能力通告必须等到 Monitor Ready 之后才摆出去(见下面那个分支)。
                //
                // 以前在这一步就立刻回了自己的能力集,理由是「系统自带远程桌面/xfreerdp 都是逐条应答」。那是看错了:
                // 规范 3.2.5.1.2 写得很清楚 —— 客户端在收到 Monitor Ready 之后才发 CAPS、临时目录、格式表,
                // 4.1 的注解序列(4.1.3 客户端 CAPS → 4.1.4 临时目录 → 4.1.5 格式表)也是这个顺序。
                // 抢在 Monitor Ready 之前发能力集,服务端的 rdpclip 读到顺序违例后就再不读这条通道了。
                //
                // 真机(Windows Server 2019,192.0.2.10)上的症状与这个推断完全吻合:
                // 服务端发完 CAPS + Monitor Ready 之后,对本端**任何**报文零回应 ——
                // 连「对端必有回应」的 FORMAT_DATA_REQUEST 都不回,8 秒内 0 帧回传;
                // 同一会话里 rdpdr 的出站却被逐台接受(status 0),所以不是通道层坏了,是 rdpclip 那边不认。
                var caps = RdpCliprdr.ReadCapabilities(msg.Data);
                lock (_clipLock)
                {
                    _clipServerLongNames = (caps.GeneralFlags & RdpCliprdr.CapUseLongFormatNames) != 0;
                    _clipServerGeneralFlags = caps.GeneralFlags;
                    // 服务端重启了这路通道(重激活也会再来一次),能力集和格式表都得重新报。
                    _clipCapsSent = false;
                    _localClipOffered = false;
                }
                // 通道重来一轮,上一轮没取完的文件就作废了(半截文件留在临时目录,没人引用)。
                AbortClipFileFetch();
                _log($"RDP cliprdr 服务端能力集已到(能力集 version {caps.Version}," +
                    $"flags 0x{caps.GeneralFlags:X8},{(_clipServerLongNames ? "长" : "短")}格式名," +
                    $"本端{(UseLongFormatNames ? "跟随长名" : "用短名")})原文 {Convert.ToHexString(msg.Data)}");
                // 规范里没有「能力集收尾应答」这一步:2.2.1 的 msgType 表止于 0x000B,3.1.4 的
                // 初始化序列是「服务端 CAPS → 服务端 Monitor Ready → 本端 CAPS → 临时目录 → 格式表」。
                // 以前在这里回了一条自造的 0x0010,rdpclip 收到未知类型就把整条通道判坏,
                // 本端随后发的任何报文都不再被读(真机症状:一问三不回)。
                if (RdpDiagnostics.CliprdrSendWildCapsResponse)
                    SendCliprdr(RdpCliprdr.BuildCapsResponse(msg.Data));
                break;
            }

            case RdpCliprdr.MsgMonitorReady:
                // 第 2 步服务端报就绪;第 3 步本端回能力集;第 4 步本端回临时目录;第 5 步本端报格式表。
                // 第 5 步最关键 —— 服务端在这一刻"模仿一次本机的复制操作",逼客户端发
                // FORMAT_LIST,然后由**服务端**回 FORMAT_LIST_RESPONSE(第 6 步)。
                //
                // 这三条必须按规范 4.1.3/4.1.4/4.1.5 的顺序连着发:能力集 → 临时目录 → 格式表。
                // 顺序错了 rdpclip 会把后面的当坏报文丢掉,整条通道从此静默。
                _log("RDP cliprdr 服务端就绪通知(Monitor Ready),按规范回能力集 → 临时目录 → 格式表");
                lock (_clipLock)
                    _clipReady = true;
                SendClipCapabilities();
                SendTempDirectory();
                SendLocalFormatList();
                break;

            case RdpCliprdr.MsgFormatList:
            {
                // 远端复制了东西。先答应下来,再看它报的格式里有没有文本。
                SendCliprdr(RdpCliprdr.BuildFormatListResponse());
                // 长短名是能力集协商出来的,不看这条 PDU 的 msgFlags —— 那一位在 msgFlags 里
                // 是 CB_RESPONSE_FAIL,拿它判断会把长名表按短名读成垃圾。
                bool longNames;
                lock (_clipLock)
                    longNames = _clipServerLongNames && !CliprdrShortNames;
                var formats = RdpCliprdr.ReadFormats(msg.Data, longNames);
                // 远端复制了文件:格式表里有 FileGroupDescriptorW 就先走文件流程。
                // 文件复制的表里往往同时带 CF_HDROP/文本,清单才是文件流程的入口;
                // 没有清单才按老路子拿文本。
                if (TryStartClipFileFetch(formats))
                    break;
                if (TryPickRemoteClipFormat(formats, out var pick, out var pickId))
                {
                    _pendingRemoteFormat = pick;
                    SendCliprdr(RdpCliprdr.BuildFormatDataRequest(pickId));
                    _log($"RDP cliprdr 远端复制了 {formats.Length} 种格式,按 {pick} 去要内容");
                }
                else
                {
                    _log($"RDP cliprdr 远端复制的不是文本/图片/HTML(格式 id " +
                        string.Join(",", formats.Select(f => $"0x{f.Id:X}")) + "),这次不取");
                }
                break;
            }

            case RdpCliprdr.MsgFormatListResponse:
                // 本机报的格式表已被确认。远端要不要来取内容由它自己决定,这里没什么可做。
                // 但这一条必须打日志:它是「服务端到底收不收我们那份格式表」唯一的凭据。
                _log((msg.MsgFlags & RdpCliprdr.ResponseOk) != 0
                    ? "RDP cliprdr 服务端已收下本机格式表(OK)"
                    : $"RDP cliprdr 服务端拒了本机格式表(flags 0x{msg.MsgFlags:X})");
                break;

            case RdpCliprdr.MsgFormatDataRequest:
            {
                // 远端来取本机内容。先验文件那两种格式(清单/内容流),都不是才落到文本。
                RdpCliprdr.TryReadRequestedFormat(msg.Data, out var requested, out var streamId);
                if (TryServeClipFileRequest(requested, streamId))
                    break;

                if (requested is RdpClipFormats.CfDib or RdpClipFormats.CfDibV5)
                {
                    byte[]? localDib;
                    lock (_clipLock)
                        localDib = _localClipDib;
                    if (localDib is null)
                    {
                        SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
                        _log("RDP cliprdr 远端要位图,本机此刻没有位图,回 FAIL");
                        break;
                    }
                    SendCliprdr(RdpCliprdr.BuildFormatDataResponse(localDib));
                    _log($"RDP cliprdr 已把本机位图交给远端({localDib.Length} 字节)");
                    break;
                }

                if (requested == RdpClipFormats.IdHtmlFormat)
                {
                    string? localHtml;
                    lock (_clipLock)
                        localHtml = _localClipHtml;
                    if (localHtml is null)
                    {
                        SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
                        _log("RDP cliprdr 远端要 HTML,本机此刻没有 HTML,回 FAIL");
                        break;
                    }
                    var encoded = RdpClipFormats.EncodeHtml(localHtml);
                    SendCliprdr(RdpCliprdr.BuildFormatDataResponse(encoded));
                    _log($"RDP cliprdr 已把本机 HTML 交给远端({localHtml.Length} 字 / {encoded.Length} 字节)");
                    break;
                }

                // 文本在 UI 线程复制时就存了一份,这里直接回,不回头问 UI。
                string? text;
                lock (_clipLock)
                    text = requested == RdpCliprdr.CfUnicodeText ? _localClipText : null;

                if (text is null)
                {
                    SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
                    _log($"RDP cliprdr 远端要格式 0x{requested:X},本机没有可给的文本");
                    break;
                }

                var content = RdpCliprdr.EncodeUnicodeText(text);
                SendCliprdr(RdpCliprdr.BuildFormatDataResponse(content));
                _log($"RDP cliprdr 已把本机文本交给远端({text.Length} 字 / {content.Length} 字节)");
                break;
            }

            case RdpCliprdr.MsgFormatDataResponse:
            {
                // 本轮在等远端的文件清单或内容流(文件流程),这条应答归那边处置。
                if (HandleClipFileDataResponse(msg))
                    break;

                if (_pendingRemoteFormat is RemoteClipFormat.Html or RemoteClipFormat.Dib)
                {
                    var kind = _pendingRemoteFormat;
                    _pendingRemoteFormat = RemoteClipFormat.None;
                    if ((msg.MsgFlags & RdpCliprdr.ResponseOk) == 0)
                    {
                        _log($"RDP cliprdr 远端没有给出 {kind} 内容(flags 0x{msg.MsgFlags:X}, {msg.Data.Length} 字节)");
                        break;
                    }
                    if (kind == RemoteClipFormat.Html)
                    {
                        var html = RdpClipFormats.DecodeHtml(msg.Data);
                        lock (_clipLock)
                            _lastRemoteClipHtml = html;
                        _log($"RDP cliprdr 取回远端 HTML({html.Length} 字 / {msg.Data.Length} 字节)");
                        ClipboardHtmlFromRemote?.Invoke(html);
                    }
                    else
                    {
                        var dib = msg.Data;
                        lock (_clipLock)
                            _lastRemoteClipDib = dib;
                        _log($"RDP cliprdr 取回远端位图({dib.Length} 字节)");
                        ClipboardImageFromRemote?.Invoke(dib);
                    }
                    break;
                }

                _pendingRemoteFormat = RemoteClipFormat.None;

                // 内容段就是剪贴板数据本身:前面不接格式 id、也不接长度。
                if ((msg.MsgFlags & RdpCliprdr.ResponseOk) == 0 || msg.Data.Length < 2)
                {
                    _log($"RDP cliprdr 远端没有给出可用的文本(flags 0x{msg.MsgFlags:X}, " +
                        $"{msg.Data.Length} 字节)");
                    break;
                }

                var text = RdpCliprdr.DecodeUnicodeText(msg.Data);
                lock (_clipLock)
                    _lastRemoteClipText = text;
                _log($"RDP cliprdr 取回远端文本({text.Length} 字 / {msg.Data.Length} 字节)");
                ClipboardFromRemote?.Invoke(text);
                break;
            }

            case RdpCliprdr.MsgFileContentsRequest:
                // 远端在按块取本机提供的文件(长格式名模式下的常规取法)。
                HandleClipFileContentsRequest(msg);
                break;

            case RdpCliprdr.MsgFileContentsResponse:
                // 本轮取回远端文件的一块内容。
                HandleClipFileContentsResponse(msg);
                break;

            default:
                _log($"RDP cliprdr 报文类型 0x{msg.MsgType:X4} 暂不支持({msg.Data.Length} 字节): " +
                    Convert.ToHexString(msg.Data.AsSpan(0, Math.Min(32, msg.Data.Length))));
                break;
        }
    }

    /// <summary>本端能力通告。一条会话发一次;发不出去也不算错(通道没开就跳过)。</summary>
    /// <param name="ownIntent">
    /// true = 抢先报(服务端能力集还没到),这时只能按本端自己的意愿摆 —— 系统自带远程桌面也是这么做的,
    /// 它发能力集时同样不知道服务端开没开长名。false = 服务端报过了,按协商结果跟随。
    /// </param>
    private void SendClipCapabilities(bool ownIntent = false)
    {
        if (_clipCapsSent || _cliprdrChannel is null)
            return;

        _clipCapsSent = true;
        // 长短名这一位必须和 SendLocalFormatList 的实际摆法一致:通告短名却发长名格式表,
        // 服务端的 rdpclip 读不动那份表,连 FORMAT_LIST_RESPONSE 都不给(真机上栽在这儿)。
        bool longNames;
        lock (_clipLock)
            longNames = ownIntent
                ? !CliprdrShortNames
                : _clipServerLongNames && !CliprdrShortNames;

        _log($"RDP cliprdr 本端能力集已发出(文本 + 文件,{(longNames ? "长" : "短")}格式名)");
        uint? mirrorFlags = null, mirrorVersion = null;
        if (RdpDiagnostics.CliprdrMirrorServerCaps)
        {
            lock (_clipLock)
            {
                mirrorFlags = _clipServerGeneralFlags;
                mirrorVersion = RdpCliprdr.CapsVersionLongNames;
            }
            _log($"RDP cliprdr 能力集按镜像服务端摆:version 0x{mirrorVersion:X8} flags 0x{mirrorFlags:X8}");
        }

        SendCliprdr(RdpCliprdr.BuildCapabilities(longNames, mirrorVersion, mirrorFlags));
    }

    /// <summary>
    /// 报本机临时目录(初始化第 4 步,收到 Monitor Ready 之后)。纯文本用不上它,
    /// 但文件剪贴板的初始化少不了 —— 而且少了这一条就不是一份完整的能力协商,
    /// rdpclip 会一直挂在"还没初始化完"。
    /// </summary>
    private void SendTempDirectory()
    {
        if (_cliprdrChannel is null || SkipTempDirectory)
            return;

        _log($"RDP cliprdr 本机临时目录已报出({Path.GetTempPath()})");
        SendCliprdr(RdpCliprdr.BuildTempDirectory(Path.GetTempPath()));
    }

    /// <summary>
    /// 诊断开关:不发临时目录那条报文。它只服务文件剪贴板,纯文本用不上,但我们现在发的是
    /// 定长 520 字节,而 FreeRDP 发的是变长字符串 —— 摆法有两种。它要是被 rdpclip 判成坏报文,
    /// 紧随其后的格式表和数据请求会跟着一起被吞,看上去就像「整条通道哑了」。
    /// </summary>
    public bool SkipTempDirectory { get; set; }

    /// <summary>
    /// 诊断用:不经状态机,直接把一条 cliprdr 报文丢到通道上。
    ///
    /// 用来给"服务端到底收不收得到"做主动探测 —— FORMAT_DATA_REQUEST 是这套协议里唯一
    /// **对端必有回应**的报文(有内容回 CB_RESPONSE_OK、没内容也得回 CB_RESPONSE_FAIL),
    /// 拿它当 ping:收到 FAIL 就说明字节能到、rdpclip 活着,问题只在上层的格式表;
    /// 连 FAIL 都没有才是通道层没通。别在产品路径上用。
    /// </summary>
    public void SendCliprdrProbe(byte[] pdu) => SendCliprdr(pdu);

    /// <summary>
    /// 诊断开关:把一条 cliprdr 报文投到**指定的任意通道号**上,不走状态机。
    ///
    /// 加它的原因很具体:往 1005 灌 800 条报文,服务端 rdpclip 的 CPU 一个字节没动
    /// (0.546875 → 0.546875),而同一套发送函数在 1004(rdpdr)上是服务端会解析、会逐台
    /// 回执的 —— 也就是说我们写到 1005 的字节没被投递给 rdpclip。剩下的唯一解释是
    /// 服务端用来收 cliprdr 客户端数据的通道号不是 1005(它往 1005 发给我们,却从另一个
    /// 号码收)。拿这个接口把候选号码逐个灌一遍,看 rdpclip 的 CPU 在哪一次跳,就能定位。
    /// </summary>
    public void SendChannelProbe(ushort channel, byte[] pdu) => SendChannelData(channel, pdu);

    /// <summary>
    /// 诊断开关:让本端对 cliprdr 通道彻底闭嘴(连能力集、临时目录、格式表都不发)。
    /// 用来把「服务端会不会主动推 FORMAT_LIST」这一条单独拿出来验,别和我们的发送混在一起。
    /// </summary>
    public bool MuteCliprdr { get; set; }

    /// <summary>
    /// 诊断开关:把服务端落到静态虚拟通道上的每一段数据,在**攒分片之前**原样记一行
    /// (通道名、字节数、CHANNEL_PDU_HEADER 的 total/flags、头 24 字节十六进制)。
    ///
    /// 加它的原因很具体:此前所有「服务端没回 cliprdr」的结论都建立在状态机日志上,
    /// 而 <see cref="Reassemble"/> 没攒到 LAST 时是静默返回 false 的 —— 分片丢了一段、
    /// 通道号认错、flags 不合,表现出来全都是「什么都没收到」。只有看到攒片之前的原始字节,
    /// 才能把「服务端根本没发」和「发了但我们自己丢在入站路上」这两件事分开。
    /// rdpdr 那条太吵(一次连接几十条 I/O 请求),不在转储范围里。
    /// </summary>
    public bool DumpChannelData { get; set; }

    /// <summary>
    /// 强制用短格式名(能力集里不报 CB_USE_LONG_FORMAT_NAMES、格式表按 36 字节定长槽)。
    ///
    /// 长名那份的每一条是「id(4) + UTF-16 名 + NUL」,标准格式没有名字,一条就只有 6 字节;
    /// 短名那份是定长 36 字节。两种摆法 rdpclip 读法不同 —— 通告长名却按变长发,只要有一处
    /// 对不上,它把后面几条读错位就当坏表,连 FORMAT_LIST_RESPONSE 都不回。短名是这套协议
    /// 最老也最经打的摆法(Windows 2003 时代的老客户端就这么发),所以留个开关做对照。
    /// </summary>
    public bool CliprdrShortNames { get; set; }

    /// <summary>
    /// 本端实际采用的格式名摆法。服务端报长名才跟着用长名,强制短名的开关一开就一律短名 ——
    /// 能力集、格式表、读对端格式表三处必须用同一个值,否则又会一边长一边短。
    /// </summary>
    private bool UseLongFormatNames
    {
        get
        {
            lock (_clipLock)
                return _clipServerLongNames && !CliprdrShortNames;
        }
    }

    /// <summary>把本机剪贴板里的文本交给远端。老路子,等价于只报文本不报文件。</summary>
    public void OfferClipboardText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        OfferClipboard(text, null);
    }
    
    /// <summary>
    /// 把本机剪贴板的文本与文件清单(CF_HDROP)一起交给远端。UI 在剪贴板变更通知里调用,线程不定。
    /// 文件和文本同时存在时两种都报进格式表,远端挑哪种用哪种;清单以这次快照为准。
    /// </summary>
    public void OfferClipboard(string text, IReadOnlyList<string>? files) =>
        OfferClipboard(text, files, null, null);

    /// <summary>
    /// 把本机剪贴板的文本、文件清单(CF_HDROP)、位图(CF_DIB)与 HTML 一起交给远端。
    /// 都为空时不算一次变更;远端按自己支持的格式来取。
    /// </summary>
    public void OfferClipboard(string text, IReadOnlyList<string>? files, byte[]? dib, string? html)
    {
        if (_disposed || !_clipboardEnabled)
            return;

        string[]? fileArr = files is { Count: > 0 } ? files.ToArray() : null;
        var dibArr = dib is { Length: > 0 } ? dib : null;
        var htmlText = string.IsNullOrEmpty(html) ? null : html;
        if (string.IsNullOrEmpty(text) && fileArr is null && dibArr is null && htmlText is null)
            return;

        lock (_clipLock)
        {
            // 刚从远端取回的内容又回到本机剪贴板(写本机剪贴板必然触发一次变更通知),
            // 再报给远端就成了两边来回弹,这里直接认了不报。
            if (fileArr is null && text == _lastRemoteClipText &&
                SameBytes(dibArr, _lastRemoteClipDib) &&
                string.Equals(htmlText ?? "", _lastRemoteClipHtml ?? "", StringComparison.Ordinal))
                return;
            if (fileArr is not null && SameFiles(fileArr, _lastRemoteClipFiles))
                return;

            if (string.Equals(text ?? "", _localClipText ?? "", StringComparison.Ordinal) &&
                SameFiles(fileArr, _localClipFiles) &&
                SameBytes(dibArr, _localClipDib) &&
                string.Equals(htmlText ?? "", _localClipHtml ?? "", StringComparison.Ordinal) &&
                _localClipOffered)
                return;

            _localClipText = string.IsNullOrEmpty(text) ? null : text;
            _localClipFiles = fileArr;
            _localClipDib = dibArr;
            _localClipHtml = htmlText;
            _localClipOffered = false;
        }

        SendLocalFormatList();
    }

    private static bool SameBytes(byte[]? a, byte[]? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.Length != b.Length)
            return false;
        return a.AsSpan().SequenceEqual(b);
    }

    /// <summary>从远端格式表里挑本端能接的一种,优先级:HTML → 位图 → 文本。</summary>
    private static bool TryPickRemoteClipFormat(RdpCliprdr.Format[] formats, out RemoteClipFormat pick, out uint id)
    {
        pick = RemoteClipFormat.None;
        id = 0;

        foreach (var f in formats)
        {
            if (f.Name is not null && f.Name.Equals(RdpClipFormats.FormatHtml, StringComparison.OrdinalIgnoreCase))
            {
                pick = RemoteClipFormat.Html;
                id = f.Id;
                return true;
            }
        }

        foreach (var f in formats)
        {
            if (f.Id == RdpClipFormats.CfDib)
            {
                pick = RemoteClipFormat.Dib;
                id = f.Id;
                return true;
            }
        }

        if (RdpCliprdr.WantsText(formats))
        {
            pick = RemoteClipFormat.Text;
            id = RdpCliprdr.CfUnicodeText;
            return true;
        }

        return false;
    }

    
    /// <summary>两份路径清单是否一模一样(回环判断用,大小写不敏感)。</summary>
    private static bool SameFiles(string[]? a, string[]? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++)
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    /// <summary>
    /// 把本机格式表报出去(初始化第 5 步,也是本机剪贴板变了之后的那一次通告)。
    ///
    /// 服务端能力集还没落地、或者还没收到就绪通知,一律不发 —— 早发它不认。
    /// 本机没有内容也要发,发一份空表:这一步是初始化收尾的那句话,憋着不说,
    /// 服务端的 rdpclip 就一直停在"还没初始化完",此后远端再怎么复制都不发格式表。
    /// 文本报 CF_UNICODETEXT;文件报 FileGroupDescriptorW + FileContents ——
    /// 长名下一条 FileContents 靠流号分文件,短名下每个文件各占一条 id 递增的条目。
    /// </summary>
    private void SendLocalFormatList()
    {
        if (_cliprdrChannel is null)
            return;

        string? text;
        string[]? files;
        byte[]? dib;
        string? html;
        var longNames = false;
        lock (_clipLock)
        {
            if (!_clipReady || _localClipOffered)
                return;
            _localClipOffered = true;
            text = _localClipText;
            files = _localClipFiles;
            dib = _localClipDib;
            html = _localClipHtml;
            longNames = _clipServerLongNames && !CliprdrShortNames;
        }

        var formats = new List<RdpCliprdr.Format>();
        if (!string.IsNullOrEmpty(text))
            formats.Add(new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null));
        if (dib is { Length: > 0 })
            formats.Add(new RdpCliprdr.Format(RdpClipFormats.CfDib, null));
        if (!string.IsNullOrEmpty(html))
            formats.Add(new RdpCliprdr.Format(RdpClipFormats.IdHtmlFormat, RdpClipFormats.FormatHtml));
        if (files is { Length: > 0 })
        {
            formats.Add(new RdpCliprdr.Format(RdpClipFiles.IdFileGroupDescriptor,
                RdpClipFiles.FormatFileGroupDescriptor));
            if (longNames)
            {
                formats.Add(new RdpCliprdr.Format(RdpClipFiles.IdFileContentsBase,
                    RdpClipFiles.FormatFileContents));
            }
            else
            {
                var n = Math.Min(files.Length, MaxClipOfferedFiles);
                for (var i = 0; i < n; i++)
                    formats.Add(new RdpCliprdr.Format(RdpClipFiles.IdFileContentsBase + (uint)i,
                        RdpClipFiles.FormatFileContents));
            }

            // 一并报「首选放置效果」,和 Windows rdpclip 的做法一致:对方的资源管理器
            // 靠它判断这次粘贴是「复制」还是「移动」。只报 COPY,绝不报 MOVE ——
            // 报 MOVE 的话远端会把原文件挪走,用户复制一次就变成了移动。
            if (RdpDiagnostics.ClipOfferDropEffect)
                formats.Add(new RdpCliprdr.Format(RdpClipFiles.IdPreferredDropEffect,
                    RdpClipFiles.FormatPreferredDropEffect));
        }

        _log($"RDP cliprdr 本机格式表已报出({(formats.Count == 0 ? "本机无内容,空表" : string.Join("+", formats.Select(f => f.Name ?? $"0x{f.Id:X}")))}," +
            $"{(longNames ? "长" : "短")}格式名)");
        SendCliprdr(RdpCliprdr.BuildFormatList(longNames, formats.ToArray()));
    }

    private void SendCliprdr(byte[] pdu)
    {
        // 诊断开关:静默客户端。用来做基线对照 —— 本端一个字都不发,只看服务端会不会主动
        // 推格式表。它推,说明收的方向本来是通的、问题出在我们发的东西上;它不推,问题在更底层。
        if (MuteCliprdr)
        {
            _log($"RDP cliprdr(静默模式)本应发出 {RdpCliprdr.Describe(pdu)}");
            return;
        }

        if (_cliprdrChannel is not { } channel)
        {
            _log("RDP cliprdr 通道没开,这条报文发不出去");
            return;
        }

        // 出口原文必须看得见:「对端收了但不回话」这种半通状态,只有拿实际字节才能分清
        // 是我们摆错了、还是通道号/分帧不对。
        try
        {
            _log($"RDP cliprdr → 通道 {channel} {RdpCliprdr.Describe(pdu)} 全文 {Convert.ToHexString(pdu)}");
            SendChannelData(channel, pdu);
        }
        catch (Exception ex)
        {
            _log($"RDP cliprdr 发送失败: {ex.Message}");
        }
    }

    // ---- cliprdr:剪贴板文件(MS-RDPECLIP 2.2.5)----

    /// <summary>取远端文件时一次要多少字节。通道层分片是另一回事,这只是协议层"一问一答"的节奏。</summary>
    private const int ClipFetchChunk = 64 * 1024;

    /// <summary>"整个文件一把给"这类应答的上限。超了如实回 FAIL,不试图一口吞下几 GB。</summary>
    private const long ClipWholeFileLimit = 64L * 1024 * 1024;

    /// <summary>短名模式下一条 FileContents 占一格格式表,能报出去的文件条数上限。</summary>
    private const int MaxClipOfferedFiles = 1024;

    /// <summary>
    /// 远端格式表里若有 FileGroupDescriptorW,记下内容流的对号关系、先去要清单本体;
    /// 没有就返回 false 让文本流程继续。上一轮没取完的文件直接作废(用户又复制了一次)。
    /// 格式名大小写不敏感地对,老实现的 CFSample* 别名也认。
    /// </summary>
    private bool TryStartClipFileFetch(RdpCliprdr.Format[] formats)
    {
        uint descId = 0;
        var contentIds = new List<uint>();
        foreach (var f in formats)
        {
            var name = f.Name;
            if (name is null)
                continue;
            if (name.Equals(RdpClipFiles.FormatFileGroupDescriptor, StringComparison.OrdinalIgnoreCase) ||
                name.Equals("FileGroupDescriptor", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("CFSampleFileDescriptor", StringComparison.OrdinalIgnoreCase))
                descId = f.Id;
            else if (name.Equals(RdpClipFiles.FormatFileContents, StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("CFSampleFileContents", StringComparison.OrdinalIgnoreCase))
                contentIds.Add(f.Id);
        }

        if (descId == 0)
            return false;

        AbortClipFileFetch();
        _pendingRemoteFormat = RemoteClipFormat.None;
        _clipFetchContentIds = contentIds.ToArray();
        _clipFetchPhase = ClipFetchPhase.AwaitingDescriptor;
        SendCliprdr(RdpCliprdr.BuildFormatDataRequest(descId));
        _log($"RDP cliprdr 远端复制了文件(内容流格式 {contentIds.Count} 条),先要文件清单");
        return true;
    }

    /// <summary>
    /// 文件流程占用的 FORMAT_DATA_RESPONSE:要么是在等清单,要么(短名模式)是在等
    /// 整个文件的内容。都不归它管时返回 false,让文本流程照旧处置。
    /// </summary>
    private bool HandleClipFileDataResponse(RdpCliprdr.Pdu msg)
    {
        if (_clipFetchPhase == ClipFetchPhase.AwaitingDescriptor)
        {
            _clipFetchPhase = ClipFetchPhase.Idle;
            if ((msg.MsgFlags & RdpCliprdr.ResponseOk) == 0)
            {
                _log("RDP cliprdr 远端没给文件清单(FAIL),这次文件取回作废");
                return true;
            }

            var items = RdpClipFiles.ParseFileGroupDescriptor(msg.Data);
            if (items.Length == 0)
            {
                _log($"RDP cliprdr 文件清单解不出来({msg.Data.Length} 字节,不是 cItems+n×588 的摆法),这次文件取回作废");
                return true;
            }

            BeginClipFileFetch(items);
            return true;
        }

        if (_clipFetchPhase == ClipFetchPhase.Running && !UseLongFormatNames)
        {
            // 短名模式:一条 FORMAT_DATA_RESPONSE 的正文就是整个流。
            if ((msg.MsgFlags & RdpCliprdr.ResponseOk) == 0)
                _log($"RDP cliprdr 远端没给流 {_clipFetchIndex} 的内容(FAIL),跳过");
            else
            {
                WriteClipFetchChunk(0, msg.Data);
                _clipFetchPos = (ulong)msg.Data.Length;
            }
            CompleteClipFetchStream();
            return true;
        }

        // 长名模式下取内容走 FILECONTENTS_REQUEST(0x0009 应答),这里不该再见到文本以外的东西。
        return _clipFetchPhase == ClipFetchPhase.Running;
    }

    /// <summary>清单落地:建临时目录、把相对名字逐段消毒去重,然后从第一条流开始取。</summary>
    private void BeginClipFileFetch(RdpClipFiles.Descriptor[] items)
    {
        _clipFetchItems = items;
        _clipFetchDir = Path.Combine(Path.GetTempPath(), "TalosRdpClip",
            DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(_clipFetchDir);
            CleanupStaleClipDirs();
        }
        catch (Exception ex)
        {
            _log($"RDP cliprdr 文件取回临时目录建不起来({_clipFetchDir}):{ex.Message},这次文件取回作废");
            return;
        }

        _clipFetchPaths = new string[items.Length];
        _clipFetchRelPaths = new string[items.Length];
        var top = new List<int>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Length; i++)
        {
            var rel = RdpClipFiles.SafeRelativePath(items[i].FileName);
            var candidate = rel;
            for (var n = 2; !used.Add(candidate); n++)
            {
                var dir = Path.GetDirectoryName(rel);
                var file = Path.GetFileName(rel);
                var ext = Path.GetExtension(file);
                var stem = ext.Length > 0 ? file[..^ext.Length] : file;
                var renamed = $"{stem}-{n}{ext}";
                candidate = string.IsNullOrEmpty(dir) ? renamed : Path.Combine(dir, renamed);
            }
            _clipFetchRelPaths[i] = candidate;
            _clipFetchPaths[i] = Path.Combine(_clipFetchDir, candidate);
            if (!candidate.Contains('\\') && !candidate.Contains('/'))
                top.Add(i);
        }
        _clipFetchTopLevel = top.ToArray();

        _log($"RDP cliprdr 远端文件 {items.Length} 条,开始取回 {_clipFetchDir}");
        _clipFetchPhase = ClipFetchPhase.Running;
        _clipFetchIndex = -1;
        _clipFetchPos = 0;
        AdvanceClipFetch();
    }


    /// <summary>推进到下一条流:目录就地建好,文件先建父目录再开句柄发内容请求。取完了就收口交给本机剪贴板。</summary>
    private void AdvanceClipFetch()
    {
        CloseClipFetchStream();

        while (true)
        {
            _clipFetchIndex++;
            _clipFetchPos = 0;
            if (_clipFetchIndex >= _clipFetchItems.Length)
            {
                FinishClipFileFetch();
                return;
            }

            var item = _clipFetchItems[_clipFetchIndex];
            var path = _clipFetchPaths[_clipFetchIndex];
            if ((item.Attributes & RdpClipFiles.FileAttributeDirectory) != 0)
            {
                // 目录(含子目录)就地建好,内容由清单里后续的文件条目逐条取。
                try
                {
                    Directory.CreateDirectory(path);
                    ReportClipFetchProgress(item.FileName);
                    _log($"RDP cliprdr 已建目录:{_clipFetchRelPaths[_clipFetchIndex]}");
                }
                catch (Exception ex)
                {
                    _log($"RDP cliprdr 建目录 {_clipFetchRelPaths[_clipFetchIndex]} 失败:{ex.Message}");
                }
                continue;
            }

            // 短名模式先在格式表里对好号;对不上的直接记缺,不开干等的句柄。
            if (!UseLongFormatNames &&
                (_clipFetchIndex >= _clipFetchContentIds.Length || _clipFetchContentIds[_clipFetchIndex] == 0))
            {
                _log($"RDP cliprdr 流 {_clipFetchIndex}({item.FileName})在格式表里没有对应的 FileContents,跳过");
                continue;
            }

            try
            {
                var parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                _clipFetchStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            }
            catch (Exception ex)
            {
                _log($"RDP cliprdr 建不出文件 {_clipFetchRelPaths[_clipFetchIndex]}:{ex.Message},跳过");
                continue;
            }

            ReportClipFetchProgress(item.FileName);
            RequestClipFetchChunk();
            return;
        }
    }

    private void ReportClipFetchProgress(string name)
    {
        if (_clipFetchItems.Length == 0)
            return;
        var done = Math.Clamp(_clipFetchIndex, 0, _clipFetchItems.Length);
        ClipboardFetchProgress?.Invoke(done, _clipFetchItems.Length, name);
    }


    /// <summary>对当前流发一次内容请求:长名走分块 FILECONTENTS,短名按格式 id 要整个文件。</summary>
    private void RequestClipFetchChunk()
    {
        if (UseLongFormatNames)
        {
            // 流号用下标兼做对号(应答只回这一个字段),lindex 才是"第几个文件"。
            SendCliprdr(RdpClipFiles.BuildFileContentsRangeRequest(
                (uint)_clipFetchIndex, _clipFetchIndex, _clipFetchPos, ClipFetchChunk));
            return;
        }

        SendCliprdr(RdpCliprdr.BuildFormatDataRequest(_clipFetchContentIds[_clipFetchIndex]));
    }

    /// <summary>当前流取完(成功或记缺),写一笔流水账再推进。由接收线程调用。</summary>
    private void CompleteClipFetchStream()
    {
        if (_clipFetchIndex >= 0 && _clipFetchIndex < _clipFetchItems.Length && _clipFetchStream is not null)
            _log($"RDP cliprdr 流 {_clipFetchIndex}({_clipFetchItems[_clipFetchIndex].FileName})已写入 {_clipFetchPos} 字节");
        AdvanceClipFetch();
    }

    private void WriteClipFetchChunk(ulong position, byte[] data)
    {
        if (_clipFetchStream is not { } fs || data.Length == 0)
            return;
        try
        {
            fs.Seek((long)position, SeekOrigin.Begin);
            fs.Write(data, 0, data.Length);
        }
        catch (Exception ex)
        {
            _log($"RDP cliprdr 写文件块失败(偏移 {position}):{ex.Message}");
        }
    }

    /// <summary>全部流收口:把落盘成功的顶层条目交给本机剪贴板,回环标记同步存下。</summary>
    private void FinishClipFileFetch()
    {
        _clipFetchPhase = ClipFetchPhase.Idle;

        CloseClipFetchStream();

        var total = _clipFetchItems.Length;
        var all = _clipFetchTopLevel
            .Select(i => _clipFetchPaths[i])
            .Where(p => File.Exists(p) || Directory.Exists(p))
            .ToArray();
        _clipFetchItems = [];
        _clipFetchPaths = [];
        _clipFetchRelPaths = [];
        _clipFetchTopLevel = [];
        _clipFetchContentIds = [];
        _clipFetchDir = "";
        ClipboardFetchProgress?.Invoke(total, total, "");
        if (all.Length == 0)
        {
            _log("RDP cliprdr 文件取回结束,但一个都没落盘成功,本机剪贴板不动");
            return;
        }

        lock (_clipLock)
            _lastRemoteClipFiles = all;
        _log($"RDP cliprdr 已取回 {all.Length} 个顶层条目,写入本机剪贴板");
        ClipboardFilesFromRemote?.Invoke(all);
    }

    /// <summary>中断本轮取回:关句柄,并把半截的临时目录整个删掉,不留垃圾。</summary>
    private void AbortClipFileFetch()
    {
        if (_clipFetchPhase == ClipFetchPhase.Idle)
            return;
        _log("RDP cliprdr 上一轮文件取回被打断,作废");
        _clipFetchPhase = ClipFetchPhase.Idle;
        CloseClipFetchStream();
        var dir = _clipFetchDir;
        _clipFetchDir = "";
        _clipFetchItems = [];
        _clipFetchPaths = [];
        _clipFetchRelPaths = [];
        _clipFetchTopLevel = [];
        _clipFetchContentIds = [];
        DeleteTempDir(dir);
    }

    private void DeleteTempDir(string dir)
    {
        if (string.IsNullOrEmpty(dir))
            return;
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            _log($"RDP cliprdr 清理临时目录失败({dir}):{ex.Message}");
        }
    }

    /// <summary>启动新一轮取回前顺手清掉一天以前留下的旧临时目录(上次异常退出的残渣)。</summary>
    private void CleanupStaleClipDirs()
    {
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "TalosRdpClip");
            if (!Directory.Exists(root))
                return;
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (Directory.GetCreationTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // 正被别的会话用着/删不动都跳过,下一轮再说。
                }
            }
        }
        catch
        {
            // 清理是锦上添花,失败不影响取回。
        }
    }

    private void CloseClipFetchStream()
    {
        try
        {
            _clipFetchStream?.Dispose();
        }
        catch
        {
            // 关句柄失败不影响后续
        }
        _clipFetchStream = null;
    }

    /// <summary>
    /// 应答远端对我们报过的文件格式的 FORMAT_DATA_REQUEST。认出是文件流程返回 true
    /// (给不给得出内容都算 —— 给不出时内部已经如实回了 FAIL);确定不是才返回 false 走文本。
    /// </summary>
    private bool TryServeClipFileRequest(uint requested, uint streamId)
    {
        string[]? files;
        lock (_clipLock)
            files = _localClipFiles;

        // 文件报出时这两条格式 id 固定是 0xC001 / 0xC002+,本机快照清掉了也不能让请求落进文本分支。
        if (requested == RdpClipFiles.IdFileGroupDescriptor)
        {
            if (files is not { Length: > 0 })
            {
                SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
                _log("RDP cliprdr 远端要文件清单,但本机此刻没有报出的文件,回 FAIL");
                return true;
            }

            var (descriptor, paths, fresh) = EnsureLocalClipDescriptor(files);
            lock (_clipLock)
                _clipServedPaths = paths;
            SendCliprdr(descriptor);
            // 远端会反复来要同一份清单,只把第一回报上来,免得日志被同一个动作刷满。
            if (fresh)
                _log($"RDP cliprdr 已把本机文件清单交给远端({paths.Length} 条)");
            return true;
        }

        if (requested >= RdpClipFiles.IdFileContentsBase &&
            requested < RdpClipFiles.IdFileContentsBase + MaxClipOfferedFiles)
        {
            // 长名一条 FileContents 靠流号分文件;短名每文件一条,靠 id 对号。
            var index = UseLongFormatNames ? (int)streamId : (int)(requested - RdpClipFiles.IdFileContentsBase);
            ServeWholeClipFile(files, index);
            return true;
        }

        // 「首选放置效果」:内容是一个 4 字节 DWORD。只回 COPY —— 回 MOVE 的话
        // 远端会把原文件挪走,用户复制一次就变成了移动。
        if (requested == RdpClipFiles.IdPreferredDropEffect)
        {
            var effect = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(effect, RdpClipFiles.DropEffectCopy);
            SendCliprdr(RdpCliprdr.BuildFormatDataResponse(effect));
            return true;
        }

        return false;
    }

    /// <summary>
    /// 取当前这份文件清单对应的 FILEGROUPDESCRIPTORW 应答。已经算过就原样给回去 ——
    /// 远端对同一份清单会来回要很多次,每次重算既慢又会随文件变动漂移。
    /// 第三个返回值表示这次是不是新算的(日志只在新算时打一条)。
    /// </summary>
    private (byte[] Descriptor, string[] Paths, bool Fresh) EnsureLocalClipDescriptor(string[] files)
    {
        lock (_clipLock)
        {
            if (_localClipDescriptor is not null && SameFiles(files, _localClipDescriptorFor))
            {
                _localClipDescriptorAsks++;
                return (_localClipDescriptor, _localClipDescriptorPaths!, false);
            }
        }

        // 算的过程不占锁:目录里条数多的时候要把每个都 stat 一遍。
        var paths = new List<string>(files.Length);
        var items = DescribeLocalClipFiles(files, paths);
        var descriptor = RdpClipFiles.BuildFileGroupDescriptorResponse(items);
        var pathArr = paths.ToArray();
        var staleAsks = 0;

        lock (_clipLock)
        {
            // 另一个线程可能刚算完同一份,认它的。
            if (_localClipDescriptor is not null && SameFiles(files, _localClipDescriptorFor))
            {
                _localClipDescriptorAsks++;
                return (_localClipDescriptor, _localClipDescriptorPaths!, false);
            }

            staleAsks = _localClipDescriptorFor is null ? 0 : _localClipDescriptorAsks;
            _localClipDescriptor = descriptor;
            _localClipDescriptorPaths = pathArr;
            _localClipDescriptorFor = files;
            _localClipDescriptorAsks = 1;
        }

        // 日志放到锁外卖(它往下走到 UI 回调,不能带着 _clipLock)。
        if (staleAsks > 1)
            _log($"RDP cliprdr 上一份文件清单被远端要了 {staleAsks} 次(已按快照原样重发)");

        return (descriptor, pathArr, true);
    }

    /// <summary>
    /// 把本机快照的路径装成 FILEDESCRIPTORW 清单。读不动(已删/没权限)的条目跳过并记一句。
    /// <paramref name="paths"/> 收下同一份清单里每个条目对应的本机路径 ——
    /// 远端之后按 lindex(清单下标)来取内容,两边必须同长同序。
    /// </summary>
    private RdpClipFiles.Descriptor[] DescribeLocalClipFiles(string[] files, List<string> paths)
    {
        var items = new List<RdpClipFiles.Descriptor>(files.Length);
        foreach (var path in files)
        {
            var name = Path.GetFileName(path.TrimEnd('\\', '/'));
            AddLocalClipEntry(path, string.IsNullOrEmpty(name) ? "file" : name, items, paths, depth: 0);
        }
        return items.ToArray();
    }

    /// <summary>
    /// 递归把一条本机路径装进清单:目录本身占一条(属性带 Directory),其下内容按
    /// 先序紧跟其后、名字写成 <c>目录\子项</c> 的相对路径。远端按 lindex 取内容时
    /// 目录条目给空流、文件条目给字节,两端顺序一致就能整棵目录树复制过去。
    /// </summary>
    private void AddLocalClipEntry(string path, string displayName, List<RdpClipFiles.Descriptor> items,
        List<string> paths, int depth)
    {
        if (items.Count >= MaxClipOfferedFiles)
            return;
        try
        {
            if (Directory.Exists(path))
            {
                var di = new DirectoryInfo(path);
                items.Add(new RdpClipFiles.Descriptor(displayName, RdpClipFiles.FileAttributeDirectory,
                    0, di.LastWriteTime.ToFileTime()));
                paths.Add(path);
                if (depth >= 16)
                    return;
                try
                {
                    foreach (var child in di.EnumerateFileSystemInfos()
                                 .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (items.Count >= MaxClipOfferedFiles)
                        {
                            _log($"RDP cliprdr 本机文件清单超过 {MaxClipOfferedFiles} 条上限,其余目录内容不再报");
                            break;
                        }
                        AddLocalClipEntry(child.FullName, displayName + "\\" + child.Name, items, paths, depth + 1);
                    }
                }
                catch (Exception ex)
                {
                    _log($"RDP cliprdr 枚举本机目录失败,跳过其内容:{path}({ex.Message})");
                }
                return;
            }

            var fi = new FileInfo(path);
            if (!fi.Exists)
            {
                _log($"RDP cliprdr 本机文件已不在清单里,不报进清单:{path}");
                return;
            }

            items.Add(new RdpClipFiles.Descriptor(displayName, (uint)fi.Attributes,
                (ulong)fi.Length, fi.LastWriteTime.ToFileTime()));
            paths.Add(path);
        }
        catch (Exception ex)
        {
            _log($"RDP cliprdr 读本机文件属性失败,不报进清单:{path}({ex.Message})");
        }
    }


    /// <summary>整个文件一把给(老式 FORMAT_DATA_REQUEST)。太大不给:宁远端改走分块,也不一口吞。</summary>
    private void ServeWholeClipFile(string[]? files, int index)
    {
        if (files is null || index < 0 || index >= files.Length)
        {
            SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
            _log($"RDP cliprdr 远端要文件流 {index},超出本机清单范围({files?.Length ?? 0} 条),回 FAIL");
            return;
        }

        var path = files[index];
        try
        {
            if (Directory.Exists(path))
            {
                SendCliprdr(RdpCliprdr.BuildFormatDataResponse([]));
                return;
            }

            var len = new FileInfo(path).Length;
            if (len > ClipWholeFileLimit)
            {
                SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
                _log($"RDP cliprdr 远端要整个 {Path.GetFileName(path)},但有 {len / 1024 / 1024}MB,超过 {ClipWholeFileLimit / 1024 / 1024}MB 上限,回 FAIL");
                return;
            }

            var content = File.ReadAllBytes(path);
            SendCliprdr(RdpCliprdr.BuildFormatDataResponse(content));
            _log($"RDP cliprdr 已把整个 {Path.GetFileName(path)} 交给远端({content.Length} 字节)");
        }
        catch (Exception ex)
        {
            SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
            _log($"RDP cliprdr 读不出 {Path.GetFileName(path)}:{ex.Message},回 FAIL");
        }
    }

    /// <summary>
    /// 远端按块取本机文件。请求里的 lindex 是**文件清单里的下标**(不是流号),
    /// 每次只碰一个请求块,大文件不吃内存。
    /// </summary>
    private void HandleClipFileContentsRequest(RdpCliprdr.Pdu msg)
    {
        if (!RdpClipFiles.TryReadFileContentsRequest(
                msg.Data, out var streamId, out var index, out var flags, out var position, out var count))
        {
            _log($"RDP cliprdr 文件内容请求正文不够({msg.Data.Length} 字节),丢弃");
            return;
        }

        string[]? paths;
        lock (_clipLock)
            paths = _clipServedPaths;
        if (paths is null || index < 0 || index >= paths.Length)
        {
            SendCliprdr(RdpClipFiles.BuildFileContentsFailure(streamId));
            _log($"RDP cliprdr 远端要第 {index} 个文件(标志 0x{flags:X},流 {streamId}),本机没有报出这一条,回 FAIL");
            return;
        }

        var path = paths[index];
        try
        {
            // 问大小:回 64 位大小。目录按空处理,协议里目录内容本来就是空的。
            if ((flags & RdpClipFiles.FileContentsSize) != 0)
            {
                var size = Directory.Exists(path) ? 0UL : (ulong)new FileInfo(path).Length;
                SendCliprdr(RdpClipFiles.BuildFileContentsSizeResponse(streamId, size));
                _log($"RDP cliprdr 远端问本机文件大小 {Path.GetFileName(path)} = {size} 字节");
                return;
            }

            if ((flags & RdpClipFiles.FileContentsRange) == 0)
            {
                SendCliprdr(RdpClipFiles.BuildFileContentsFailure(streamId));
                _log($"RDP cliprdr 远端要文件内容的标志 0x{flags:X} 不认识,回 FAIL");
                return;
            }

            // 对端要多少都行,本端一次最多给 1MB,免得一条应答把内存顶爆。
            count = Math.Min(count, 1024u * 1024);

            if (Directory.Exists(path))
            {
                SendCliprdr(RdpClipFiles.BuildFileContentsResponse(streamId, []));
                return;
            }

            if (position == 0)
                _log($"RDP cliprdr 远端开始分块取本机文件 {Path.GetFileName(path)}({new FileInfo(path).Length} 字节)");

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek((long)position, SeekOrigin.Begin);
            var buffer = new byte[count];
            var got = 0;
            while (got < buffer.Length)
            {
                var n = fs.Read(buffer, got, buffer.Length - got);
                if (n <= 0)
                    break;
                got += n;
            }
            SendCliprdr(RdpClipFiles.BuildFileContentsResponse(streamId,
                got == buffer.Length ? buffer : buffer[..got]));
        }
        catch (Exception ex)
        {
            SendCliprdr(RdpClipFiles.BuildFileContentsFailure(streamId));
            _log($"RDP cliprdr 分块读 {Path.GetFileName(path)} 偏移 {position} 失败:{ex.Message},回 FAIL");
        }
    }

    /// <summary>远端回的一块文件内容:写盘、推进偏移,取完一条流再换下一条。</summary>
    private void HandleClipFileContentsResponse(RdpCliprdr.Pdu msg)
    {
        if (_clipFetchPhase != ClipFetchPhase.Running || !UseLongFormatNames)
        {
            _log($"RDP cliprdr 收到文件内容应答但没有对应的在途取回(flags 0x{msg.MsgFlags:X}),丢弃");
            return;
        }

        if (!RdpClipFiles.TryReadFileContentsResponse(msg.Data, out var streamId, out var payload))
        {
            _log($"RDP cliprdr 文件内容应答读不出({msg.Data.Length} 字节),丢弃");
            return;
        }

        if (streamId != (uint)_clipFetchIndex)
        {
            _log($"RDP cliprdr 内容应答的流号 {streamId} 与在途的 {_clipFetchIndex} 对不上,丢弃");
            return;
        }

        if ((msg.MsgFlags & RdpCliprdr.ResponseOk) == 0)
        {
            _log($"RDP cliprdr 远端没给流 {streamId} 的内容(FAIL),跳过这条文件");
            CompleteClipFetchStream();
            return;
        }

        // 应答里不带偏移(只有流号 + 数据),给的就是我们上一次要的那一段。
        WriteClipFetchChunk(_clipFetchPos, payload);
        _clipFetchPos += (ulong)payload.Length;

        var size = _clipFetchItems[_clipFetchIndex].Size;
        if (payload.Length == 0 || payload.Length < ClipFetchChunk || (size > 0 && _clipFetchPos >= size))
            CompleteClipFetchStream();   // 短块 = 到头,规范允许服务端少给
        else
            RequestClipFetchChunk();
    }
}
