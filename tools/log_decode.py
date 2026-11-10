"""把被 Windows 控制台重定向过的日志还原成正常文本。

## 日志有三种形态

1. **正常 UTF-8** —— 直接写文件,带不带 BOM 都行。
2. **UTF-16LE + BOM** —— `Console.Out` 被重定向到文件时 .NET 会写 UTF-16LE。
   文本本身是好的,按 UTF-16 解出来就行。
3. **被 ANSI 代码页误解码的 UTF-16** —— 最恶的一种,也是实际最常见的。

## 形态 3 的成因

日志本是 UTF-8 文本,写文件前先被控制台按系统的 ANSI 代码页
(简体中文机器是 cp936/GBK)当成**字节**解码,再以 UTF-16 写出。
于是每个原始字节变成一个 Unicode 字符:

    原文 "静态通道" 的 UTF-8 字节:
        e9 9d 99 e6 80 81 e9 80 9a e9 81 93
    按 cp936 解读后变成:
        闈欐€侀€氶亾

逆变换要**按同一个代码页编回去**(编码方向,不是解码方向):

    text.encode('mbcs') → 原始字节 → .decode('utf-8') → 原文

`mbcs` 带微软的私有区(PUA)扩展,能把 U+E0xx 那些也编回原字节,
Python 自带的 'gbk' 编解码器没有这些条目,会编不回去。

## 关键:误解码可能不止一轮

实测仓库里的日志,**误解码的轮数是不固定的**:

| 文件        | 轮数 | 证据                          |
|-------------|------|-------------------------------|
| `fc3.log`   | 1    | 一轮还原后中文立刻通顺        |
| `q.txt`     | 1    | 同上                          |
| `dbg.txt`   | 2    | 一轮还原出来还是 `闈欐€侀€氶亾` |
| `t4.log`    | 2    | 同上                          |
| `clip-out.txt` | 0  | 本来就是好的,不能再动        |

原因很直白:日志被**重定向了好几层**。一层重定向误解码一次,
日志落盘前被反复转手,就转成了好几层。

所以这里不是「解一轮」,而是**把 0..3 轮都试一遍,挑还原质量最好的那一轮**。

## 怎么挑

用**常用汉字密度**打分:正经中文里「的了是在我...」这类字很常见,
而乱码串里的字是随机的 UTF-8 字节按 GBK 解出来的,撞上常用字的概率极低。

    score = 常用字密度 × log(1 + 汉字总数)

带上汉字总数是为了避免「只有 2 个汉字、但碰巧都是常用字」这种
小样本噪声压过「8000 个汉字、密度 0.6」的大样本。

这一项不依赖任何具体的中文关键词 —— 换一台机器、换一套日志内容,
判据依然成立。

## 为什么要费劲做这个

误解码形态下,英文和 hex 看着完全正常,只有中文成了乱码。于是:

  · 正则里写了中文标签(比如"通道""全文")的,一条都匹不上;
  · 行结构被破坏,方向判断跟着错。

所以分析脚本历史上一直"读不出入站方向",反复误判。修好解码,
方向和格式就不用再靠猜。

## 形态判定

  · 有 UTF-8 BOM      → 形态 1
  · 有 UTF-16 BOM     → 形态 2 或 3,靠「轮次搜索」分辨
  · 都没有            → 试 UTF-8,失败再试 UTF-16 / cp936

形态 2 和 3 不靠启发式区分了 —— 搜索轮次时,r0(不动)永远是一个候选,
如果原文本来就是好的,打分自然会让它胜出。
"""

import math
import sys

# 常用汉字。正经中文日志里这些字很常见;乱码串里几乎不会出现 ——
# 乱码的字符是随机的 UTF-8 字节按 GBK 解出来的,撞上常用字的概率很低。
_COMMON = set(
    "一是不了人我在有他这为之大来以个中上们到说国和地也子时道出而要于就下得可"
    "你年生自会那后能对着事其里所去行过家十用发天如然作方成者多日都三小军二"
    "无同么经法当起与好看学进种将还分此心前面又定见只主没公从信问理命定数点"
    "式路活正反影视医言安化造快准空则字持边并战打教历元志思解万每金风报司眼书"
    "非则白话名提千石准标总究观越领称海花许使应回关部被利或区西特代内信表化"
    "老给世位次度门任常先通儿原东声提立比员水名真论处走义各入几口认条平系气"
    "题活尔更别打女变四神总电数安少报才结反受目太量再感建务做接必场件计管期"
    "市直德资命山指克许统保至队形社便空决治展马科五基眼听却界达光放强即像难"
    "且权思王象完设式色南品住告类求据程北边死张该交标联增众席息师资须查写议"
    "存染半盘裁积广"
    "的了是在我有和就不人都一个上也很到说要去你会着没有看好自己这那他她它我们"
    "你们什么可以这样因为但是所以如果已经还没到从被把给让"
)

