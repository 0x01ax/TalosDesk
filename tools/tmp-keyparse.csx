using System.Windows.Input;
foreach (var s in new[]{"1","2","3",",","D","D1","OemComma","."})
{
    try { var k = (Key)Enum.Parse(typeof(Key), s, true); Console.WriteLine($"{s,-10} -> {k}"); }
    catch (Exception ex) { Console.WriteLine($"{s,-10} -> 解析失败: {ex.GetType().Name}"); }
}
