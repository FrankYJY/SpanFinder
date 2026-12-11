using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Span.Models;

namespace Span.Services.ConnectionTransfer.Adapters;

/// <summary>FileZilla Site Manager XML 어댑터.</summary>
public sealed class FileZillaAdapter : IConnectionFormatAdapter
{
    public string Id => "filezilla";
    public string DisplayName => "FileZilla";
    public bool CanImport => true;
    public bool CanExport => true;
    public string ImportFilter => "FileZilla sites (*.xml)|*.xml";
    public string ExportFilter => "FileZilla sites (*.xml)|*.xml";
    public string DefaultExtension => ".xml";

    public bool CanHandle(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return text.Contains("FileZilla", StringComparison.OrdinalIgnoreCase) &&
                   text.Contains("<Server", StringComparison.OrdinalIgnoreCase);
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
        var doc = XDocument.Load(path);

        foreach (var server in doc.Descendants()
                     .Where(e => e.Name.LocalName.Equals("Server", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string host = Value(server, "Host");
            if (string.IsNullOrWhiteSpace(host)) continue;

            var (protocol, ftpsMode) = ParseProtocol(Value(server, "Protocol"));
            int defaultPort = protocol switch
            {
                RemoteProtocol.SFTP => 22,
                RemoteProtocol.FTPS => ftpsMode == FtpsEncryptionMode.Implicit ? 990 : 21,
                _ => 21
            };
            int port = int.TryParse(Value(server, "Port"), out var p) ? p : defaultPort;

            var conn = new ConnectionInfo
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = Value(server, "Name") is { Length: > 0 } name ? name : host,
                Protocol = protocol,
                Host = host,
                Port = port,
                Username = Value(server, "User"),
                FtpsMode = ftpsMode,
                DefaultLocalPath = NullIfWhite(Value(server, "LocalDir")),
                DefaultRemotePath = NullIfWhite(Value(server, "RemoteDir"))
            };

            var transfer = new TransferConnection
            {
                Connection = conn,
                SourceFormat = "FileZilla"
            };

            var passElement = server.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals("Pass", StringComparison.OrdinalIgnoreCase));
            if (passElement != null)
            {
                var password = DecodePassword(passElement);
                if (!string.IsNullOrEmpty(password))
                    transfer.Password = password;
                else if (!string.IsNullOrWhiteSpace(passElement.Value))
                    transfer.Warnings.Add("FileZilla password is protected and was not imported.");
            }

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
                        : BuildRemoteUri(conn, conn.DefaultRemotePath),
                    SyncBrowsing = Value(server, "SyncBrowsing") is "1" or "true"
                });
            }

            preview.Connections.Add(transfer);
        }

        if (preview.Connections.Count == 0)
            preview.Warnings.Add("No FileZilla sites were found.");

        return Task.FromResult(preview);
    }

    public Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
    {
        var root = new XElement("FileZilla3",
            new XElement("Servers"));

        var servers = root.Element("Servers")!;
        foreach (var item in connections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var conn = item.Connection;
            if (conn.Protocol == RemoteProtocol.SMB) continue;

            var server = new XElement("Server",
                new XElement("Host", conn.Host),
                new XElement("Port", conn.Port),
                new XElement("Protocol", ProtocolCode(conn)),
                new XElement("Type", 0),
                new XElement("User", conn.Username),
                new XElement("Logontype", 1),
                new XElement("Name", conn.DisplayName),
                new XElement("LocalDir", conn.DefaultLocalPath ?? string.Empty),
                new XElement("RemoteDir", conn.DefaultRemotePath ?? string.Empty),
                new XElement("SyncBrowsing", 0));

            if (options.IncludePasswords && !string.IsNullOrEmpty(item.Password))
            {
                server.Add(new XElement("Pass",
                    new XAttribute("encoding", "base64"),
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(item.Password))));
            }

            servers.Add(server);
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            root);
        doc.Save(path);
        return Task.CompletedTask;
    }

    private static (RemoteProtocol Protocol, FtpsEncryptionMode Mode) ParseProtocol(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
        {
            return code switch
            {
                1 => (RemoteProtocol.SFTP, FtpsEncryptionMode.Explicit),
                3 => (RemoteProtocol.FTPS, FtpsEncryptionMode.Implicit),
                4 => (RemoteProtocol.FTPS, FtpsEncryptionMode.Explicit),
                _ => (RemoteProtocol.FTP, FtpsEncryptionMode.Explicit)
            };
        }

        var upper = value.ToUpperInvariant();
        if (upper.Contains("SFTP")) return (RemoteProtocol.SFTP, FtpsEncryptionMode.Explicit);
        if (upper.Contains("FTPS")) return (RemoteProtocol.FTPS,
            upper.Contains("IMPLICIT") ? FtpsEncryptionMode.Implicit : FtpsEncryptionMode.Explicit);
        return (RemoteProtocol.FTP, FtpsEncryptionMode.Explicit);
    }

    private static int ProtocolCode(ConnectionInfo conn) => conn.Protocol switch
    {
        RemoteProtocol.SFTP => 1,
        RemoteProtocol.FTPS when conn.FtpsMode == FtpsEncryptionMode.Implicit => 3,
        RemoteProtocol.FTPS => 4,
        _ => 0
    };

    private static string DecodePassword(XElement passElement)
    {
        var text = passElement.Value?.Trim() ?? string.Empty;
        if (text.Length == 0) return string.Empty;

        if (!string.Equals(passElement.Attribute("encoding")?.Value, "base64",
                StringComparison.OrdinalIgnoreCase))
            return text;

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(text));
            // Master-password encrypted values usually decode to binary; do not import garbage.
            return decoded.Any(c => char.IsControl(c) && c != '\r' && c != '\n' && c != '\t')
                ? string.Empty
                : decoded;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Value(XElement parent, string name)
        => parent.Elements()
               .FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))
               ?.Value?.Trim() ?? string.Empty;

    private static string? NullIfWhite(string value)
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
