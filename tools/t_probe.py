"""验证「出站 PDU = 头部 hex + 正文 hex」的结构化提取是否准确。

要点:
  · 出站行的正文 hex 在日志里是**截断**的(RdpCliprdr.Describe 只写前 32 字节),
    所以拼出来的 PDU 不会正好等于 8 + dataLen。提取对不对,得看
    「头是不是完整的 8 字节」,而不是看总长。
  · 提取规则只用 ASCII 结构:dataLen 之后的第一段 hex 是头,第二段是正文。
    不依赖「头部」「正文」这些中文标签 —— 那些在 ANSI 误解码日志里会变形。
"""
import re
import struct
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from log_decode import decode_log  # noqa: E402

RE_DATALEN = re.compile(r"\bdataLen\s+(\d+)")
RE_HEX = re.compile(r"\b([0-9A-Fa-f]{16,})\b")
RE_TOTAL = re.compile(r"\btotal\s+(\d+)\s+flags\s+0x([0-9A-Fa-f]+)")

for f in sys.argv[1:]:
    raw = open(f, "rb").read()
    text, how = decode_log(raw)
    print(f"=== {f} ({how}) ===")
    out_ok = out_bad = in_ok = in_bad = 0
    for l in text.splitlines():
        if "cliprdr" not in l or "·" in l:
            continue

        m = RE_DATALEN.search(l)
        if m:
            # 从 dataLen 之后开始找 hex 段:第一段是 PDU 头,第二段是正文。
            tail = l[m.end():]
            runs = RE_HEX.findall(tail)
            if not runs:
                continue
            head = runs[0]
            body = runs[1] if len(runs) > 1 else ""
            pdu = head + body
            if len(head) == 16 and len(pdu) >= 16:
                # 头必须是完整的 8 字节 PDU 头:msgType/flags/dataLen 自洽。
                mt, mf, dl = struct.unpack("<HHI", bytes.fromhex(head))
                if dl == int(m.group(1)) and mt in (1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11):
                    out_ok += 1
                else:
                    out_bad += 1
                    print(f"    头不自洽: type={mt} flags={mf} dLen={dl} 声明={m.group(1)}")
            else:
                out_bad += 1
            continue

        m = RE_TOTAL.search(l)
        if m:
            runs = RE_HEX.findall(l[m.end():])
            if runs and len(runs[0]) // 2 > 8:
                in_ok += 1
            else:
                in_bad += 1
    print(f"  出站 对 {out_ok} 错 {out_bad}    入站 对 {in_ok} 错 {in_bad}")
    print()
