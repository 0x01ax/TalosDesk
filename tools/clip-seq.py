"""把 cliprdr 通道的报文流抽成时间线,用来查「对方到底要了几次、什么时候要」。

日志解码交给同目录的 log_decode.py —— UTF-8 / UTF-16LE / ANSI 误解码
三种形态都在那儿处理好了,这里不再自己猜编码。

## 方向怎么判(别靠猜)

入站和出站的行长得几乎一样,都是「类型 0x.... flags 0x.... dataLen N ...」,
光看十六进制是分不出方向的 —— 这正是历史上反复误判方向的根源。

可靠判据是两条**纯 ASCII** 的结构特征:

  · 出站行含 `dataLen` —— 本端发出的 PDU 头里的正文长度
  · 入站行含 `total`   —— 服务端来的报文,通道头里带总长

用它们而不是中文标签,是因为中文在 ANSI 误解码的日志里可能变形,
依赖中文的正则在那种日志上一条都匹不上。

## hex 怎么取

  · 出站:`dataLen` 之后第一段 hex 是 PDU 头(8 字节),第二段是正文,
    拼起来才是完整 PDU。只取一段会少头,解析出来的全是垃圾。
  · 入站:整帧 hex 是「通道头(8 字节) + cliprdr PDU」,砍掉前 8 字节。

注意出站的正文 hex 在日志里是**截断**的(RdpCliprdr.Describe 只写前 32 字节),
所以拼出来的 PDU 不会正好等于 8 + dataLen —— 这是正常的,别当错误。

用法:
    python tools/clip-seq.py <日志文件> [输出文件]
"""

import re
import struct
import sys
from collections import Counter
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from log_decode import decode_log  # noqa: E402

TYPES = {
    1: "MONITOR_READY", 2: "FORMAT_LIST", 3: "FORMAT_LIST_RESPONSE",
    4: "FORMAT_DATA_REQUEST", 5: "FORMAT_DATA_RESPONSE", 6: "TEMP_DIR",
    7: "CAPS", 8: "FILECONTENTS_REQUEST", 9: "FILECONTENTS_RESPONSE",
    10: "LOCK_CLIPDATA", 11: "UNLOCK_CLIPDATA",
}

# 一段十六进制。至少 16 个字符(8 字节)才当作 PDU 候选。
RE_HEX = re.compile(r"\b([0-9A-Fa-f]{16,})\b")
# 入站标志:通道头里的总长。
RE_TOTAL = re.compile(r"\btotal\s+(\d+)\s+flags\s+0x([0-9A-Fa-f]+)")
# 出站标志:PDU 头里的正文长度。
RE_DATALEN = re.compile(r"\bdataLen\s+(\d+)")


def describe(pdu):
    """把一条 cliprdr PDU 说成人话。"""
    if len(pdu) < 8:
        return f"(short {len(pdu)})"
    msg_type, msg_flags, data_len = struct.unpack("<HHI", pdu[0:8])
    body = pdu[8:8 + data_len]
    name = TYPES.get(msg_type, f"0x{msg_type:04X}")

    extra = ""
    if msg_type == 4 and len(body) >= 4:
        extra = f" reqFmt=0x{struct.unpack('<I', body[0:4])[0]:X}"
        if len(body) >= 8:
            extra += f" streamId={struct.unpack('<I', body[4:8])[0]}"
    elif msg_type == 5:
        extra = f" cItems={struct.unpack('<I', body[0:4])[0]}" if len(body) >= 4 else ""
    elif msg_type == 8 and len(body) >= 24:
        extra = (f" streamId={struct.unpack('<I', body[0:4])[0]}"
                 f" lindex={struct.unpack('<i', body[4:8])[0]}"
                 f" dwFlags=0x{struct.unpack('<I', body[8:12])[0]:X}"
                 f" pos={struct.unpack('<I', body[16:20])[0] << 32 | struct.unpack('<I', body[12:16])[0]}"
                 f" cb={struct.unpack('<I', body[20:24])[0]}")
    elif msg_type == 9 and len(body) >= 4:
        extra = f" streamId={struct.unpack('<I', body[0:4])[0]} dataLen={len(body) - 4}"
    elif msg_type in (2, 7, 6):
        extra = f" bodyLen={len(body)}"

    return f"{name:<21} flags=0x{msg_flags:X} dataLen={data_len}{extra}"


def collect_events(text):
    """扫日志,抽出 (行号, 方向, PDU)。方向:'S>C' 是服务端来的,'C>S' 是本端发出的。"""
    events = []
    for lineno, line in enumerate(text.splitlines(), 1):
        if "cliprdr" not in line:
            continue
        # 探针自己会把收集到的日志再打一遍(行首是 "· "),那些是重复,不算新事件。
        if "·" in line:
            continue

        # 出站:dataLen 之后第一段 hex 是 PDU 头,第二段是正文。
        m = RE_DATALEN.search(line)
        if m:
            runs = RE_HEX.findall(line[m.end():])
            if not runs:
                continue
            pdu = runs[0] + (runs[1] if len(runs) > 1 else "")
            try:
                events.append((lineno, "C>S", bytes.fromhex(pdu)))
            except ValueError:
                pass
            continue

        # 入站:整帧 hex 的前 8 字节是通道头。
        m = RE_TOTAL.search(line)
        if m:
            # total 是这一帧的**总长**。它远大于实到字节数,说明服务端在分片传输
            # 一条大数据(比如 65KB 的文件内容),每片只带一部分 —— 这种片段不是
            # 独立 PDU,别把它当成一条报文去解析,否则会解析出满屏垃圾。
            total = int(m.group(1))
            runs = RE_HEX.findall(line[m.end():])
            if not runs:
                continue
            try:
                frame = bytes.fromhex(runs[0])
            except ValueError:
                continue
            if len(frame) > 8 and len(frame) >= total:
                events.append((lineno, "S>C", frame[8:]))
    return events


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else "fcZ.log"
    out_path = sys.argv[2] if len(sys.argv) > 2 else "seq2.txt"

    raw = open(path, "rb").read()
    text, how = decode_log(raw)
    events = collect_events(text)

    out = []
    out.append(f"=== cliprdr 事件时间线({path} · {how}) ===")
    counts = Counter()
    for lineno, tag, pdu in events:
        desc = describe(pdu)
        key = (tag, desc.split(" flags")[0])
        counts[key] += 1
        n = counts[key]
        # 每类头三次完整列,FILECONTENTS 每次都列(那是数据流,漏一条就看不出进度)。
        if n <= 3 or "FILECONTENTS" in desc:
            out.append(f"{lineno:>6}  {tag:<5} {desc}" + (f"   <-- #{n}" if n <= 3 else ""))

    out.append("")
    out.append("=== 计数 ===")
    for (tag, name), c in counts.most_common():
        out.append(f"  {c:>4}x {tag} {name}")

    open(out_path, "w", encoding="utf-8").write("\n".join(out))
    print(f"{path}: {how};事件 {len(events)} 条 → {out_path}")


if __name__ == "__main__":
    main()
