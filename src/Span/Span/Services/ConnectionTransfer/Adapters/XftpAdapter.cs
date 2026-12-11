using System.IO.Compression;
using System.Text;
using Span.Models;

namespace Span.Services.ConnectionTransfer.Adapters;

/// <summary>
/// NetSarang Xftp 어댑터.
/// 가져오기: Sessions 폴더, 개별 .xfp, 또는 .xts(ZIP) 번들.
/// 내보내기: 선택한 연결만 담은 .xts(ZIP of .xfp). Xftp 비밀번호 암호화는 재현하지 않으며,
/// 비밀번호는 내보내지 않는다.
/// </summary>
public sealed class XftpAdapter : IConnectionFormatAdapter
{
    public string Id => "xftp";
    public string DisplayName => "Xftp";
    public bool CanImport => true;
    public bool CanExport => true;
    public string ImportFilter => "Xftp sessions (*.xts;*.xfp)|*.xts;*.xfp|Zip archive (*.zip)|*.zip";
    public string ExportFilter => "Xftp session bundle (*.xts)|*.xts";
    public string DefaultExtension => ".xts";

    public bool CanHandle(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (Directory.Exists(path)) return true;
        return path.EndsWith(".xfp", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".xts", StringComparison.OrdinalIgnoreCase);
    }

