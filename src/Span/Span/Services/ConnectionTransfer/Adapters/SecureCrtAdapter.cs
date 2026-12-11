using System.Text;
using System.Xml.Linq;
using Span.Models;

namespace Span.Services.ConnectionTransfer.Adapters;

/// <summary>
/// SecureCRT 설정 XML 가져오기(베스트 에포트).
/// 내보내기는 SecureCRT의 비공개 설정 스키마를 안전하게 재현할 수 없어 지원하지 않는다.
/// </summary>
public sealed class SecureCrtAdapter : IConnectionFormatAdapter
{
    public string Id => "securecrt";
    public string DisplayName => "SecureCRT";
    public bool CanImport => true;
    public bool CanExport => false;
    public string ImportFilter => "SecureCRT settings (*.xml)|*.xml";
    public string ExportFilter => string.Empty;
    public string DefaultExtension => ".xml";

    public bool CanHandle(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return text.Contains("SecureCRT", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("VanDyke", StringComparison.OrdinalIgnoreCase);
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

        foreach (var element in doc.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var host = AttributeOrChild(element, "Hostname", "HostName", "Host");
            if (string.IsNullOrWhiteSpace(host)) continue;

            var protocolRaw = AttributeOrChild(element, "Protocol", "ProtocolName");
            var protocol = ParseProtocol(protocolRaw);
            if (protocol == null) continue;

            int defaultPort = protocol == RemoteProtocol.SFTP ? 22 : 21;
            int port = int.TryParse(AttributeOrChild(element, "Port"), out var p) ? p : defaultPort;

            var conn = new ConnectionInfo
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = FirstNonEmpty(
                    AttributeOrChild(element, "Name", "SessionName", "DisplayName"),
                    host),
                Protocol = protocol.Value,
                Host = host,
                Port = port,
                Username = AttributeOrChild(element, "Username", "User", "UserName")
            };

            preview.Connections.Add(new TransferConnection
            {
                Connection = conn,
                GroupPath = BuildGroupPath(element),
                SourceFormat = "SecureCRT"
            });
        }

        if (preview.Connections.Count == 0)
            preview.Warnings.Add("No supported SecureCRT sessions were found.");

        return Task.FromResult(preview);
    }

    public Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("SecureCRT export is not supported.");

    private static RemoteProtocol? ParseProtocol(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return RemoteProtocol.SFTP;
        var upper = raw.ToUpperInvariant();
        if (upper.Contains("SFTP") || upper.Contains("SSH")) return RemoteProtocol.SFTP;
        if (upper.Contains("FTP")) return RemoteProtocol.FTP;
        return null;
    }

    private static string AttributeOrChild(XElement element, params string[] names)
    {
        foreach (var name in names)
        {
            var attribute = element.Attributes()
                .FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (attribute != null && !string.IsNullOrWhiteSpace(attribute.Value))
                return attribute.Value.Trim();

            var child = element.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (child != null && !string.IsNullOrWhiteSpace(child.Value))
                return child.Value.Trim();
        }
        return string.Empty;
    }

    private static string? BuildGroupPath(XElement element)
    {
        var names = element.Ancestors()
            .Where(a => a.Name.LocalName.Contains("Folder", StringComparison.OrdinalIgnoreCase) ||
                        a.Name.LocalName.Equals("SessionFolder", StringComparison.OrdinalIgnoreCase))
            .Select(a => AttributeOrChild(a, "Name"))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Reverse()
            .ToList();
        return names.Count == 0 ? null : string.Join("/", names);
    }

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "Connection";
}
