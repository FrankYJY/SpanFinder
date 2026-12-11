using System.Globalization;
using System.Text;
using Span.Models;

namespace Span.Services.ConnectionTransfer.Adapters;

/// <summary>
/// MobaXterm .mxtsessions / MobaXterm.ini 의 [Bookmarks] 형식.
/// MobaXterm의 "bookmark"는 세션 자체이며, 로컬/원격 경로 쌍 북마크는 없다.
/// 비밀번호는 내보내지 않고, ENC: 값은 가져오지 않는다.
/// </summary>
public sealed class MobaXtermAdapter : IConnectionFormatAdapter
{
    static MobaXtermAdapter()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    public string Id => "mobaxterm";
    public string DisplayName => "MobaXterm";
    public bool CanImport => true;
    public bool CanExport => true;
    public string ImportFilter => "MobaXterm sessions (*.mxtsessions;*.ini)|*.mxtsessions;*.ini";
    public string ExportFilter => "MobaXterm sessions (*.mxtsessions)|*.mxtsessions";
    public string DefaultExtension => ".mxtsessions";

    public bool CanHandle(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (path.EndsWith(".mxtsessions", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return text.Contains("[Bookmarks", StringComparison.OrdinalIgnoreCase) &&
                   (text.Contains("#109#", StringComparison.Ordinal) ||
                    text.Contains("#130#", StringComparison.Ordinal) ||
                    text.Contains("MobaXterm", StringComparison.OrdinalIgnoreCase));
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

        foreach (var (sectionName, values) in ini.EnumerateSections())
        {
            if (!sectionName.StartsWith("Bookmarks", StringComparison.OrdinalIgnoreCase))
                continue;

            var groupPath = values.TryGetValue("SubRep", out var subRep) &&
                            !string.IsNullOrWhiteSpace(subRep)
                ? subRep.Replace('\\', '/')
                : null;

            foreach (var (name, value) in values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (name.Equals("SubRep", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("ImgNum", StringComparison.OrdinalIgnoreCase))
                    continue;

                var parsed = ParseSession(name, value, groupPath);
                if (parsed != null)
                    preview.Connections.Add(parsed);
            }
        }

        if (preview.Connections.Count == 0)
            preview.Warnings.Add("No supported MobaXterm SSH/FTP sessions were found.");

        return Task.FromResult(preview);
    }

    private static TransferConnection? ParseSession(
        string name,
        string value,
        string? groupPath)
    {
        var raw = value.Trim();
        if (!raw.StartsWith('#')) return null;

        var parts = raw.Split('#');
        if (parts.Length < 3) return null;

        string type = parts[1];
        var fields = parts[2].Split('%');
        if (fields.Length < 4) return null;

        // fields: [0]=subtype, [1]=host, [2]=port, [3]=user, [4]=password
        string host = fields[1];
        string portText = fields[2];
        string user = fields[3];
        string password = fields.Length > 4 ? fields[4] : string.Empty;

        if (string.IsNullOrWhiteSpace(host)) return null;

        RemoteProtocol protocol;
        int defaultPort;
        switch (type)
        {
            case "109": // SSH / SFTP
                protocol = RemoteProtocol.SFTP;
                defaultPort = 22;
                break;
            case "130": // FTP
                protocol = RemoteProtocol.FTP;
                defaultPort = 21;
                break;
            default:
                return null;
        }

        int port = int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
            ? p
            : defaultPort;

        var conn = new ConnectionInfo
        {
            Id = Guid.NewGuid().ToString("N"),
            DisplayName = name,
            Protocol = protocol,
            Host = host,
            Port = port,
            Username = user
        };

        var transfer = new TransferConnection
        {
            Connection = conn,
            GroupPath = groupPath,
            SourceFormat = "MobaXterm"
        };

        if (!string.IsNullOrEmpty(password))
        {
            if (password.StartsWith("ENC:", StringComparison.OrdinalIgnoreCase))
                transfer.Warnings.Add("MobaXterm encrypted password was not imported.");
            else
                transfer.Password = password;
        }

        return transfer;
    }

    public Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
    {
        var supported = connections
            .Where(c => c.Connection.Protocol is RemoteProtocol.SFTP or RemoteProtocol.FTP)
            .ToList();

        var groups = supported
            .GroupBy(c => string.IsNullOrWhiteSpace(c.GroupPath) ? string.Empty : c.GroupPath!)
            .ToList();

        var sb = new StringBuilder();
        int index = 0;
        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var section = index == 0 ? "[Bookmarks]" : $"[Bookmarks_{index}]";
            sb.AppendLine(section);
            sb.AppendLine($"SubRep={group.Key.Replace('/', '\\')}");
            sb.AppendLine($"ImgNum={(index == 0 ? 42 : 41)}");

            foreach (var item in group)
            {
                var conn = item.Connection;
                string prefix = conn.Protocol == RemoteProtocol.SFTP ? "#109#0" : "#130#2";
                string name = SanitizeName(conn.DisplayName);
                string template =
                    $"{prefix}%{conn.Host}%{conn.Port}%{conn.Username}%%-1%-1%%%%%0%0%0%%1080%%0%0%1" +
                    "#MobaFont%10%0%0%0%15%236,236,236%30,30,30%180,180,192%0%-1%0%%xterm%-1%-1%_Std_Colors_0_%80%24%0%1%-1%<none>%%0#0# #-1";
                sb.AppendLine($"{name}={template}");
            }

            sb.AppendLine();
            index++;
        }

        Encoding encoding;
        try { encoding = Encoding.GetEncoding(1252); }
        catch { encoding = Encoding.Latin1; }

        File.WriteAllText(path, sb.ToString(), encoding);
        return Task.CompletedTask;
    }

    private static string SanitizeName(string name)
    {
        var cleaned = name.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Session" : cleaned;
    }
}