    public Task<ImportPreview> ImportAsync(
        string path,
        string? passphrase,
        CancellationToken cancellationToken = default)
    {
        var preview = new ImportPreview { FormatId = Id, FormatName = DisplayName };

        if (Directory.Exists(path))
        {
            var root = Path.GetFullPath(path);
            foreach (var file in Directory.EnumerateFiles(root, "*.xfp", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, Path.GetDirectoryName(file) ?? root);
                AddParsed(preview, file, SmartTextReader.ReadAllText(file),
                    relative == "." ? null : relative.Replace('\\', '/'));
            }
        }
        else if (path.EndsWith(".xfp", StringComparison.OrdinalIgnoreCase))
        {
            AddParsed(preview, path, SmartTextReader.ReadAllText(path), null);
        }
        else
        {
            using var archive = ZipFile.OpenRead(path);
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entry.FullName.EndsWith(".xfp", StringComparison.OrdinalIgnoreCase))
                    continue;

                using var stream = entry.Open();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                var text = SmartTextReader.DecodeBytes(ms.ToArray());
                var group = Path.GetDirectoryName(entry.FullName)?.Replace('\\', '/');
                group = group == null ? null : DecodeZipPath(group);
                AddParsed(preview, DecodeZipEntryName(entry.Name), text, group);
            }
        }

        if (preview.Connections.Count == 0)
            preview.Warnings.Add("No Xftp sessions were found.");

        return Task.FromResult(preview);
    }

    private static void AddParsed(
        ImportPreview preview,
        string sourceName,
        string text,
        string? groupPath)
    {
        var ini = IniDocument.Parse(text);
        var host = ini.Get("Connection", "Host");
        if (string.IsNullOrWhiteSpace(host)) return;

        int code = ini.GetInt("Connection", "Protocol", 1);
        bool useSsl = ini.GetBool("Connection", "UseSSL") ||
                      ini.GetBool("Connection", "SSL") ||
                      ini.GetBool("Connection", "Ftps") ||
                      code == 2;

        RemoteProtocol protocol;
        FtpsEncryptionMode ftpsMode = FtpsEncryptionMode.Explicit;
        if (useSsl)
        {
            protocol = RemoteProtocol.FTPS;
            ftpsMode = ini.GetBool("Connection", "Implicit")
                ? FtpsEncryptionMode.Implicit
                : FtpsEncryptionMode.Explicit;
        }
        else
        {
            protocol = code == 1 ? RemoteProtocol.SFTP : RemoteProtocol.FTP;
        }

        int defaultPort = protocol switch
        {
            RemoteProtocol.SFTP => 22,
            RemoteProtocol.FTPS => ftpsMode == FtpsEncryptionMode.Implicit ? 990 : 21,
            _ => 21
        };
        int port = ini.GetInt("Connection", "Port", defaultPort);

        var name = ini.Get("SessionInfo", "Name");
        if (string.IsNullOrWhiteSpace(name))
            name = Path.GetFileNameWithoutExtension(sourceName);

        var conn = new ConnectionInfo
        {
            Id = Guid.NewGuid().ToString("N"),
            DisplayName = name,
            Protocol = protocol,
            Host = host,
            Port = port,
            Username = ini.Get("Connection", "UserName") ?? string.Empty,
            FtpsMode = ftpsMode,
            RemotePath = NormalizeRemotePath(ini.Get("InitialFolder", "Remote")),
            DefaultLocalPath = NullIfWhite(ini.Get("InitialFolder", "Local")),
            DefaultRemotePath = NullIfWhite(ini.Get("InitialFolder", "Remote"))
        };

        var keyPath = ini.Get("Connection", "UserKey")
            ?? ini.Get("Connection", "PrivateKey")
            ?? ini.Get("Connection", "IdentityFile")
            ?? ini.Get("Authentication", "UserKey");
        if (!string.IsNullOrWhiteSpace(keyPath))
        {
            conn.AuthMethod = AuthMethod.SshKey;
            conn.SshKeyPath = keyPath;
        }

        var transfer = new TransferConnection
        {
            Connection = conn,
            GroupPath = groupPath,
            SourceFormat = "Xftp"
        };

        if (!string.IsNullOrWhiteSpace(ini.Get("Connection", "Password")))
            transfer.Warnings.Add("Xftp passwords are encrypted and were not imported.");

        // Xftp 6+ bookmarks live in the session file. The exact INI keys are undocumented;
        // parse the common shapes tolerantly and ignore anything we cannot understand.
        foreach (var (section, values) in ini.EnumerateSections())
        {
            if (!section.Contains("Bookmark", StringComparison.OrdinalIgnoreCase)) continue;

            string? local = FirstNonEmpty(values, "Local", "LocalPath", "LocalFolder", "LocalDir");
            string? remote = FirstNonEmpty(values, "Remote", "RemotePath", "RemoteFolder", "RemoteDir");
            if (string.IsNullOrWhiteSpace(local) && string.IsNullOrWhiteSpace(remote)) continue;

            transfer.Bookmarks.Add(new LocationBookmark
            {
                Id = Guid.NewGuid().ToString("N"),
                ConnectionId = conn.Id,
                Name = FirstNonEmpty(values, "Name", "BookmarkName") ?? section,
                LocalPath = NullIfWhite(local),
                RemotePath = string.IsNullOrWhiteSpace(remote)
                    ? null
                    : BuildRemoteUri(conn, remote),
                SyncBrowsing = false
            });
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
                    : BuildRemoteUri(conn, conn.DefaultRemotePath)
            });
        }

        preview.Connections.Add(transfer);
    }

    public Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
    {
        string? tempPath = path + ".tmp";
        if (File.Exists(tempPath)) File.Delete(tempPath);

        using (var archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in connections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var conn = item.Connection;
                if (conn.Protocol == RemoteProtocol.SMB) continue;

                var group = item.GroupPath?.Replace('/', '\\');
                var fileName = MakeUniqueName(SanitizeFileName(conn.DisplayName), usedNames) + ".xfp";
                var entryName = string.IsNullOrWhiteSpace(group)
                    ? fileName
                    : $"{group.Replace('\\', '/')}/{fileName}";

                var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                using var stream = entry.Open();
                var bytes = Encoding.Unicode.GetPreamble()
                    .Concat(Encoding.Unicode.GetBytes(BuildXfp(conn)))
                    .ToArray();
                stream.Write(bytes);
            }

            var readme = archive.CreateEntry("README.txt", CompressionLevel.Optimal);
            using var writer = new StreamWriter(readme.Open(), new UTF8Encoding(false));
            writer.WriteLine("Generated by SPAN Finder.");
            writer.WriteLine("Import this .xts file in Xftp via File > Import.");
            writer.WriteLine("Passwords are NOT included because Xftp encrypts them per machine.");
            writer.WriteLine("Re-enter passwords in Xftp after import, or use SSH key authentication.");
        }

        if (File.Exists(path)) File.Delete(path);
        File.Move(tempPath, path);
        return Task.CompletedTask;
    }

    private static string BuildXfp(ConnectionInfo conn)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[SessionInfo]");
        sb.AppendLine("Version=7.0");
        sb.AppendLine($"Name={conn.DisplayName}");
        sb.AppendLine();
        sb.AppendLine("[Connection]");
        sb.AppendLine($"Host={conn.Host}");
        sb.AppendLine($"Protocol={(conn.Protocol == RemoteProtocol.SFTP ? 1 : 0)}");
        sb.AppendLine($"Port={conn.Port}");
        sb.AppendLine($"UserName={conn.Username}");
        sb.AppendLine("Password=");
        if (conn.Protocol == RemoteProtocol.FTPS)
        {
            sb.AppendLine("UseSSL=1");
            if (conn.FtpsMode == FtpsEncryptionMode.Implicit)
                sb.AppendLine("Implicit=1");
        }
        sb.AppendLine();
        sb.AppendLine("[InitialFolder]");
        sb.AppendLine($"Local={conn.DefaultLocalPath ?? string.Empty}");
        sb.AppendLine($"Remote={conn.DefaultRemotePath ?? conn.RemotePath ?? "/"}");
        return sb.ToString();
    }

    private static string NormalizeRemotePath(string? path)
        => string.IsNullOrWhiteSpace(path) ? "/" : path.StartsWith('/') ? path : "/" + path;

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

    private static string? FirstNonEmpty(Dictionary<string, string> values, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;
        }
        return null;
    }

    private static string? NullIfWhite(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(result) ? "Session" : result;
    }

    private static string MakeUniqueName(string baseName, HashSet<string> used)
    {
        var candidate = baseName;
        int i = 2;
        while (!used.Add(candidate))
            candidate = $"{baseName} ({i++})";
        return candidate;
    }

    /// <summary>
    /// Xftp's .xts is a ZIP. Some older builds store entry names as ANSI (GBK)
    /// without the ZIP UTF-8 flag; .NET then decodes them as CP437. If the name
    /// contains replacement/question marks, round-trip through CP437 → GB18030.
    /// </summary>
    private static string DecodeZipEntryName(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        if (!name.Contains('?') && !name.Contains('�') && !LooksLikeCp437Mojibake(name))
            return name;

        try
        {
            var raw = Encoding.GetEncoding(437).GetBytes(name);
            var decoded = Encoding.GetEncoding(54936).GetString(raw);
            if (!string.IsNullOrWhiteSpace(decoded) && decoded.Any(IsCjk))
                return decoded;
            return name;
        }
        catch
        {
            return name;
        }
    }

    private static bool LooksLikeCp437Mojibake(string name)
    {
        if (name.All(c => c < 128)) return false;

        int boxDrawing = 0;
        int accented = 0;
        foreach (char c in name)
        {
            if (c >= '─' && c <= '▟') boxDrawing++;
            else if (c >= 'À' && c <= 'ÿ') accented++;
        }

        return boxDrawing > 0 || accented >= 2;
    }

    private static bool IsCjk(char c)
        => (c >= '一' && c <= '鿿') || (c >= '㐀' && c <= '䶿');

    private static string DecodeZipPath(string path)
        => string.Join('/', path.Split('/').Select(DecodeZipEntryName));
}
