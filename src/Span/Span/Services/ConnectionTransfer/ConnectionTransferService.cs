using Span.Models;
using Span.Services.ConnectionTransfer.Adapters;

namespace Span.Services.ConnectionTransfer;

/// <summary>
/// 연결/그룹/북마크의 가져오기·내보내기 오케스트레이터.
/// 모든 형식은 IConnectionFormatAdapter로 분리되어 있으며, 여기서 선택/충돌/그룹 매핑을 처리한다.
/// </summary>
public sealed class ConnectionTransferService
{
    private readonly ConnectionManagerService _connections;
    private readonly List<IConnectionFormatAdapter> _adapters;

    public ConnectionTransferService(ConnectionManagerService connections)
    {
        _connections = connections;
        _adapters = new List<IConnectionFormatAdapter>
        {
            new SpanPackageAdapter(),
            new XftpAdapter(),
            new MobaXtermAdapter(),
            new FileZillaAdapter(),
            new WinScpAdapter(),
            new PuTTYAdapter(),
            new OpenSshConfigAdapter(),
            new CsvAdapter(),
            new SecureCrtAdapter(),
            new MRemoteNgAdapter()
        };
    }

    public IReadOnlyList<IConnectionFormatAdapter> Adapters => _adapters;

    public IConnectionFormatAdapter? FindAdapter(string id)
        => _adapters.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));

    public IConnectionFormatAdapter? DetectAdapter(string path)
        => _adapters.FirstOrDefault(a => a.CanImport && a.CanHandle(path));

    public async Task<ImportPreview> ImportAsync(
        string path,
        string? formatId,
        string? passphrase,
        CancellationToken cancellationToken = default)
    {
        var adapter = formatId == null
            ? DetectAdapter(path)
            : FindAdapter(formatId);

        if (adapter == null || !adapter.CanImport)
            throw new InvalidOperationException("Unsupported import format.");

        return await adapter.ImportAsync(path, passphrase, cancellationToken);
    }

    public async Task ExportAsync(
        string path,
        string formatId,
        IReadOnlyCollection<string> connectionIds,
        TransferExportOptions options,
        CancellationToken cancellationToken = default)
    {
        var adapter = FindAdapter(formatId)
            ?? throw new InvalidOperationException("Unsupported export format.");

        if (!adapter.CanExport)
            throw new InvalidOperationException("This format does not support export.");

        var selection = BuildTransferConnections(
            connectionIds, options.IncludeBookmarks, options.IncludePasswords);
        await adapter.ExportAsync(path, selection, options, cancellationToken);
    }

    /// <summary>내보내기용 스냅샷을 만든다. 자격 증명은 옵션을 켠 경우에만 복호화한다.</summary>
    public List<TransferConnection> BuildTransferConnections(
        IEnumerable<string> connectionIds,
        bool includeBookmarks,
        bool includePasswords)
    {
        var ids = connectionIds.Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var credentials = includePasswords
            ? _connections.ExportCredentials(ids)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var result = new List<TransferConnection>();
        foreach (var conn in _connections.SavedConnections.Where(c => ids.Contains(c.Id)))
        {
            var item = new TransferConnection
            {
                Connection = conn,
                GroupPath = GetGroupPath(conn.GroupId)
            };

            if (credentials.TryGetValue(conn.Id, out var secret))
                item.Password = secret;

            if (includeBookmarks)
            {
                item.Bookmarks = _connections.Bookmarks
                    .Where(b => string.Equals(b.ConnectionId, conn.Id, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(b => b.Order)
                    .ToList();
            }

            result.Add(item);
        }

        return result;
    }

    public string? GetGroupPath(string? groupId)
    {
        if (string.IsNullOrEmpty(groupId)) return null;

        var groups = _connections.Groups;
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = groups.FirstOrDefault(g => g.Id == groupId);

        while (current != null && seen.Add(current.Id))
        {
            names.Insert(0, current.Name);
            current = string.IsNullOrEmpty(current.ParentId)
                ? null
                : groups.FirstOrDefault(g => g.Id == current.ParentId);
        }

        return names.Count == 0 ? null : string.Join("/", names);
    }

    public async Task<TransferImportResult> ApplyImportAsync(
        ImportPreview preview,
        IReadOnlyCollection<string> selectedConnectionIds,
        TransferImportOptions options,
        CancellationToken cancellationToken = default)
    {
        var selected = selectedConnectionIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new TransferImportResult();

        foreach (var item in preview.Connections.Where(c => selected.Contains(c.SelectionKey)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var incoming = item.Connection;
            if (incoming == null) continue;

            // 같은 ID이거나 같은 접속 대상이면 충돌로 본다.
            var existing = _connections.SavedConnections.FirstOrDefault(c =>
                string.Equals(c.Id, incoming.Id, StringComparison.OrdinalIgnoreCase) ||
                IsSameEndpoint(c, incoming));

            string finalId;

            if (existing != null)
            {
                switch (options.ConflictPolicy)
                {
                    case ImportConflictPolicy.Skip:
                        result.Skipped++;
                        result.Warnings.Add(
                            $"Skipped duplicate: {incoming.DisplayName} ({incoming.Host})");
                        continue;

                    case ImportConflictPolicy.Overwrite:
                        CopyImportedValues(existing, incoming);
                        finalId = existing.Id;
                        _connections.UpdateConnection(existing);
                        result.Updated++;
                        break;

                    default: // KeepBoth
                        incoming.Id = Guid.NewGuid().ToString("N");
                        incoming.DisplayName = MakeUniqueName(incoming.DisplayName);
                        finalId = incoming.Id;
                        _connections.AddConnection(incoming);
                        result.Added++;
                        break;
                }
            }
            else
            {
                incoming.Id = string.IsNullOrWhiteSpace(incoming.Id)
                    ? Guid.NewGuid().ToString("N")
                    : incoming.Id;
                incoming.DisplayName = MakeUniqueName(incoming.DisplayName);
                finalId = incoming.Id;
                _connections.AddConnection(incoming);
                result.Added++;
            }

            var finalConn = _connections.SavedConnections
                .FirstOrDefault(c => c.Id == finalId) ?? incoming;

            if (!string.IsNullOrWhiteSpace(item.GroupPath))
                finalConn.GroupId = EnsureGroupPath(item.GroupPath);

            if (!string.IsNullOrEmpty(options.CredentialOverride))
            {
                _connections.ImportCredential(finalId, options.CredentialOverride!);
                result.PasswordsImported++;
            }
            else if (!string.IsNullOrEmpty(item.Password))
            {
                _connections.ImportCredential(finalId, item.Password);
                result.PasswordsImported++;
            }

            foreach (var bookmark in item.Bookmarks)
            {
                bool exists = _connections.Bookmarks.Any(b =>
                    string.Equals(b.ConnectionId, finalId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(b.LocalPath ?? "", bookmark.LocalPath ?? "", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(b.RemotePath ?? "", bookmark.RemotePath ?? "", StringComparison.OrdinalIgnoreCase));

                if (exists) continue;

                var copy = new LocationBookmark
                {
                    Id = Guid.NewGuid().ToString("N"),
                    ConnectionId = finalId,
                    Name = bookmark.Name,
                    LocalPath = bookmark.LocalPath,
                    RemotePath = bookmark.RemotePath,
                    Tags = bookmark.Tags?.ToList() ?? new List<string>(),
                    Order = _connections.Bookmarks.Count(b => b.ConnectionId == finalId),
                    SyncBrowsing = bookmark.SyncBrowsing,
                    OpenMode = bookmark.OpenMode,
                    CreatedAt = DateTime.Now
                };
                _connections.Bookmarks.Add(copy);
                result.BookmarksAdded++;
            }
        }

        await _connections.SaveConnectionsAsync();
        return result;
    }

    private static bool IsSameEndpoint(ConnectionInfo a, ConnectionInfo b)
    {
        if (a.Protocol != b.Protocol) return false;
        if (a.Protocol == RemoteProtocol.SMB)
            return string.Equals(a.UncPath ?? "", b.UncPath ?? "", StringComparison.OrdinalIgnoreCase);

        return string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
               a.Port == b.Port &&
               string.Equals(a.Username, b.Username, StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyImportedValues(ConnectionInfo target, ConnectionInfo incoming)
    {
        if (!string.IsNullOrWhiteSpace(incoming.DisplayName))
            target.DisplayName = incoming.DisplayName;

        target.Protocol = incoming.Protocol;
        target.Host = incoming.Host;
        target.Port = incoming.Port;
        target.Username = incoming.Username;
        target.FtpsMode = incoming.FtpsMode;
        target.AuthMethod = incoming.AuthMethod;
        target.SshKeyPath = incoming.SshKeyPath ?? target.SshKeyPath;
        target.RemotePath = incoming.RemotePath;
        target.UncPath = incoming.UncPath;

        if (!string.IsNullOrEmpty(incoming.TrustedHostKeyFingerprint))
            target.TrustedHostKeyFingerprint = incoming.TrustedHostKeyFingerprint;
        if (!string.IsNullOrEmpty(incoming.TrustedCertThumbprint))
            target.TrustedCertThumbprint = incoming.TrustedCertThumbprint;

        target.DefaultLocalPath = incoming.DefaultLocalPath ?? target.DefaultLocalPath;
        target.DefaultRemotePath = incoming.DefaultRemotePath ?? target.DefaultRemotePath;
        target.Notes = string.IsNullOrWhiteSpace(incoming.Notes) ? target.Notes : incoming.Notes;

        if (incoming.Tags is { Count: > 0 })
            target.Tags = incoming.Tags.ToList();
    }

    private string MakeUniqueName(string? name)
    {
        var baseName = string.IsNullOrWhiteSpace(name)
            ? $"Connection {_connections.SavedConnections.Count + 1}"
            : name.Trim();

        if (!_connections.SavedConnections.Any(c =>
                string.Equals(c.DisplayName, baseName, StringComparison.OrdinalIgnoreCase)))
            return baseName;

        for (int i = 2; i < 10000; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!_connections.SavedConnections.Any(c =>
                    string.Equals(c.DisplayName, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }

        return $"{baseName} ({Guid.NewGuid():N})";
    }

    private string? EnsureGroupPath(string path)
    {
        string? parentId = null;
        foreach (var segment in path.Split(
                     new[] { '/', '\\' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var currentParent = parentId;
            var group = _connections.Groups.FirstOrDefault(g =>
                string.Equals(g.ParentId, currentParent, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(g.Name, segment, StringComparison.OrdinalIgnoreCase));

            if (group == null)
            {
                group = new ConnectionGroup
                {
                    Name = segment,
                    ParentId = parentId,
                    Order = _connections.Groups.Count(g => g.ParentId == parentId)
                };
                _connections.Groups.Add(group);
            }

            parentId = group.Id;
        }

        return parentId;
    }
}
