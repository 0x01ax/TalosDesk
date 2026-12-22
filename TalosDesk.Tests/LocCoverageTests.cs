using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 界面翻译覆盖门禁:源码里 <c>Loc.T("…")</c> / <c>Loc.T($"…")</c> 与 XAML 的
/// <c>{loc:T '…'}</c> 字面量必须都能在 en.json 里找到对应键(插值洞按出现顺序归一成 {0}/{1}…)。
/// 新增中文文案忘了补英文会在这里红,不再靠人工比对。
/// </summary>
public class LocCoverageTests
{
    private static readonly Regex PlainCall = new(
        @"Loc\.T\(""((?:[^""\\]|\\.)*)""\)", RegexOptions.Compiled);

    private static readonly Regex InterpolatedCall = new(
        @"Loc\.T\(\$""((?:[^""\\]|\\.)*)""\)", RegexOptions.Compiled);

    private static readonly Regex MarkupKey = new(
        @"\{loc:T '([^']*)'\}", RegexOptions.Compiled);

    private static readonly string[] ActiveRoots =
    {
        "Core",
        "TalosDesk.Avalonia",
        "Platform.Windows",
        "Platform.Linux",
        "PlatformSupport",
    };

    // 主工程链进来但不在上面目录里的跨壳共享源码。
    private static readonly string[] LinkedFiles =
    {
        "Net/ShellBridge.cs",
        "Sys/LocalFormat.cs",
        "Views/MonitorProbe.cs",
        "Views/SelectionModel.cs",
        "Hosts/HostImport.cs",
        "Terminal/ConPty.cs",
        "Sys/LocalProbe.cs",
        "Sys/LocalProbe.Models.cs",
        "Sys/HostNetwork.cs",
        "Sys/HostNetwork.Models.cs",
        "Sys/ElevatedNet.cs",
    };

    [Fact]
    public void EverySourceLiteralHasEnglishTranslation()
    {
        var root = FindRepoRoot();
        var enKeys = LoadEnglishKeys(Path.Combine(root, "Core", "Localization", "en.json"));
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var checkedCount = 0;

        foreach (var file in ActiveSourceFiles(root))
        {
            var text = File.ReadAllText(file, Encoding.UTF8);
            foreach (Match match in PlainCall.Matches(text))
            {
                var key = Unescape(match.Groups[1].Value);
                checkedCount++;
                if (!enKeys.Contains(key))
                    missing.Add($"{key}  <<{Path.GetRelativePath(root, file)}");
            }

            foreach (Match match in InterpolatedCall.Matches(text))
            {
                var key = NormalizeInterpolation(match.Groups[1].Value);
                if (key is null)
                    continue;
                checkedCount++;
                if (!enKeys.Contains(key))
                    missing.Add($"{key}  <<{Path.GetRelativePath(root, file)}");
            }

            foreach (Match match in MarkupKey.Matches(text))
            {
                var key = match.Groups[1].Value;
                checkedCount++;
                if (!enKeys.Contains(key))
                    missing.Add($"{key}  <<{Path.GetRelativePath(root, file)}");
            }
        }

        Assert.True(checkedCount > 500, $"expected to scan UI literals, got {checkedCount}");
        Assert.True(missing.Count == 0,
            "en.json 缺少下列界面文案的英文翻译:\n" + string.Join("\n", missing));
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Core"))
                && Directory.Exists(Path.Combine(dir.FullName, "TalosDesk.Avalonia")))
                return dir.FullName;
        }

        throw new InvalidOperationException("找不到仓库根目录");
    }

    private static HashSet<string> LoadEnglishKeys(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in doc.RootElement.EnumerateObject())
            keys.Add(property.Name);
        return keys;
    }

    private static IEnumerable<string> ActiveSourceFiles(string root)
    {
        foreach (var relative in ActiveRoots)
        {
            var dir = Path.Combine(root, relative);
            if (!Directory.Exists(dir))
                continue;

            foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    && !file.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
                    continue;
                var rel = Path.GetRelativePath(root, file);
                if (rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                    || rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                    continue;
                yield return file;
            }
        }

        foreach (var relative in LinkedFiles)
        {
            var file = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(file))
                yield return file;
        }
    }

    /// <summary>把 C# 普通字符串字面量的转义还原成运行时文本。</summary>
    private static string Unescape(string raw)
    {
        if (raw.IndexOf('\\') < 0)
            return raw;

        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch != '\\' || i + 1 >= raw.Length)
            {
                sb.Append(ch);
                continue;
            }

            var next = raw[++i];
            switch (next)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case '0': sb.Append('\0'); break;
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'v': sb.Append('\v'); break;
                case '\\': sb.Append('\\'); break;
                case '"': sb.Append('"'); break;
                case '\'': sb.Append('\''); break;
                case 'u' when i + 4 < raw.Length:
                    sb.Append((char)Convert.ToInt32(raw.Substring(i + 1, 4), 16));
                    i += 4;
                    break;
                case 'x':
                {
                    var start = i + 1;
                    var end = start;
                    while (end < raw.Length && end - start < 4 && Uri.IsHexDigit(raw[end]))
                        end++;
                    if (end == start)
                        sb.Append('\\');
                    else
                    {
                        sb.Append((char)Convert.ToInt32(raw.Substring(start, end - start), 16));
                        i = end - 1;
                    }
                    break;
                }
                default:
                    sb.Append('\\').Append(next);
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 插值字符串按洞的出现顺序替换成 {0}/{1}…;洞里有嵌套引号或花括号失衡时返回 null(跳过)。
    /// </summary>
    private static string? NormalizeInterpolation(string raw)
    {
        if (raw.IndexOf('{') < 0)
            return Unescape(raw);

        var sb = new StringBuilder(raw.Length);
        var holeIndex = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (ch == '\\' && i + 1 < raw.Length)
            {
                sb.Append(ch).Append(raw[++i]);
                continue;
            }

            if (ch == '{' && i + 1 < raw.Length && raw[i + 1] == '{')
            {
                sb.Append("{{");
                i++;
                continue;
            }

            if (ch == '}')
            {
                if (i + 1 < raw.Length && raw[i + 1] == '}')
                {
                    sb.Append("}}");
                    i++;
                }
                else
                {
                    sb.Append(ch);
                }
                continue;
            }

            if (ch != '{')
            {
                sb.Append(ch);
                continue;
            }

            var depth = 1;
            var j = i + 1;
            var hasNestedQuote = false;
            for (; j < raw.Length && depth > 0; j++)
            {
                var c = raw[j];
                if (c == '"')
                    hasNestedQuote = true;
                else if (c == '{')
                    depth++;
                else if (c == '}')
                    depth--;
            }

            if (depth != 0 || hasNestedQuote)
                return null;

            sb.Append('{').Append(holeIndex++).Append('}');
            i = j - 1;
        }

        return Unescape(sb.ToString());
    }
}
