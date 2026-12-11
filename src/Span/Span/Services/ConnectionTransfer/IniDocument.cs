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
        => DecodeBytes(bytes, GetSystemAnsiCodePage());

    internal static string DecodeBytes(byte[] bytes, int systemCodePage)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

        // Strict UTF-8 first: modern Xftp/MobaXterm/FileZilla exports use it.
        try
        {
            return new UTF8Encoding(
                    encoderShouldEmitUTF8Identifier: false,
                    throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch { }

        // Legacy exports are often ANSI/GBK. Do not rely on the OS ANSI codepage:
        // an English Windows install would decode Chinese GBK bytes as CP1252 and
        // turn every name into '?'. Score the candidates and prefer real CJK text.
        var codePages = new List<int> { systemCodePage, 54936, 936, 950, 932, 949, 1252 };
        string? bestText = null;
        int bestScore = int.MinValue;

        foreach (var codePage in codePages.Distinct())
        {
            if (codePage <= 0) continue;
            try
            {
                var encoding = Encoding.GetEncoding(
                    codePage,
                    EncoderFallback.ReplacementFallback,
                    DecoderFallback.ExceptionFallback);
                var text = encoding.GetString(bytes);
                int score = ScoreDecodedText(text);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestText = text;
                }
            }
            catch
            {
                // Invalid byte sequence for this codepage; try the next one.
            }
        }

        return bestText ?? Encoding.Latin1.GetString(bytes);
    }

    private static int GetSystemAnsiCodePage()
    {
        try { return CultureInfo.CurrentCulture.TextInfo.ANSICodePage; }
        catch { return 1252; }
    }

    private static int ScoreDecodedText(string text)
    {
        int score = 0;
        foreach (char c in text)
        {
            if (c >= '一' && c <= '鿿') score += 4;       // CJK Unified
            else if (c >= '㐀' && c <= '䶿') score += 3;  // CJK Extension A
            else if (c >= '぀' && c <= 'ヿ') score += 3;  // Kana
            else if (c >= '가' && c <= '힯') score += 3;  // Hangul
            else if (c == '�') score -= 50;
            else if (char.IsControl(c) && c != '\r' && c != '\n' && c != '\t') score -= 20;
            else if (c == '?') score -= 2;
        }
        return score;
    }
}
