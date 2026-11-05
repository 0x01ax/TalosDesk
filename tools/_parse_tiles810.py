import struct, sys

path = r"c:\Users\Administrator\Desktop\ensp_mcp\Talos\TalosDesk\artifacts\tiles-810\raw-bitmap-data.bin"
r = open(path, "rb").read()
print("总长", len(r))
ut, count = struct.unpack_from("<HH", r, 0)
print(f"updateType=0x{ut:04X} count={count}")
pos = 4
for i in range(count):
    l, t, rr, b, w, h, bpp, fl, ln = struct.unpack_from("<HHHHHHHHH", r, pos)
    hdr = r[pos + 18 : pos + 18 + min(16, ln)]
    print(f"rect{i:02d}: ({l},{t})-({rr},{b}) {w}x{h}@{bpp}bpp flags=0x{fl:04X} len={ln} 前16={hdr.hex(' ')}")
    pos += 18 + ln
    if pos > len(r):
        print("!! 越界,停止")
        break
