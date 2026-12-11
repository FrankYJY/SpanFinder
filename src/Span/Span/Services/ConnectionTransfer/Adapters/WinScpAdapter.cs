using System.Globalization;
using System.Text;
using Span.Models;

namespace Span.Services.ConnectionTransfer.Adapters;

/// <summary>WinSCP INI 세션 어댑터.</summary>
public sealed class WinScpAdapter : IConnectionFormatAdapter
{
    public string Id => "winscp";
    public string DisplayName => "WinSCP";
    public bool CanImport => true;
    public bool CanExport => true;
    public string ImportFilter => "WinSCP configuration (*.ini)|*.ini";
    public string ExportFilter => "WinSCP configuration (*.ini)|*.ini";
    public string DefaultExtension => ".ini";

    public bool CanHandle(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return text.Contains("[Sessions", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("HostName=", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public Task<ImportPreview> ImportAsync(
        string path,
        string? passphrase,
        CancellationToken cancellationToken = default)
    {
        var preview = new ImportPreview { FormatId = Id, FormatName = DisplayName };
        var ini = IniDocument.Parse(SmartTextReader.ReadAllText(path));

        foreach (var (section, values) in ini.EnumerateSections())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!section.StartsWith("Sessions\\", StringComparison.OrdinalIgnoreCase) &&
                !section.StartsWith("Sessions/", StringComparison.OrdinalIgnoreCase))
                continue;

            values.TryGetValue("HostName", out var host);
            if (string.IsNullOrWhiteSpace(host)) continue;

            var (protocol, ftpsMode) = ParseProtocol(
                values.TryGetValue("FSProtocol", out var fs) ? fs : null);
            if (protocol == null)
            {
                preview.Warnings.Add($"Skipped unsupported WinSCP protocol: {section}");
                continue;
            }

            int defaultPort = protocol switch
            {
                RemoteProtocol.SFTP => 22,
                RemoteProtocol.FTPS => ftpsMode == FtpsEncryptionMode.Implicit ? 990 : 21,
                _ => 21
            };
            int port = values.TryGetValue("PortNumber", out var portText) &&
                       int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
                ? p
                : defaultPort;

            var fullPath = section["Sessions\\".Length..].Replace('/', '\\');
            var lastSlash = fullPath.LastIndexOf('\\');
            string name = lastSlash >= 0 ? fullPath[(lastSlash + 1)..] : fullPath;
            string? groupPath = lastSlash > 0 ? fullPath[..lastSlash].Replace('\\', '/') : null;

            var conn = new ConnectionInfo
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = string.IsNullOrWhiteSpace(name) ? host : name,
                Protocol = protocol.Value,
                Host = host,
                Port = port,
                Username = values.TryGetValue("UserName", out var user) ? user : string.Empty,
                FtpsMode = ftpsMode,
                DefaultLocalPath = NullIfWhite(values.TryGetValue("LocalDirectory", out var local) ? local : null),
                DefaultRemotePath = NullIfWhite(values.TryGetValue("RemoteDirectory", out var remote) ? remote : null)
            };

            var transfer = new TransferConnection
            {
                Connection = conn,
                GroupPath = groupPath,
                SourceFormat = "WinSCP"
            };

            // WinSCP passwords are protected per machine; do not attempt to import.
            if (values.TryGetValue("Password", out var password) && !string.IsNullOrWhiteSpace(password))
                transfer.Warnings.Add("WinSCP password was not imported.");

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
            preview.Warnings.Add("No WinSCP sessions were found.");

        return Task.FromResult(preview);
    }

    public Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        foreach (var item in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var conn = item.Connection;
            if (conn.Protocol == RemoteProtocol.SMB) continue;

            var group = item.GroupPath?.Replace('/', '\\');
            var sectionPath = string.IsNullOrWhiteSpace(group)
                ? conn.DisplayName
                : $"{group}\\{conn.DisplayName}";
            sectionPath = EscapeSectionPath(sectionPath);

            sb.AppendLine($"[Sessions\\{sectionPath}]");
            sb.AppendLine($"HostName={conn.Host}");
            sb.AppendLine($"UserName={conn.Username}");
            sb.AppendLine($"PortNumber={conn.Port}");
            sb.AppendLine($"FSProtocol={(conn.Protocol == RemoteProtocol.SFTP ? 1 : 2)}");
            if (!string.IsNullOrWhiteSpace(conn.DefaultLocalPath))
                sb.AppendLine($"LocalDirectory={conn.DefaultLocalPath}");
            if (!string.IsNullOrWhiteSpace(conn.DefaultRemotePath))
                sb.AppendLine($"RemoteDirectory={conn.DefaultRemotePath}");
            sb.AppendLine();
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return Task.CompletedTask;
    }

    private static (RemoteProtocol? Protocol, FtpsEncryptionMode Mode) ParseProtocol(string? value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
            return (RemoteProtocol.SFTP, FtpsEncryptionMode.Explicit);

        return code switch
        {
            0 or 1 => (RemoteProtocol.SFTP, FtpsEncryptionMode.Explicit),
            2 => (RemoteProtocol.FTP, FtpsEncryptionMode.Explicit),
            _ => (null, FtpsEncryptionMode.Explicit)
        };
    }

    private static string EscapeSectionPath(string value)
        => value.Replace("%", "%25").Replace(" ", "%20");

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
            RemotePath = remotePath.StartsWith('/') ? remotePath : "/" + remotePath
        };
        return copy.ToUri();
    }
}
