using System.Text;
using System.Xml.Linq;
using Span.Models;

namespace Span.Services.ConnectionTransfer.Adapters;

/// <summary>
/// mRemoteNG confCons.xml 가져오기(베스트 에포트).
/// 내보내기는 mRemoteNG 스키마를 안전하게 재현할 수 없어 지원하지 않는다.
/// </summary>
public sealed class MRemoteNgAdapter : IConnectionFormatAdapter
{
    public string Id => "mremoteng";
    public string DisplayName => "mRemoteNG";
    public bool CanImport => true;
    public bool CanExport => false;
    public string ImportFilter => "mRemoteNG connections (*.xml)|*.xml";
    public string ExportFilter => string.Empty;
    public string DefaultExtension => ".xml";

    public bool CanHandle(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return text.Contains("mRemoteNG", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("<Connections", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public Task<ImportPreview> ImportAsync(
        string path,
        string? passphrase,
        CancellationToken cancellationToken = default)
    {
        var preview = new ImportPreview { FormatId = Id, FormatName = DisplayName };
        var doc = XDocument.Load(path);

        foreach (var node in doc.Descendants()
                     .Where(e => e.Name.LocalName.Equals("Node", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = Attribute(node, "Type");
            var host = Attribute(node, "Hostname", "Host");
            if (string.IsNullOrWhiteSpace(host)) continue;
            if (!string.IsNullOrWhiteSpace(type) &&
                !type.Contains("Connection", StringComparison.OrdinalIgnoreCase) &&
                !type.Contains("SSH", StringComparison.OrdinalIgnoreCase) &&
                !type.Contains("FTP", StringComparison.OrdinalIgnoreCase))
                continue;

            var protocolRaw = Attribute(node, "Protocol").ToUpperInvariant();
            RemoteProtocol? protocol = protocolRaw switch
            {
                var upper when upper.Contains("SSH") || upper.Contains("SFTP") => RemoteProtocol.SFTP,
                var upper when upper.Contains("FTP") => RemoteProtocol.FTP,
                _ => null
            };
            if (protocol == null) continue;

            int defaultPort = protocol == RemoteProtocol.SFTP ? 22 : 21;
            int port = int.TryParse(Attribute(node, "Port"), out var parsedPort) ? parsedPort : defaultPort;

            var conn = new ConnectionInfo
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = FirstNonEmpty(Attribute(node, "Name"), host),
                Protocol = protocol.Value,
                Host = host,
                Port = port,
                Username = Attribute(node, "Username", "User")
            };

            var groupNames = node.Ancestors()
                .Where(a => a.Name.LocalName.Equals("Node", StringComparison.OrdinalIgnoreCase))
                .Select(a => Attribute(a, "Name"))
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Reverse()
                .ToList();

            preview.Connections.Add(new TransferConnection
            {
                Connection = conn,
                GroupPath = groupNames.Count == 0 ? null : string.Join("/", groupNames),
                SourceFormat = "mRemoteNG"
            });
        }

        if (preview.Connections.Count == 0)
            preview.Warnings.Add("No supported mRemoteNG connections were found.");

        return Task.FromResult(preview);
    }

    public Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("mRemoteNG export is not supported.");

    private static string Attribute(XElement element, params string[] names)
    {
        foreach (var name in names)
        {
            var attribute = element.Attributes()
                .FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (attribute != null && !string.IsNullOrWhiteSpace(attribute.Value))
                return attribute.Value.Trim();
        }
        return string.Empty;
    }

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "Connection";
}
