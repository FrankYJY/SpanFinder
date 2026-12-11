using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Span.Helpers;
using Span.Models;

namespace Span.Services
{
    /// <summary>
    /// 원격 연결(SFTP/FTP/SMB) 관리 서비스. 연결 정보를 JSON으로, 자격 증명을 DPAPI로 암호화하여 저장.
    /// ObservableCollection으로 사이드바 바인딩을 지원한다.
    ///
    /// 데이터 안전성 보장:
    /// - SemaphoreSlim으로 동시 쓰기 직렬화
    /// - 원자적 쓰기 (tmp → rename)
    /// - 자동 백업 (.bak) + 손상 시 자동 복원
    /// - 앱 종료 시 FlushAsync()로 미완료 저장 보장
    /// </summary>
    public class ConnectionManagerService
    {
        private const string ConnectionsFileName = "connections.json";
        private const string ConnectionsBackupFileName = "connections.json.bak";
        private const string ConnectionsTempFileName = "connections.json.tmp";
        private const string GroupsFileName = "connection-groups.json";
        private const string BookmarksFileName = "bookmarks.json";
        private const string CredentialsFileName = "credentials.dat";

        private readonly string _storagePath;
        private readonly SemaphoreSlim _saveLock = new(1, 1);
        private bool _isDirty;

        public ObservableCollection<ConnectionInfo> SavedConnections { get; } = new();
        public ObservableCollection<ConnectionGroup> Groups { get; } = new();
        public ObservableCollection<LocationBookmark> Bookmarks { get; } = new();

        public ConnectionManagerService()
        {
            _storagePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Span");
            Directory.CreateDirectory(_storagePath);
        }

        public async Task LoadConnectionsAsync()
        {
            MigrateFromPackageFolder();

            var filePath = Path.Combine(_storagePath, ConnectionsFileName);
            var bakPath = Path.Combine(_storagePath, ConnectionsBackupFileName);

            List<ConnectionInfo>? connections = null;

            // 1차: 메인 파일에서 로드 시도
            connections = await TryLoadFromFileAsync(filePath);

            // 2차: 메인 파일 손상 시 백업에서 복원
            if (connections == null && File.Exists(bakPath))
            {
                DebugLogger.Log("[ConnectionManager] Main file missing or corrupted, trying backup...");
                connections = await TryLoadFromFileAsync(bakPath);

                if (connections != null)
                {
                    // 백업에서 복원 성공 → 메인 파일 복구
                    try
                    {
                        File.Copy(bakPath, filePath, overwrite: true);
                        DebugLogger.Log("[ConnectionManager] Restored connections from backup");
                    }
                    catch (Exception ex)
                    {
                        DebugLogger.Log($"[ConnectionManager] Failed to restore backup to main: {ex.Message}");
                    }
                }
            }

            if (connections == null)
            {
                if (!File.Exists(filePath) && !File.Exists(bakPath))
                    DebugLogger.Log("[ConnectionManager] No connections file found, starting empty");
                else
                    DebugLogger.Log("[ConnectionManager] WARNING: Both main and backup files corrupted, starting empty");
                connections = new List<ConnectionInfo>();
            }

            SavedConnections.Clear();
            foreach (var conn in connections)
                SavedConnections.Add(conn);

            // 그룹/북마크는 별도 파일이다. 없거나 손상되면 빈 목록으로 시작한다.
            var groups = await TryLoadListWithBackupAsync<ConnectionGroup>(
                Path.Combine(_storagePath, GroupsFileName));
            Groups.Clear();
            foreach (var group in groups ?? new List<ConnectionGroup>())
                Groups.Add(group);

            var bookmarks = await TryLoadListWithBackupAsync<LocationBookmark>(
                Path.Combine(_storagePath, BookmarksFileName));
            Bookmarks.Clear();
            foreach (var bookmark in bookmarks ?? new List<LocationBookmark>())
                Bookmarks.Add(bookmark);

            DebugLogger.Log(
                $"[ConnectionManager] Loaded {SavedConnections.Count} connections, " +
                $"{Groups.Count} groups, {Bookmarks.Count} bookmarks from {filePath}");
        }

        private static async Task<List<T>?> TryLoadListWithBackupAsync<T>(string path)
        {
            var result = await TryLoadListAsync<T>(path);
            if (result != null) return result;

            var backup = path + ".bak";
            if (!File.Exists(backup)) return null;

            result = await TryLoadListAsync<T>(backup);
            if (result != null)
            {
                try { File.Copy(backup, path, overwrite: true); }
                catch { }
            }
            return result;
        }

