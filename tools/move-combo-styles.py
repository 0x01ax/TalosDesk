import pathlib, re

path = pathlib.Path("Themes/Dark.xaml")
text = path.read_text(encoding="utf-8")

# 把两个下拉框样式整块剪出来,挪到图标定义之后 ——
# FieldCombo 里用了 {StaticResource IconChevronDown},
# 而 StaticResource 要求被引用的资源**已经定义过**。
start = text.index('    <!--\n        下拉框。系统默认那套在深色底上是白底黑字')
end = text.index('    <Style x:Key="SectionLabel" TargetType="TextBlock">')
block = text[start:end]
text = text[:start] + text[end:]

# 插到 GlyphFit 之后(图标和 Glyph 样式都在它前面了)。
anchor = '    <!-- 左侧分区导航项:选中靠淡色块 + 左侧短竖条,不靠描边。 -->'
idx = text.index(anchor)
text = text[:idx] + block + text[idx:]

path.write_text(text, encoding="utf-8")
print(f"移动了 {len(block)} 字符")
