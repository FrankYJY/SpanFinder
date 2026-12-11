using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Span.Models;

namespace Span.Services.ConnectionTransfer.Adapters;

/// <summary>
/// SPAN 네이티브 마이그레이션 패키지(.spanx).
/// ZIP 안에 manifest + (암호화된) payload를 넣고 연결/그룹/북마크/선택적 비밀번호를 보존한다.
/// </summary>
public sealed class SpanPackageAdapter : IConnectionFormatAdapter
{
    private sealed class Manifest
    {
        public string Format { get; set; } = "span-connections";
        public int Version { get; set; } = 1;
        public DateTime ExportedAt { get; set; } = DateTime.UtcNow;
        public bool Encrypted { get; set; }
        public int ConnectionCount { get; set; }
        public int BookmarkCount { get; set; }
        public string? AppVersion { get; set; }
        public string? SourceUserProfile { get; set; }
    }

    private sealed class Payload
    {
        public int Version { get; set; } = 1;
        public List<ConnectionGroup> Groups { get; set; } = new();
        public List<PayloadConnection> Connections { get; set; } = new();
    }

    private sealed class PayloadConnection
    {
        public ConnectionInfo Connection { get; set; } = new();
        public string? GroupPath { get; set; }
        public string? Password { get; set; }
        public List<LocationBookmark> Bookmarks { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public string Id => "span";
    public string DisplayName => "SPAN Finder package";
    public bool CanImport => true;
    public bool CanExport => true;
    public string ImportFilter => "SPAN package (*.spanx)|*.spanx|Zip archive (*.zip)|*.zip";
    public string ExportFilter => "SPAN package (*.spanx)|*.spanx";
    public string DefaultExtension => ".spanx";

    public bool CanHandle(string path)
        => !string.IsNullOrEmpty(path) &&
           path.EndsWith(".spanx", StringComparison.OrdinalIgnoreCase);

    public Task<ImportPreview> ImportAsync(
        string path,
        string? passphrase,
        CancellationToken cancellationToken = default)
    {
        using var archive = ZipFile.OpenRead(path);
        var manifestEntry = archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("manifest.json is missing.");
        var manifest = JsonSerializer.Deserialize<Manifest>(
            ReadEntryText(manifestEntry), JsonOptions)
            ?? throw new InvalidDataException("Invalid manifest.");

        if (!string.Equals(manifest.Format, "span-connections", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Not a SPAN Finder connection package.");

        byte[] payloadBytes;
        if (manifest.Encrypted)
        {
            var encryptedEntry = archive.GetEntry("payload.enc")
                ?? throw new InvalidDataException("Encrypted payload is missing.");
            using var ms = new MemoryStream();
            using (var stream = encryptedEntry.Open())
                stream.CopyTo(ms);

            if (string.IsNullOrEmpty(passphrase))
                throw new InvalidOperationException("PassphraseRequired");

            try
            {
                payloadBytes = SpanPackageCrypto.Decrypt(ms.ToArray(), passphrase);
            }
            catch (CryptographicException)
            {
                throw new InvalidOperationException("WrongPassphrase");
            }
        }
        else
        {
            var payloadEntry = archive.GetEntry("payload.json")
                ?? throw new InvalidDataException("payload.json is missing.");
            payloadBytes = Encoding.UTF8.GetBytes(ReadEntryText(payloadEntry));
        }

        var payload = JsonSerializer.Deserialize<Payload>(payloadBytes, JsonOptions)
            ?? throw new InvalidDataException("Invalid package payload.");

        var preview = new ImportPreview
        {
            FormatId = Id,
            FormatName = DisplayName
        };

        var sourceProfile = manifest.SourceUserProfile;
        var currentProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool remapped = false;

        foreach (var item in payload.Connections)
        {
            if (item.Connection == null) continue;
            item.Connection.Id = string.IsNullOrWhiteSpace(item.Connection.Id)
                ? Guid.NewGuid().ToString("N")
                : item.Connection.Id;

            if (!string.IsNullOrEmpty(sourceProfile) &&
                !string.Equals(sourceProfile, currentProfile, StringComparison.OrdinalIgnoreCase))
            {
                item.Connection.DefaultLocalPath = RemapPath(
                    item.Connection.DefaultLocalPath, sourceProfile, currentProfile, ref remapped);
                item.Connection.SshKeyPath = RemapPath(
                    item.Connection.SshKeyPath, sourceProfile, currentProfile, ref remapped);

                foreach (var bookmark in item.Bookmarks ?? new List<LocationBookmark>())
                {
                    bookmark.LocalPath = RemapPath(
                        bookmark.LocalPath, sourceProfile, currentProfile, ref remapped);
                }
            }

            var transfer = new TransferConnection
            {
                Connection = item.Connection,
                GroupPath = item.GroupPath,
                Password = item.Password,
                Bookmarks = item.Bookmarks ?? new List<LocationBookmark>(),
                SourceFormat = DisplayName
            };
            preview.Connections.Add(transfer);
        }

        if (remapped)
            preview.Warnings.Add("Local paths under the source user profile were remapped to this PC.");

        if (manifest.Encrypted)
            preview.Warnings.Add("Encrypted package: passwords are protected by your passphrase.");

        return Task.FromResult(preview);
    }

    public Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
    {
        bool encrypt = !string.IsNullOrEmpty(options.Passphrase);
        if (options.IncludePasswords && !encrypt)
            throw new InvalidOperationException("PassphraseRequired");

        var payload = new Payload();
        foreach (var item in connections)
        {
            var conn = Clone(item.Connection);
            payload.Connections.Add(new PayloadConnection
            {
                Connection = conn,
                GroupPath = item.GroupPath,
                Password = options.IncludePasswords ? item.Password : null,
                Bookmarks = options.IncludeBookmarks
                    ? item.Bookmarks
                    : new List<LocationBookmark>()
            });
        }

        // 그룹도 함께 내보내야 폴더 구조가 유지된다. 사용되지 않는 그룹은 제외한다.
        var usedPaths = payload.Connections
            .Select(c => c.GroupPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        payload.Groups = BuildUsedGroups(usedPaths, connections);

        var manifest = new Manifest
        {
            ExportedAt = DateTime.UtcNow,
            Encrypted = encrypt,
            ConnectionCount = payload.Connections.Count,
            BookmarkCount = payload.Connections.Sum(c => c.Bookmarks.Count),
            SourceUserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (encrypt)
            payloadBytes = SpanPackageCrypto.Encrypt(payloadBytes, options.Passphrase!);

        string? tempPath = path + ".tmp";
        if (File.Exists(tempPath)) File.Delete(tempPath);

        using (var archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
        {
            var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using (var writer = new StreamWriter(manifestEntry.Open(), new UTF8Encoding(false)))
                writer.Write(JsonSerializer.Serialize(manifest, JsonOptions));

            string payloadName = encrypt ? "payload.enc" : "payload.json";
            var payloadEntry = archive.CreateEntry(payloadName, CompressionLevel.Optimal);
            using (var stream = payloadEntry.Open())
                stream.Write(payloadBytes);

            var readme = archive.CreateEntry("README.txt", CompressionLevel.Optimal);
            using var readmeWriter = new StreamWriter(readme.Open(), new UTF8Encoding(false));
            readmeWriter.WriteLine("SPAN Finder connection package");
            readmeWriter.WriteLine("Import this file from Settings > Connections & Migration.");
            if (options.IncludePasswords)
                readmeWriter.WriteLine("This package contains credentials encrypted with your passphrase. Keep it safe.");
            else
                readmeWriter.WriteLine("Passwords are NOT included in this package.");
        }

        if (File.Exists(path)) File.Delete(path);
        File.Move(tempPath, path);
        return Task.CompletedTask;
    }

    private static List<ConnectionGroup> BuildUsedGroups(
        List<string> usedPaths,
        IReadOnlyList<TransferConnection> connections)
    {
        // 그룹 ID는 내보내는 시점의 연결에서 직접 가져올 수 없으므로 경로만 payload에 남긴다.
        // groups 목록은 향후 색상/순서 메타데이터를 보존할 때 확장할 수 있도록 비워 둔다.
        return new List<ConnectionGroup>();
    }

    private static string? ReadEntryText(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string? RemapPath(
        string? path,
        string sourceProfile,
        string currentProfile,
        ref bool remapped)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;

        var normalized = path.Replace('/', '\\');
        var sourceRoot = sourceProfile.TrimEnd('\\');
        if (!normalized.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase))
            return path;

        var rest = normalized[sourceRoot.Length..];
        if (rest.Length > 0 && rest[0] != '\\')
            return path;

        remapped = true;
        return currentProfile.TrimEnd('\\') + rest;
    }

    private static ConnectionInfo Clone(ConnectionInfo source)
    {
        var json = JsonSerializer.Serialize(source, JsonOptions);
        return JsonSerializer.Deserialize<ConnectionInfo>(json, JsonOptions) ?? new ConnectionInfo();
    }
}
