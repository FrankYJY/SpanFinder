using System.Globalization;
using System.Text;
using Span.Models;

namespace Span.Services.ConnectionTransfer.Adapters;

/// <summary>
/// 범용 CSV 어댑터. 다른 도구가 없거나 커스텀 목록을 옮길 때 사용하는 공통 형식.
/// 비밀번호는 명시적으로 포함을 선택한 경우에만 내보낸다.
/// </summary>
public sealed class CsvAdapter : IConnectionFormatAdapter
{
    private static readonly string[] DefaultHeader =
    {
        "Name", "Protocol", "Host", "Port", "Username", "Password",
        "Group", "LocalPath", "RemotePath", "Tags", "Notes", "KeyPath", "UncPath"
    };

    public string Id => "csv";
    public string DisplayName => "CSV";
    public bool CanImport => true;
    public bool CanExport => true;
    public string ImportFilter => "CSV (*.csv)|*.csv";
    public string ExportFilter => "CSV (*.csv)|*.csv";
    public string DefaultExtension => ".csv";

    public bool CanHandle(string path)
        => !string.IsNullOrEmpty(path) && path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);

    public Task<ImportPreview> ImportAsync(
        string path,
        string? passphrase,
        CancellationToken cancellationToken = default)
    {
        var preview = new ImportPreview { FormatId = Id, FormatName = DisplayName };
        var text = SmartTextReader.ReadAllText(path);
        var rows = ParseRows(text);
        if (rows.Count == 0)
        {
            preview.Warnings.Add("The CSV file is empty.");
            return Task.FromResult(preview);
        }

        var header = rows[0];
        bool hasHeader = header.Any(h =>
            h.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
            h.Equals("Protocol", StringComparison.OrdinalIgnoreCase) ||
            h.Equals("HostName", StringComparison.OrdinalIgnoreCase));

        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int startRow = 0;
        if (hasHeader)
        {
            for (int i = 0; i < header.Count; i++)
                map[header[i].Trim()] = i;
            startRow = 1;
        }
        else
        {
            for (int i = 0; i < DefaultHeader.Length; i++)
                map[DefaultHeader[i]] = i;
        }

        for (int r = startRow; r < rows.Count; r++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = rows[r];
            if (row.All(string.IsNullOrWhiteSpace)) continue;

            string host = Get(row, map, "Host", "HostName", "Server");
            string unc = Get(row, map, "UncPath", "Share");
            if (string.IsNullOrWhiteSpace(host) && string.IsNullOrWhiteSpace(unc)) continue;

            var protocol = ParseProtocol(Get(row, map, "Protocol", "Type"));
            int defaultPort = protocol switch
            {
                RemoteProtocol.SFTP => 22,
                RemoteProtocol.FTPS => 21,
                RemoteProtocol.SMB => 445,
                _ => 21
            };
            int port = int.TryParse(Get(row, map, "Port"), out var p) ? p : defaultPort;

            var conn = new ConnectionInfo
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = FirstNonEmpty(
                    Get(row, map, "Name", "DisplayName"),
                    host,
                    unc),
                Protocol = protocol,
                Host = host,
                Port = port,
                Username = Get(row, map, "Username", "User"),
                RemotePath = NormalizeRemotePath(Get(row, map, "Path", "RemotePath")),
                UncPath = NullIfWhite(unc),
                Notes = NullIfWhite(Get(row, map, "Notes")),
                DefaultLocalPath = NullIfWhite(Get(row, map, "LocalPath")),
                DefaultRemotePath = NullIfWhite(Get(row, map, "RemotePath"))
            };

            var keyPath = Get(row, map, "KeyPath", "IdentityFile");
            if (!string.IsNullOrWhiteSpace(keyPath))
            {
                conn.AuthMethod = AuthMethod.SshKey;
                conn.SshKeyPath = keyPath;
            }

            var transfer = new TransferConnection
            {
                Connection = conn,
                GroupPath = NullIfWhite(Get(row, map, "Group", "Folder")),
                Password = NullIfWhite(Get(row, map, "Password")),
                SourceFormat = "CSV"
            };

            var tags = Get(row, map, "Tags");
            if (!string.IsNullOrWhiteSpace(tags))
                conn.Tags = tags.Split(new[] { ';', ',', '|' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => t.Trim()).Where(t => t.Length > 0).ToList();

            if (!string.IsNullOrWhiteSpace(conn.DefaultLocalPath) ||
                !string.IsNullOrWhiteSpace(conn.DefaultRemotePath))
            {
                transfer.Bookmarks.Add(new LocationBookmark
                {
                    Id = Guid.NewGuid().ToString("N"),
                    ConnectionId = conn.Id,
                    Name = "Default",
                    LocalPath = conn.DefaultLocalPath,
                    RemotePath = string.IsNullOrWhiteSpace(conn.DefaultRemotePath)
                        ? null
                        : BuildRemoteUri(conn, conn.DefaultRemotePath)
                });
            }

            preview.Connections.Add(transfer);
        }

        if (preview.Connections.Count == 0)
            preview.Warnings.Add("No connections were found in the CSV file.");

        return Task.FromResult(preview);
    }

    public Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", DefaultHeader.Select(Escape)));

        foreach (var item in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var conn = item.Connection;
            var values = new[]
            {
                conn.DisplayName,
                conn.Protocol.ToString(),
                conn.Host,
                conn.Port.ToString(CultureInfo.InvariantCulture),
                conn.Username,
                options.IncludePasswords ? item.Password ?? string.Empty : string.Empty,
                item.GroupPath ?? string.Empty,
                conn.DefaultLocalPath ?? string.Empty,
                conn.DefaultRemotePath ?? string.Empty,
                string.Join(";", conn.Tags),
                conn.Notes ?? string.Empty,
                conn.SshKeyPath ?? string.Empty,
                conn.UncPath ?? string.Empty
            };
            sb.AppendLine(string.Join(",", values.Select(Escape)));
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return Task.CompletedTask;
    }

    private static RemoteProtocol ParseProtocol(string raw)
    {
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
        {
            return code switch
            {
                0 => RemoteProtocol.SFTP,
                1 => RemoteProtocol.FTP,
                2 => RemoteProtocol.FTPS,
                3 => RemoteProtocol.SMB,
                _ => RemoteProtocol.SFTP
            };
        }

        if (Enum.TryParse<RemoteProtocol>(raw, true, out var parsed))
            return parsed;
        return RemoteProtocol.SFTP;
    }

    private static List<List<string>> ParseRows(string text)
    {
        var rows = new List<List<string>>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0 && rows.Count == 0) continue;
            rows.Add(ParseLine(line));
        }
        return rows;
    }

    private static List<string> ParseLine(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else quoted = false;
                }
                else current.Append(c);
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ',')
            {
                result.Add(current.ToString().Trim());
                current.Clear();
            }
            else current.Append(c);
        }

        result.Add(current.ToString().Trim());
        return result;
    }

    private static string Get(List<string> row, Dictionary<string, int> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var index) && index >= 0 && index < row.Count)
                return row[index].Trim();
        }
        return string.Empty;
    }

    private static string Escape(string value)
    {
        value ??= string.Empty;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "Connection";

    private static string NormalizeRemotePath(string value)
        => string.IsNullOrWhiteSpace(value) ? "/" : value.StartsWith('/') ? value : "/" + value;

    private static string? NullIfWhite(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string BuildRemoteUri(ConnectionInfo conn, string remotePath)
    {
        var copy = new ConnectionInfo
        {
            Protocol = conn.Protocol,
            Host = conn.Host,
            Port = conn.Port,
            Username = conn.Username,
            RemotePath = NormalizeRemotePath(remotePath)
        };
        return copy.ToUri();
    }
}
