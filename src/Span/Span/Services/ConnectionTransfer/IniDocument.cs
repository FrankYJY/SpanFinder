using System.Globalization;
using System.Text;

namespace Span.Services.ConnectionTransfer;

/// <summary>간단한 INI 파서. Xftp/WinSCP/MobaXterm 형식 가져오기에 사용한다.</summary>
public sealed class IniDocument
{
    private readonly Dictionary<string, Dictionary<string, string>> _sections =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, Dictionary<string, string>> Sections => _sections;

    public static IniDocument Parse(string text)
    {
        var doc = new IniDocument();
        string? currentSection = null;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(';') || trimmed.StartsWith('#'))
                continue;

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                currentSection = trimmed[1..^1].Trim();
                if (!doc._sections.ContainsKey(currentSection))
                    doc._sections[currentSection] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            if (currentSection == null) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            doc._sections[currentSection][key] = value;
        }

        return doc;
    }

    public string? Get(string section, string key)
        => _sections.TryGetValue(section, out var values) &&
           values.TryGetValue(key, out var value)
            ? value
            : null;

    public int GetInt(string section, string key, int fallback)
        => int.TryParse(Get(section, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    public bool GetBool(string section, string key, bool fallback = false)
    {
        var raw = Get(section, key);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return raw.Equals("1", StringComparison.OrdinalIgnoreCase) ||
               raw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               raw.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    public IEnumerable<(string Name, Dictionary<string, string> Values)> EnumerateSections()
        => _sections.Select(kvp => (kvp.Key, kvp.Value));
}

public static class SmartTextReader
{
    static SmartTextReader()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    /// <summary>
    /// BOM을 우선 사용하고, BOM이 없으면 엄격한 UTF-8 → 시스템 ANSI 순으로 시도한다.
    /// Xftp 6+는 UTF-16LE, 이전 버전은 ANSI를 사용한다.
    /// </summary>
    public static string ReadAllText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return DecodeBytes(bytes);
    }

    public static string DecodeBytes(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch
        {
            try
            {
                int ansi = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
                return Encoding.GetEncoding(ansi).GetString(bytes);
            }
            catch
            {
                try { return Encoding.GetEncoding(1252).GetString(bytes); }
                catch { return Encoding.Latin1.GetString(bytes); }
            }
        }
    }
}
