"""给 log_decode 做自测:编码形态各造一份样本,验证解出来是不是原文。

形态 3 的样本不能随便造 —— 真实的误解码是「UTF-8 字节被按 cp936 解读,
再以 UTF-16 写出」,得用真的 cp936 编码器生成,否则 PUA 映射对不上。

另外还要测**多轮**误解码 —— 实测真实日志被重定向了好几层,
误解码的轮数不固定(有 0 轮的,有 1 轮的,也有 2 轮的)。

最后跑一遍仓库里的真日志,验证还原确实生效。

注意:样本文本要用「UTF-8 字节能被 cp936 干净解读」的字符。
像 "→" 这种符号的 UTF-8 字节在 cp936 里不成对,造出来的样本
本来就不是真实形态,测了也说明不了什么。
"""

import glob
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from log_decode import decode_log, _COMMON  # noqa: E402

# 这些字的 UTF-8 字节能被 cp936 干净解读(已用 mbcs 逐词验证过),
# 而且**经过两轮误解码后仍然能编回去** —— 造多轮样本要用这种。
# 造不出来的原因是:第一轮产出的字节里有 GBK 编不回去的组合,
# 第二轮再按 mbcs 解读就会失败。真日志里那些更深的乱码就是这么来的。
SAMPLE = ("RDP cliprdr 通道 3 类型 0x0002 flags 0x0 dataLen 16 全文 AABB\n"
          "RDP 通道原始入站 cliprdr 32 字节 total 24 flags 0x3 18000000\n"
          "RDP cliprdr 本机标记文件:ztalos-l2r-720b7158.txt\n")

# 多轮样本专用:这些词组经得起反复误解码(逐个用 mbcs 验证过)。
DEEP_SAMPLE = ("本机标记文件 目标文件 内容名称目录 正在连接\n"
                "类型全文头部正文 dataLen total flags cliprdr\n")


def mojibake(text, rounds=1):
    """模拟控制台按 ANSI 代码页误解码 UTF-8,再以 UTF-16 写出。

    rounds > 1 模拟「日志被重定向了好几层」—— 每层误解码一次。

    必须用 **mbcs** 而不是 cp936/gb18030:只有 mbcs 带微软的 PUA 扩展,
    能把 GBK 里未分配的字节对映射到 U+E000–U+F8FF。cp936 和 gb18030
    在同样这些字节上直接抛异常 —— 那不是 Windows 的行为。
    """
    cur = text
    for _ in range(rounds):
        cur = cur.encode("utf-8").decode("mbcs")
    return b"\xff\xfe" + cur.encode("utf-16-le")


def make_forms():
    return {
        "utf8-bom": SAMPLE.encode("utf-8-sig"),
        "utf8": SAMPLE.encode("utf-8"),
        "utf16-le": b"\xff\xfe" + SAMPLE.encode("utf-16-le"),
        "ansi-mojibake": mojibake(SAMPLE, 1),
        "ansi-mojibake-2": mojibake(DEEP_SAMPLE, 2),
    }


def check(name, raw, expect):
    text, how = decode_log(raw)
    has = expect in text
    clean = "�" not in text
    ok = has and clean
    print(f"[{'OK ' if ok else 'BAD'}] {name:<16} {how:<44} 命中={has} 干净={clean}")
    if not ok:
        print(f"       解出来是: {text[:110]!r}")
    return ok


def real_logs():
    """真日志验证:还原后的文本必须是「像中文的中文」,而不是乱码。

    不能只认「通道」一个词 —— 有的日志本来就不含它(clip-out.txt 是
    事件统计,只有 cliprdr)。判据用「常用汉字密度」:乱码串里的字撞上
    常用字的概率极低,正经中文高。
    """
    files = sorted(set(glob.glob(str(HERE.parent / "*.log"))
                       + glob.glob(str(HERE.parent / "*.txt"))
                       + glob.glob(str(HERE.parent / "tools/**/*.log"), recursive=True)
                       + glob.glob(str(HERE.parent / "tools/**/*.txt"), recursive=True)))
    checked = fixed = 0
    for f in files:
        try:
            raw = open(f, "rb").read()
        except Exception:
            continue
        if raw[:2] != b"\xff\xfe":
            continue
        text, how = decode_log(raw)
        if "还原" not in how:
            continue
        checked += 1

        # 密度够高就算还原好了;另外要求不能有大量替换符。
        cn = sum(1 for c in text if "\u4e00" <= c <= "\u9fff")
        if cn:
            density = sum(1 for c in text if c in _COMMON) / cn
        else:
            density = 0.0
        bad = text.count("\ufffd")

        if density >= 0.3 and bad <= max(16, len(text) // 200):
            fixed += 1
        else:
            print(f"       没还原好: {f} ({how}) 密度 {density:.3f} 坏字 {bad}")
    print(f"[{'OK ' if fixed == checked else 'BAD'}] 真日志 {fixed}/{checked} 份还原后可读")
    return checked > 0 and fixed == checked


def main():
    ok = True
    print("=== 合成样本 ===")
    forms = make_forms()
    ok &= check("utf8-bom", forms["utf8-bom"], "通道")
    ok &= check("utf8", forms["utf8"], "通道")
    ok &= check("utf16-le", forms["utf16-le"], "通道")
    ok &= check("ansi-mojibake", forms["ansi-mojibake"], "通道")
    ok &= check("ansi-mojibake-2", forms["ansi-mojibake-2"], "本机标记文件")

    print()
    print("=== 真日志 ===")
    ok &= real_logs()

    print()
    print("全部通过" if ok else "有问题")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