# 微软把 GBK 未分配字节对映射到的私有区。
_PUA_LO, _PUA_HI = 0xE000, 0xF8FF

# 反解用的编码器,按优先级。mbcs 是 Windows 的 ANSI 代码页(带 PUA 扩展),
# gb18030 是纯 Python 实现,跨平台但没有微软的 PUA 映射。
_ENCODERS = ("mbcs", "gb18030")

# 最多试几轮。实测真实日志最多两轮,留一档余量。
_MAX_ROUNDS = 3


def _has_pua(text):
    return any(_PUA_LO <= ord(c) <= _PUA_HI for c in text)


def _common_density(text):
    """常用汉字密度。正经中文高,乱码接近 0。"""
    cn = sum(1 for c in text if "\u4e00" <= c <= "\u9fff")
    if not cn:
        return 0.0
    common = sum(1 for c in text if c in _COMMON)
    return common / cn


def _score(text):
    """还原质量打分。越大越好。

    密度 × log(1 + 汉字总数):
      · 密度 —— 乱码串里的字撞上常用字的概率极低,正经中文高。
      · 汉字总数 —— 给「多」加权,防止小样本噪声压过大样本。
      · 没有汉字时给 0 —— 纯英文/hex 的日志不该被当成候选。

    还要扣坏字节的分数:U+FFFD(替换符)不计入汉字数,会让密度虚高 ——
    实测一个带 4 个坏字节的候选反而比一个干净的得分高,不加惩罚就会选错。
    """
    cn = sum(1 for c in text if "\u4e00" <= c <= "\u9fff")
    if not cn:
        return 0.0

    bad = text.count("\ufffd")
    density = sum(1 for c in text if c in _COMMON) / cn
    base = density * math.log1p(cn)

    # 坏字节要扣分,但只能当**微调**,不能当否决 ——
    # U+FFFD 不计入汉字数,会让密度虚高,不给点惩罚的话,
    # 一个带 4 个坏字节的小候选会盖过干净的候选。
    #
    # 扣分按「每个汉字摊到多少坏字节」算:fc3.log 那种大日志里本来就有
    # 两百多个坏字节(控制台把编不回去的字节换成了 '?'),那是数据的既有
    # 损耗,不该让它输给一个「没坏字节但也没解出来」的候选。
    if bad:
        base -= bad * 0.5 / cn

    return base


def _encode_back(text, enc):
    """把误解码的文本按 ANSI 代码页编回原始字节。

    逐字符编码:整段 encode 会因为个别字符编不回去而整段失败,
    而失败点在日志里往往只是个别符号,不该拖垮整篇。

    返回 (字节, 损伤字符数)。损伤字符用 U+FFFD 占位。
    """
    # 绝大多数情况整段就能编回去 —— 误解码出来的字符全都来自那个代码页。
    try:
        return text.encode(enc), 0
    except (UnicodeEncodeError, LookupError):
        pass

    out = bytearray()
    damaged = 0
    for ch in text:
        try:
            out += ch.encode(enc)
        except Exception:
            # 编不回去的字符:多半是替换符或生僻符号。
            damaged += 1
            o = ord(ch)
            if o < 0x80:
                out.append(o)
            else:
                out += b"\xef\xbf\xbd"

    return bytes(out), damaged


