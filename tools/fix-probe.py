import pathlib

p = pathlib.Path(r"tools/theme-probe/Program.cs")
s = p.read_text(encoding="utf-8")

s = s.replace(
    "using System.Windows.Media;",
    "using System.Windows.Media;\nusing System.Windows.Threading;")

s = s.replace(
    "new Agent.SettingsWindow(new Agent.Settings())",
    "new TalosDesk.Agent.SettingsWindow(new TalosDesk.Agent.Settings())")

old = '''    private static string BrushColor(Brush? brush) =>
        brush is SolidColorBrush solid ? solid.Color.ToString() : brush?.ToString() ?? "(null)";'''

new = '''    private static Color BrushColor(Brush? brush) =>
        brush is SolidColorBrush solid ? solid.Color : Colors.Transparent;'''

assert old in s, "BrushColor 没找到"
s = s.replace(old, new)

p.write_text(s, encoding="utf-8")
print("ok")
