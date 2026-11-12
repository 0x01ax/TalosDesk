import re, pathlib, sys

# 只有「颜色」需要 DynamicResource:换主题时颜色要能跟着变。
# 字体、样式、几何图形不参与换主题,保持 StaticResource(解析更早、性能略好)。
COLOR_KEYS = [
    "BgBrush", "BgElevBrush", "BgInsetBrush", "TermBgBrush", "Surface2Brush",
    "LineBrush", "LineStrongBrush",
    "TextBrush", "TextDimBrush", "TextFaintBrush",
    "AccentBrush", "AccentFillBrush", "AccentLineBrush", "AccentHoverBrush",
    "OnAccentBrush", "HoverFillBrush",
    "BrandBronzeBrush", "BrandTileBrush",
    "TermCursorBrush", "TermSelectionBrush",
    "OkBrush", "WarnBrush", "DangerBrush",
]

# x:Key="..." 的定义行本身不能动 —— 那是资源的「声明」,不是「引用」。
DEF_RE = re.compile(r'^\s*x:Key="')
PATTERN = re.compile(r'\{StaticResource\s+(' + '|'.join(COLOR_KEYS) + r')\s*\}')

root = pathlib.Path(".")
changed = {}
for path in root.rglob("*.xaml"):
    if "obj" in path.parts or "bin" in path.parts:
        continue
    lines = path.read_text(encoding="utf-8").splitlines(keepends=True)
    out = []
    n = 0
    for line in lines:
        if not DEF_RE.match(line):
            new, cnt = PATTERN.subn(r'{DynamicResource \1}', line)
            if cnt:
                n += cnt
                line = new
        out.append(line)
    if n:
        path.write_text("".join(out), encoding="utf-8")
        changed[str(path)] = n

for k, v in sorted(changed.items()):
    print(f"{k}: {v}")
print(f"共改 {sum(changed.values())} 处,分布在 {len(changed)} 个文件")
