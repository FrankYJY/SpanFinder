using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Span.Models;

namespace Span.Services.ConnectionTransfer.Adapters;

/// <summary>PuTTY 세션(.reg) 어댑터. PuTTY는 비밀번호를 저장하지 않는다.</summary>
public sealed class PuTTYAdapter : IConnectionFormatAdapter
{
    private static readonly Regex SectionRegex =
        new(@"^\s*\[(.+)\]\s*$", RegexOptions.Compiled);
    private static readonly Regex ValueRegex =
        new(@"^\s*""([^""]+)""\s*=\s*(.+)$", RegexOptions.Compiled);

    public string Id => "putty";
    public string DisplayName => "PuTTY";
    public bool CanImport => true;
    public bool CanExport => true;
    public string ImportFilter => "PuTTY registry export (*.reg)|*.reg";
    public string ExportFilter => "PuTTY registry export (*.reg)|*.reg";
    public string DefaultExtension => ".reg";

    public bool CanHandle(string path)
        => !string.IsNullOrEmpty(path) && path.EndsWith(".reg", StringComparison.OrdinalIgnoreCase);

    public Task<ImportPreview> ImportAsync(
        string path,
        string? passphrase,
        CancellationToken cancellationToken = default)
    {
        var preview = new ImportPreview { FormatId = Id, FormatName = DisplayName };
        var text = SmartTextReader.ReadAllText(path);

        string? currentSection = null;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Flush()
        {
            if (currentSection == null || values.Count == 0) return;
            int marker = currentSection.IndexOf(@"\Sessions\", StringComparison.OrdinalIgnoreCase);
            if (marker < 0) return;

            var name = currentSection[(marker + @"\Sessions\".Length)..];
            if (string.IsNullOrWhiteSpace(name)) return;

            var protocol = values.TryGetValue("Protocol", out var proto) ? proto : "ssh";
            if (!protocol.Contains("ssh", StringComparison.OrdinalIgnoreCase) &&
                protocol != "3")
                return;

            var host = values.TryGetValue("HostName", out var h) ? h : string.Empty;
            if (string.IsNullOrWhiteSpace(host)) return;

            int port = ParseNumber(values.TryGetValue("PortNumber", out var p) ? p : null, 22);
            var conn = new ConnectionInfo
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = name,
                Protocol = RemoteProtocol.SFTP,
                Host = host,
                Port = port == 0 ? 22 : port,
                Username = values.TryGetValue("UserName", out var user) ? user : string.Empty
            };

            if (values.TryGetValue("PublicKeyFile", out var key) && !string.IsNullOrWhiteSpace(key))
            {
                conn.AuthMethod = AuthMethod.SshKey;
                conn.SshKeyPath = key;
            }

            preview.Connections.Add(new TransferConnection
            {
                Connection = conn,
                SourceFormat = "PuTTY"
            });
        }

        foreach (var rawLine in text.Split('\n'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = rawLine.TrimEnd('\r');
            var sectionMatch = SectionRegex.Match(line);
            if (sectionMatch.Success)
            {
                Flush();
                currentSection = sectionMatch.Groups[1].Value;
                values.Clear();
                continue;
            }

            var valueMatch = ValueRegex.Match(line);
            if (valueMatch.Success)
            {
                values[valueMatch.Groups[1].Value] = UnescapeString(valueMatch.Groups[2].Value.Trim());
            }
        }

        Flush();

        if (preview.Connections.Count == 0)
            preview.Warnings.Add("No PuTTY SSH sessions were found.");

        return Task.FromResult(preview);
    }

    public Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Windows Registry Editor Version 5.00");
        sb.AppendLine();

        foreach (var item in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var conn = item.Connection;
            if (conn.Protocol != RemoteProtocol.SFTP) continue;

            var name = EscapeRegistry(conn.DisplayName);
            sb.AppendLine($@"[HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\{name}]");
            sb.AppendLine($"\"HostName\"=\"{EscapeRegistry(conn.Host)}\"");
            sb.AppendLine($"\"UserName\"=\"{EscapeRegistry(conn.Username)}\"");
            sb.AppendLine($"\"PortNumber\"=dword:{conn.Port:x8}");
            sb.AppendLine("\"Protocol\"=\"ssh\"");
            if (conn.AuthMethod == AuthMethod.SshKey && !string.IsNullOrWhiteSpace(conn.SshKeyPath))
                sb.AppendLine($"\"PublicKeyFile\"=\"{EscapeRegistry(conn.SshKeyPath)}\"");
            sb.AppendLine();
        }

        File.WriteAllText(path, sb.ToString(), new UnicodeEncoding(false, true));
        return Task.CompletedTask;
    }

    private static int ParseNumber(string? raw, int fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        raw = raw.Trim();
        if (raw.StartsWith("dword:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(raw[6..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            return hex;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return value;
        return fallback;
    }

    private static string UnescapeString(string raw)
    {
        if (raw.StartsWith('"') && raw.EndsWith('"') && raw.Length >= 2)
            raw = raw[1..^1];

        return raw
            .Replace("\\\"", "\"")
            .Replace("\\\\", "\\");
    }

    private static string EscapeRegistry(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