def _decode_with(text, enc):
    """用指定编码器反解一轮,返回候选文本。

    返回 None 表示这条路走不通(反解出来的东西坏得太多,或者压根编不回去)。
    """
    try:
        "".encode(enc)
    except LookupError:
        return None  # 这个 Python 没有这个编解码器

    raw, _ = _encode_back(text, enc)

    try:
        # 严格解:字节完全合法。
        return raw.decode("utf-8")
    except UnicodeDecodeError:
        pass

    # 宽松解:有个别字节残缺(常见于日志中途被截断,或控制台把编不回去的
    # 字节换成了 '?')。残缺比例小就接受 —— 比起整篇留乱码,这点瑕疵划算。
    decoded = raw.decode("utf-8", "replace")
    bad = decoded.count("\ufffd")
    if bad <= max(16, len(raw) // 200):
        return decoded

    return None


def _best_rounds(text):
    """在「若干轮 × 若干编码器」里挑质量最好的还原结果。

    返回 (文本, 轮数, 说明)。
    """
    # 候选表:(文本, 轮数)。r0 永远在表里 —— 原文本来就好时它自然会胜出。
    candidates = [(text, 0)]
    seen = {text}

    frontier = [text]
    for round_no in range(1, _MAX_ROUNDS + 1):
        nxt_frontier = []
        for cur in frontier:
            for enc in _ENCODERS:
                nxt = _decode_with(cur, enc)
                if nxt is None or nxt in seen:
                    continue
                seen.add(nxt)
                candidates.append((nxt, round_no))
                nxt_frontier.append(nxt)
        if not nxt_frontier:
            break
        frontier = nxt_frontier

    # 打分最高者胜出;分数相同时取轮数少的(还原得越少越保险)。
    best_text, best_round = max(candidates, key=lambda c: (_score(c[0]), -c[1]))

    if _score(best_text) == 0 and _score(text) == 0:
        # 全程一个汉字都没有 —— 这份日志本来就是纯 ASCII/英文,
        # 反解对它没意义(而且只会把它弄坏),保持原样。
        return text, 0, "无需反解(无中文)"

    if best_round == 0:
        return text, 0, "无需反解(原文已是正常中文)"
    return best_text, best_round, f"ANSI 误解码还原 ×{best_round}"


def _decode_utf16(raw, enc):
    text = raw.decode(enc, "replace").lstrip("\ufeff")

    # 轮次搜索一律要跑。
    #
    # 早先这里只在「有 PUA」或「原文有汉字」时才搜 —— 结果 q.txt 这种
    # 第一轮还没到汉字、日文标点又没落在 PUA 的日志就被漏掉了,
    # 明明再反解一轮就通顺,却原样吐了出来。
    #
    # 无条件搜是安全的:r0(不动)永远是候选,打分自然会让原文胜出;
    # 全是 ASCII 的日志所有轮次打分都是 0,还是选 r0,不会被弄坏。
    best, rounds, how = _best_rounds(text)
    if rounds > 0:
        return best, f"{enc} → {how}"
    return best, enc


def decode_log(raw):
    """把日志原始字节解成文本。返回 (文本, 形态说明)。"""
    if raw[:3] == b"\xef\xbb\xbf":
        return raw[3:].decode("utf-8", "replace"), "UTF-8 (带 BOM)"

    if raw[:2] in (b"\xff\xfe", b"\xfe\xff"):
        enc = "utf-16-le" if raw[:2] == b"\xff\xfe" else "utf-16-be"
        return _decode_utf16(raw, enc)

    # 没 BOM:先按 UTF-8 试。
    try:
        return raw.decode("utf-8"), "UTF-8"
    except UnicodeDecodeError:
        pass

    # 再按 UTF-16 试(有些重定向不写 BOM)。
    for enc in ("utf-16-le", "utf-16-be"):
        try:
            text = raw.decode(enc)
        except UnicodeDecodeError:
            continue
        return _decode_utf16(raw, enc)

    # 最后按 ANSI 代码页试(文件本身就是 GBK 文本的情况)。
    for enc in ("gb18030", "cp936", "mbcs"):
        try:
            return raw.decode(enc), enc
        except (UnicodeDecodeError, LookupError):
            continue

    return raw.decode("utf-8", "replace"), "UTF-8 (有坏字节)"


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else "fcZ.log"
    out_path = sys.argv[2] if len(sys.argv) > 2 else None

    raw = open(path, "rb").read()
    text, how = decode_log(raw)

    if out_path:
        open(out_path, "w", encoding="utf-8").write(text)
        print(f"{path}: {how} → {out_path}({len(text.splitlines())} 行)")
    else:
        # 控制台可能是 GBK,统一用 utf-8 写出去,免得再炸一次。
        sys.stdout.buffer.write(text.encode("utf-8", "replace"))


if __name__ == "__main__":
    main()
