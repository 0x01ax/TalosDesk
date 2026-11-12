"""分析 resize 后的 PNG:按列统计噪点率,看右侧还有没有老帧的脏像素。

用法: python tools/analyze-resize.py <png> [切分列]
"""
import sys
import zlib
import struct


def read_png(path):
    data = open(path, 'rb').read()
    assert data[:8] == b'\x89PNG\r\n\x1a\n', '不是 PNG'
    pos = 8
    width = height = 0
    bitdepth = colortype = 0
    idat = b''
    while pos < len(data):
        length = struct.unpack('>I', data[pos:pos + 4])[0]
        ctype = data[pos + 4:pos + 8]
        chunk = data[pos + 8:pos + 8 + length]
        if ctype == b'IHDR':
            width, height, bitdepth, colortype = struct.unpack('>IIBB', chunk[:10])
        elif ctype == b'IDAT':
            idat += chunk
        pos += 12 + length

    raw = zlib.decompress(idat)
    channels = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[colortype]
    stride = width * channels
    out = bytearray(stride * height)

    prev = bytearray(stride)
    pos = 0
    for y in range(height):
        ft = raw[pos]
        pos += 1
        line = bytearray(raw[pos:pos + stride])
        pos += stride
        if ft == 1:
            for i in range(channels, stride):
                line[i] = (line[i] + line[i - channels]) & 0xFF
        elif ft == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 0xFF
        elif ft == 3:
            for i in range(stride):
                a = line[i - channels] if i >= channels else 0
                line[i] = (line[i] + ((a + prev[i]) >> 1)) & 0xFF
        elif ft == 4:
            for i in range(stride):
                a = line[i - channels] if i >= channels else 0
                b = prev[i]
                c = prev[i - channels] if i >= channels else 0
                p = a + b - c
                pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                pr = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                line[i] = (line[i] + pr) & 0xFF
        out[y * stride:(y + 1) * stride] = line
        prev = line

    return width, height, channels, bytes(out)


def main():
    path = sys.argv[1]
    split = int(sys.argv[2]) if len(sys.argv) > 2 else None
    width, height, channels, px = read_png(path)
    print(f'{path}: {width}x{height} channels={channels}')

    # 按列分桶统计噪点率:相邻像素亮度差超过 90 的算噪点。
    buckets = max(1, width // 16)
    for b in range(buckets):
        x0 = b * width // buckets
        x1 = (b + 1) * width // buckets
        noisy = total = 0
        for y in range(0, height, 2):
            row = y * width * channels
            for x in range(x0 + 1, x1, 2):
                i = row + x * channels
                j = i - channels
                d = (abs(px[i] - px[j]) + abs(px[i + 1] - px[j + 1])
                     + abs(px[i + 2] - px[j + 2]))
                total += 1
                if d > 90:
                    noisy += 1
        rate = noisy / total if total else 0
        flag = ''
        if split is not None and x0 >= split:
            flag = '  <-- 旧画布多出来的右侧'
        print(f'  列 {x0:5d}..{x1:5d}: 噪点率 {rate:6.2%}{flag}')

    if split is not None:
        print(f'\n切分列 {split} —— 右边应该全是 0.00%(新画布没有老像素)')


if __name__ == '__main__':
    main()
