import pathlib

# 撤掉验收时加的临时诊断日志
for path, patterns in {
    "MainWindow.xaml.cs": [
        '        AppLog.Write($"[诊断] OnSplit 被触发,当前是否分屏={tab?.IsSplit}");\n',
        '        AppLog.Write($"[诊断] ShowView {kind}");\n',
    ],
    "Agent/SettingsWindow.xaml.cs": [
        '        AppLog.Write($"[诊断] 按键 key={e.Key} mods={Keyboard.Modifiers} handled={e.Handled}");\n',
    ],
}.items():
    p = pathlib.Path(path)
    s = p.read_text(encoding="utf-8")
    for pat in patterns:
        s = s.replace(pat, "")
    p.write_text(s, encoding="utf-8")

left = []
for path in ("MainWindow.xaml.cs", "Agent/SettingsWindow.xaml.cs", "Terminal/TerminalControl.cs"):
    if "[诊断]" in pathlib.Path(path).read_text(encoding="utf-8"):
        left.append(path)
print("还剩诊断日志的文件:", left or "无")
