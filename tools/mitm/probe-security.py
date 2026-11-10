#!/usr/bin/env python3
"""探一下目标 RDP 允许哪些安全层:纯 TCP 上的 X.224 Connect Request +
MCS Connect Initial,读回 Connect Response 里的 selectedProtocol。

selectedProtocol 位:0=STD_RDP_SECURITY 1=SSL 2=HYBRID(NLA) 4=HYBRID_EX
只有服务端不强制 NLA 时才会回 SSL(1) —— 那正是中间人代理能在客户端侧
拿到明文的前提。不发送任何 ClientHello,不改服务端任何状态。
"""
import socket
import struct
import sys

HOST, PORT = (sys.argv[1], int(sys.argv[2])) if len(sys.argv) > 2 else ("198.51.100.59", 3389)

# X.224 CR + MCS Connect Initial,声明支持 SSL(1) 与 HYBRID(2),桌面 1024x768。
# 高位字段照 MS-RDPBCGR 2.2.1.1 样板;channelCount=0 先不做通道协商,
# 我们只要 selectedProtocol 这一个字段,越简单越不容易被服务端挑毛病。
mcs_ci = bytes.fromhex(
    "04"                       # CONNECT-INITIAL (CHOSEN 4, NOTIFIED 0)
    "0100"                     # calledConnectVD (选 0)
    "0140"                     # callingConnectVD (选 1)
    "00"                       # no global ref
    "02"                       # t120 tag code
    "02"                       # t120 length indicator
    "01"                       # rdp tag code (0x02 = 2 字节长度)
    "02"                       # rdp 高字节
)
# RDP 自己的 Connect Initial(MCS 里那段 user data)
mcs_ci += struct.pack("<I", 0)          # flags
mcs_ci += struct.pack("<H", 1024)       # width
mcs_ci += struct.pack("<H", 768)        # height
mcs_ci += struct.pack("<H", 1024)       # satdegX
mcs_ci += struct.pack("<H", 768)        # satdegY
mcs_ci += struct.pack("<H", 8)          # bpp
mcs_ci += struct.pack("<I", 0x00000007) # RNS_UD_CS_SECURITY | _SHELL ... 用 0x00000007 保守值
mcs_ci += struct.pack("<I", 0x0000cc00) # clientBuild
mcs_ci += bytes(4)                      # networkData (4 字节)
mcs_ci += struct.pack("<I", 0x00000101) # msgChannel
mcs_ci += struct.pack("<I", 0x00000004) # protocol: SSL(1)|HYBRID(2)|RDP(4)|HYBRID_EX(8) 的保守组合
mcs_ci += struct.pack("<I", 4)          # channelCount
for name, opts in ((b"rdpdr\x00\x00\x00", 0x80800000),
                   (b"cliprdr\x00", 0xc0a00000),
                   (b"rdpsnd\x00\x00\x00", 0xc0000000),
                   (b"drdynvc\x00", 0xc0a00000)):
    mcs_ci += name + struct.pack("<I", opts)

cr = b"\xe0" + b"\x00\x00\x00" + b"\x00" + b"\x00" + b"\x02\x00" + b"\x00\x00" + mcs_ci
tpkt = b"\x03\x00" + struct.pack(">H", len(cr) + 4) + cr

s = socket.create_connection((HOST, PORT), timeout=10)
s.sendall(tpkt)
data = s.recv(65536)
s.close()

print(f"回包 {len(data)} 字节: {data.hex()}")
if len(data) < 4:
    sys.exit("太短,不是 TPKT")
total = struct.unpack(">H", data[2:4])[0]
print(f"TPKT 声明长度 = {total}")

# 从尾部找 RDP 的 Connect Response:selectedProtocol 在 GCC 里,
# 直接扫 HYBRID/SSL 那几个已知常量组合更快。
for tag, val in (("STD_RDP_SECURITY", 0), ("SSL", 1), ("HYBRID(NLA)", 2), ("HYBRID_EX", 8)):
    needle = struct.pack("<I", val)
    # selectedProtocol 前一定是 2 字节 0x0004 (flags) + 2 字节 0x0000
    ctx = struct.pack("<HH", 4, 0) + needle
    if ctx in data:
        print(f"服务端选择安全层: {tag} (0x{val:X})")
        break
else:
    print("没找到 selectedProtocol,可能直接被拒或需要完整 MCS 流程")