        private static async Task<List<T>?> TryLoadListAsync<T>(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var json = await Task.Run(() => File.ReadAllText(path, Encoding.UTF8));
                if (string.IsNullOrWhiteSpace(json)) return null;
                return JsonSerializer.Deserialize<List<T>>(json, _jsonOptions);
            }
            catch (Exception ex)
            {
                DebugLogger.Log(
                    $"[ConnectionManager] Failed to load {Path.GetFileName(path)}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 파일에서 연결 목록 로드 시도. 실패 시 null 반환.
        /// </summary>
        private async Task<List<ConnectionInfo>?> TryLoadFromFileAsync(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;

                var json = await Task.Run(() => File.ReadAllText(path, Encoding.UTF8));
                if (string.IsNullOrWhiteSpace(json)) return null;

                var connections = JsonSerializer.Deserialize<List<ConnectionInfo>>(json, _jsonOptions);
                return connections;
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[ConnectionManager] Failed to load from {Path.GetFileName(path)}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 연결 정보를 디스크에 저장. SemaphoreSlim으로 동시 쓰기 직렬화.
        /// 원자적 쓰기: tmp 파일에 쓴 후 rename. 기존 파일은 .bak으로 백업.
        /// </summary>
        public async Task SaveConnectionsAsync()
        {
            await _saveLock.WaitAsync();
            try
            {
                // 스냅샷을 lock 안에서 생성하여 race condition 방지
                var connections = SavedConnections.ToList();
                var groups = Groups.ToList();
                var bookmarks = Bookmarks.ToList();

                await Task.Run(() =>
                {
                    WriteJsonAtomic(ConnectionsFileName, connections, keepBackup: true);
                    WriteJsonAtomic(GroupsFileName, groups, keepBackup: true);
                    WriteJsonAtomic(BookmarksFileName, bookmarks, keepBackup: true);
                });

                _isDirty = false;
                DebugLogger.Log(
                    $"[ConnectionManager] Saved {connections.Count} connections, " +
                    $"{groups.Count} groups, {bookmarks.Count} bookmarks (atomic write)");
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[ConnectionManager] ERROR saving connection catalog: {ex.Message}");
                CleanupTempFiles();
            }
            finally
            {
                _saveLock.Release();
            }
        }

        private void WriteJsonAtomic<T>(string fileName, T value, bool keepBackup)
        {
            var filePath = Path.Combine(_storagePath, fileName);
            var tmpPath = filePath + ".tmp";
            var json = JsonSerializer.Serialize(value, _jsonOptions);

            File.WriteAllText(tmpPath, json, Encoding.UTF8);

            if (keepBackup && File.Exists(filePath))
            {
                try { File.Copy(filePath, filePath + ".bak", overwrite: true); }
                catch { /* 백업 실패해도 저장은 계속 진행 */ }
            }

            File.Move(tmpPath, filePath, overwrite: true);
        }

        private void CleanupTempFiles()
        {
            foreach (var fileName in new[]
            {
                ConnectionsFileName, GroupsFileName, BookmarksFileName
            })
            {
                try
                {
                    var tmp = Path.Combine(_storagePath, fileName + ".tmp");
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch { }
            }
        }

        /// <summary>
        /// 앱 종료 시 호출. 변경사항이 있으면 동기적으로 저장을 완료.
        /// </summary>
        public async Task FlushAsync()
        {
            if (!_isDirty) return;
            await SaveConnectionsAsync();
            DebugLogger.Log("[ConnectionManager] Flushed pending changes on shutdown");
        }

        /// <summary>
        /// 동기적 flush. 앱 종료 시 async 호출이 어려운 경우 사용.
        /// </summary>
        public void FlushSync()
        {
            if (!_isDirty) return;
            if (!_saveLock.Wait(TimeSpan.FromSeconds(5))) return;
            try
            {
                var connections = SavedConnections.ToList();
                var groups = Groups.ToList();
                var bookmarks = Bookmarks.ToList();

                WriteJsonAtomic(ConnectionsFileName, connections, keepBackup: true);
                WriteJsonAtomic(GroupsFileName, groups, keepBackup: true);
                WriteJsonAtomic(BookmarksFileName, bookmarks, keepBackup: true);

                _isDirty = false;
                DebugLogger.Log(
                    $"[ConnectionManager] FlushSync: saved {connections.Count} connections, " +
                    $"{groups.Count} groups, {bookmarks.Count} bookmarks");
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[ConnectionManager] ERROR in FlushSync: {ex.Message}");
                CleanupTempFiles();
            }
            finally
            {
                _saveLock.Release();
            }
        }

        public void AddConnection(ConnectionInfo connection)
        {
            if (connection == null) return;

            // Ensure unique ID
            if (SavedConnections.Any(c => c.Id == connection.Id))
            {
                DebugLogger.Log($"[ConnectionManager] Connection with ID {connection.Id} already exists, skipping");
                return;
            }

            SavedConnections.Add(connection);
            _isDirty = true;
            SaveConnectionsAsync().FireAndForget("SaveConnections");
        }

        public void UpdateConnection(ConnectionInfo updated)
        {
            if (updated == null) return;

            var index = -1;
            for (int i = 0; i < SavedConnections.Count; i++)
            {
                if (SavedConnections[i].Id == updated.Id)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                DebugLogger.Log($"[ConnectionManager] Connection with ID {updated.Id} not found for update");
                return;
            }

            SavedConnections[index] = updated;
            _isDirty = true;
            SaveConnectionsAsync().FireAndForget("SaveConnections");
            DebugLogger.Log($"[ConnectionManager] Connection updated: {updated.DisplayName}");
        }

        public void RemoveConnection(string id)
        {
            var existing = SavedConnections.FirstOrDefault(c => c.Id == id);
            if (existing != null)
            {
                SavedConnections.Remove(existing);

                // 연결에 속한 북마크도 함께 정리한다.
                foreach (var bookmark in Bookmarks.Where(b => b.ConnectionId == id).ToList())
                    Bookmarks.Remove(bookmark);

                _isDirty = true;
                SaveConnectionsAsync().FireAndForget("SaveConnections");

                // Also remove stored credential
                RemoveCredential(id);
            }
        }

        // ── Groups ──────────────────────────────────────────────

        public void AddGroup(ConnectionGroup group)
        {
            if (group == null || Groups.Any(g => g.Id == group.Id)) return;
            Groups.Add(group);
            _isDirty = true;
            SaveConnectionsAsync().FireAndForget("SaveConnections");
        }

        public void UpdateGroup(ConnectionGroup updated)
        {
            if (updated == null) return;
            var index = Groups.ToList().FindIndex(g => g.Id == updated.Id);
            if (index < 0) return;
            Groups[index] = updated;
            _isDirty = true;
            SaveConnectionsAsync().FireAndForget("SaveConnections");
        }

        public void RemoveGroup(string id)
        {
            var group = Groups.FirstOrDefault(g => g.Id == id);
            if (group == null) return;

            Groups.Remove(group);

            // 하위 그룹/연결은 한 단계 위로 올린다.
            foreach (var child in Groups.Where(g => g.ParentId == id))
                child.ParentId = group.ParentId;

            foreach (var conn in SavedConnections.Where(c => c.GroupId == id))
                conn.GroupId = group.ParentId;

            _isDirty = true;
            SaveConnectionsAsync().FireAndForget("SaveConnections");
        }

        // ── Bookmarks ───────────────────────────────────────────

        public void AddBookmark(LocationBookmark bookmark)
        {
            if (bookmark == null || Bookmarks.Any(b => b.Id == bookmark.Id)) return;
            Bookmarks.Add(bookmark);
            _isDirty = true;
            SaveConnectionsAsync().FireAndForget("SaveConnections");
        }

        public void UpdateBookmark(LocationBookmark updated)
        {
            if (updated == null) return;
            var index = Bookmarks.ToList().FindIndex(b => b.Id == updated.Id);
            if (index < 0) return;
            Bookmarks[index] = updated;
            _isDirty = true;
            SaveConnectionsAsync().FireAndForget("SaveConnections");
        }

        public void RemoveBookmark(string id)
        {
            var bookmark = Bookmarks.FirstOrDefault(b => b.Id == id);
            if (bookmark == null) return;
            Bookmarks.Remove(bookmark);
            _isDirty = true;
            SaveConnectionsAsync().FireAndForget("SaveConnections");
        }

        public void RemoveBookmarks(IEnumerable<string> ids)
        {
            var set = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            foreach (var bookmark in Bookmarks.Where(b => set.Contains(b.Id)).ToList())
                Bookmarks.Remove(bookmark);
            _isDirty = true;
            SaveConnectionsAsync().FireAndForget("SaveConnections");
        }

        /// <summary>선택한 연결의 저장된 자격 증명을 복호화하여 반환한다(내보내기 전용).</summary>
        public Dictionary<string, string> ExportCredentials(IEnumerable<string> connectionIds)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var all = LoadAllCredentials();
                foreach (var id in connectionIds)
                {
                    if (all.TryGetValue(id, out var secret) && !string.IsNullOrEmpty(secret))
                        result[id] = secret;
                }
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[ConnectionManager] Error exporting credentials: {ex.Message}");
            }
            return result;
        }

        /// <summary>가져온 연결에 자격 증명을 저장한다.</summary>
        public void ImportCredential(string connectionId, string secret)
            => SaveCredential(connectionId, secret);

        public void SaveCredential(string connectionId, string password)
        {
            try
            {
                var credentials = LoadAllCredentials();
                credentials[connectionId] = password;
                WriteAllCredentials(credentials);
                DebugLogger.Log($"[ConnectionManager] Credential saved for connection {connectionId}");
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[ConnectionManager] Error saving credential: {ex.Message}");
            }
        }

        public string? LoadCredential(string connectionId)
        {
            try
            {
                var credentials = LoadAllCredentials();
                return credentials.TryGetValue(connectionId, out var password) ? password : null;
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[ConnectionManager] Error loading credential: {ex.Message}");
                return null;
            }
        }

        private void RemoveCredential(string connectionId)
        {
            try
            {
                var credentials = LoadAllCredentials();
                if (credentials.Remove(connectionId))
                {
                    WriteAllCredentials(credentials);
                    DebugLogger.Log($"[ConnectionManager] Credential removed for connection {connectionId}");
                }
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[ConnectionManager] Error removing credential: {ex.Message}");
            }
        }

        /// <summary>
        /// Loads and decrypts the credentials dictionary from disk.
        /// Returns empty dictionary if file doesn't exist or decryption fails.
        /// </summary>
        private Dictionary<string, string> LoadAllCredentials()
        {
            var filePath = Path.Combine(_storagePath, CredentialsFileName);
            if (!File.Exists(filePath))
                return new Dictionary<string, string>();

            var encrypted = File.ReadAllBytes(filePath);
            if (encrypted.Length == 0)
                return new Dictionary<string, string>();

            var decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(decrypted);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
        }

        /// <summary>
        /// Encrypts and writes the entire credentials dictionary to disk using DPAPI.
        /// </summary>
        private void WriteAllCredentials(Dictionary<string, string> credentials)
        {
            var filePath = Path.Combine(_storagePath, CredentialsFileName);

            if (credentials.Count == 0)
            {
                // Clean up file when no credentials remain
                if (File.Exists(filePath))
                    File.Delete(filePath);
                return;
            }

            var json = JsonSerializer.Serialize(credentials);
            var plainBytes = Encoding.UTF8.GetBytes(json);
            var encrypted = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(filePath, encrypted);
        }

        /// <summary>
        /// One-time migration from MSIX package LocalState to %LOCALAPPDATA%\Span.
        /// 마이그레이션 실패 시 로깅하여 데이터 유실 경로를 추적 가능하게 함.
        /// </summary>
        private void MigrateFromPackageFolder()
        {
            try
            {
                var packagePath = Windows.Storage.ApplicationData.Current.LocalFolder.Path;
                if (string.Equals(packagePath, _storagePath, StringComparison.OrdinalIgnoreCase)) return;

                DebugLogger.Log($"[ConnectionManager] Migration check: package={packagePath}, target={_storagePath}");

                foreach (var fileName in new[]
                         {
                             ConnectionsFileName, GroupsFileName, BookmarksFileName, CredentialsFileName
                         })
                {
                    var src = Path.Combine(packagePath, fileName);
                    var dst = Path.Combine(_storagePath, fileName);

                    if (File.Exists(src) && !File.Exists(dst))
                    {
                        try
                        {
                            File.Copy(src, dst);
                            DebugLogger.Log($"[ConnectionManager] Migrated {fileName} from package folder");
                        }
                        catch (Exception ex)
                        {
                            DebugLogger.Log($"[ConnectionManager] ERROR migrating {fileName}: {ex.Message}");
                        }
                    }
                    else if (File.Exists(src))
                    {
                        DebugLogger.Log($"[ConnectionManager] Skip migration for {fileName}: already exists at target");
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // Package folder not accessible (unpackaged mode) — expected
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[ConnectionManager] Migration error: {ex.Message}");
            }
        }

        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }
}
