using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Span.Helpers;
using Span.Models;

namespace Span.Services
{
    /// <summary>
    /// SSH.NET 기반 SFTP 파일 시스템 프로바이더.
    /// 자동 재연결, TOFU 호스트키 검증, SSH 키/비밀번호 인증을 지원.
    /// </summary>
    public class SftpProvider : IFileSystemProvider, IResumableFileTransferProvider, IDisposable
    {
        private SftpClient? _client;
        private Models.ConnectionInfo? _connectionInfo;
        private string? _password;
        private readonly object _connectLock = new();
        private RemoteTrustChallenge? _pendingTrustChallenge;

        public string Scheme => "sftp";
        public string DisplayName => "SFTP";
        public bool IsConnected => _client?.IsConnected == true;

        public async Task ConnectAsync(Models.ConnectionInfo connInfo, string? password = null)
        {
            _connectionInfo = connInfo;
            _password = password;
            _pendingTrustChallenge = null;

            try
            {
                await Task.Run(() =>
                {
                    _client = CreateSftpClient(connInfo, password);
                    _client.Connect();
                });
            }
            catch
            {
                if (_pendingTrustChallenge != null)
                    throw new RemoteTrustRequiredException(_pendingTrustChallenge);

                throw;
            }

            DebugLogger.Log($"[SftpProvider] 연결 성공: {connInfo.Host}:{connInfo.Port}");
        }

        public void Disconnect()
        {
            if (_client?.IsConnected == true)
            {
                _client.Disconnect();
                DebugLogger.Log("[SftpProvider] 연결 해제");
            }
        }

        /// <summary>
        /// 연결 상태를 확인하고, 끊어졌으면 저장된 자격증명으로 재연결.
        /// SSH keepalive가 없으면 서버 측 유휴 타임아웃으로 끊길 수 있음.
        /// </summary>
        private void EnsureConnected()
        {
            lock (_connectLock)
            {
                if (_client == null || _connectionInfo == null)
                    throw new InvalidOperationException("SFTP 연결이 초기화되지 않았습니다.");

                if (!_client.IsConnected)
                {
                    DebugLogger.Log("[SftpProvider] 연결 끊김 감지, 재연결 시도...");
                    Reconnect();
                    return;
                }

                try
                {
                    _client.GetAttributes("/");
                }
                catch
                {
                    DebugLogger.Log("[SftpProvider] stale 연결 감지, 재연결 시도...");
                    Reconnect();
                }
            }
        }

        private void Reconnect()
        {
            if (_client != null)
            {
                try { _client.Dispose(); } catch { }
            }

            _pendingTrustChallenge = null;
            _client = CreateSftpClient(_connectionInfo!, _password);
            try
            {
                _client.Connect();
            }
            catch
            {
                if (_pendingTrustChallenge != null)
                    throw new RemoteTrustRequiredException(_pendingTrustChallenge);
                throw;
            }
            DebugLogger.Log($"[SftpProvider] 재연결 성공: {_connectionInfo!.Host}:{_connectionInfo.Port}");
        }

        private SftpClient CreateSftpClient(Models.ConnectionInfo connInfo, string? password)
        {
            Renci.SshNet.ConnectionInfo sshConnInfo;

            if (connInfo.AuthMethod == AuthMethod.SshKey && !string.IsNullOrEmpty(connInfo.SshKeyPath))
            {
                var keyFile = string.IsNullOrEmpty(password)
                    ? new PrivateKeyFile(connInfo.SshKeyPath)
                    : new PrivateKeyFile(connInfo.SshKeyPath, password);

                sshConnInfo = new Renci.SshNet.ConnectionInfo(
                    connInfo.Host, connInfo.Port, connInfo.Username,
                    new PrivateKeyAuthenticationMethod(connInfo.Username, keyFile));
            }
            else
            {
                sshConnInfo = new Renci.SshNet.ConnectionInfo(
                    connInfo.Host, connInfo.Port, connInfo.Username,
                    new PasswordAuthenticationMethod(connInfo.Username, password ?? string.Empty));
            }

            sshConnInfo.Timeout = TimeSpan.FromSeconds(10);

            var client = new SftpClient(sshConnInfo);

            // Host key verification: unknown or changed keys are rejected until the user trusts them.
            client.HostKeyReceived += (sender, e) =>
            {
                var fingerprint = BitConverter.ToString(e.FingerPrint).Replace("-", "");

                if (!string.IsNullOrEmpty(connInfo.TrustedHostKeyFingerprint) &&
                    string.Equals(fingerprint, connInfo.TrustedHostKeyFingerprint,
                        StringComparison.OrdinalIgnoreCase))
                {
                    e.CanTrust = true;
                    return;
                }

                _pendingTrustChallenge = new RemoteTrustChallenge
                {
                    Kind = RemoteTrustKind.SshHostKey,
                    Host = connInfo.Host,
                    Port = connInfo.Port,
                    Fingerprint = fingerprint,
                    IsChanged = !string.IsNullOrEmpty(connInfo.TrustedHostKeyFingerprint),
                    PreviousFingerprint = connInfo.TrustedHostKeyFingerprint
                };
                e.CanTrust = false;
                DebugLogger.Log(
                    $"[SftpProvider] 호스트키 신뢰 필요: {fingerprint}" +
                    (string.IsNullOrEmpty(connInfo.TrustedHostKeyFingerprint)
                        ? " (first connection)"
                        : $" (expected {connInfo.TrustedHostKeyFingerprint})"));
            };
            return client;
        }

        public Task<IReadOnlyList<IFileSystemItem>> GetItemsAsync(string path, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                var items = new List<IFileSystemItem>();
                if (_client == null) return (IReadOnlyList<IFileSystemItem>)items;

                try
                {
                    EnsureConnected();
                    var listing = _client.ListDirectory(path);
                    foreach (var entry in listing)
                    {
                        ct.ThrowIfCancellationRequested();

                        if (entry.Name == "." || entry.Name == "..") continue;

                        if (entry.IsDirectory)
                        {
                            items.Add(new FolderItem
                            {
                                Name = entry.Name,
                                Path = entry.FullName,
                                DateModified = entry.LastWriteTime
                            });
                        }
                        else if (entry.IsRegularFile)
                        {
                            items.Add(new FileItem
                            {
                                Name = entry.Name,
                                Path = entry.FullName,
                                Size = entry.Length,
                                DateModified = entry.LastWriteTime,
                                FileType = System.IO.Path.GetExtension(entry.Name)
                            });
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    DebugLogger.Log($"[SftpProvider] GetItemsAsync 오류 ({path}): {ex.Message}");
                    throw; // 상위(LoadFromRemoteAsync)에서 에러 메시지를 설정하도록 전파
                }

                return (IReadOnlyList<IFileSystemItem>)items;
            }, ct);
        }

        public Task<bool> ExistsAsync(string path, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) return false;
                try
                {
                    EnsureConnected();
                    return _client.Exists(path);
                }
                catch { return false; }
            }, ct);
        }

        public Task<bool> IsDirectoryAsync(string path, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) return false;
                try
                {
                    EnsureConnected();
                    var attrs = _client.GetAttributes(path);
                    return attrs.IsDirectory;
                }
                catch { return false; }
            }, ct);
        }

        public Task CreateDirectoryAsync(string path, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) return;
                EnsureConnected();
                _client.CreateDirectory(path);
            }, ct);
        }

        public Task DeleteAsync(string path, bool recursive, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) return;
                EnsureConnected();

                var attrs = _client.GetAttributes(path);
                if (attrs.IsDirectory)
                {
                    if (recursive)
                        DeleteDirectoryRecursive(path, ct);
                    else
                        _client.DeleteDirectory(path);
                }
                else
                {
                    _client.DeleteFile(path);
                }
            }, ct);
        }

        public Task RenameAsync(string oldPath, string newPath, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) return;
                EnsureConnected();
                _client.RenameFile(oldPath, newPath);
            }, ct);
        }

        public Task CopyAsync(string sourcePath, string destPath, CancellationToken ct = default)
        {
            return Task.Run(async () =>
            {
                if (_client == null) return;
                EnsureConnected();

                using var stream = new MemoryStream();
                _client.DownloadFile(sourcePath, stream);
                stream.Position = 0;
                _client.UploadFile(stream, destPath);
            }, ct);
        }

        public Task MoveAsync(string sourcePath, string destPath, CancellationToken ct = default)
        {
            return RenameAsync(sourcePath, destPath, ct);
        }

        public Task<Stream> OpenReadAsync(string path, CancellationToken ct = default)
        {
            return Task.Run<Stream>(() =>
            {
                if (_client == null)
                    throw new InvalidOperationException("SFTP 연결이 없습니다.");

                EnsureConnected();
                var stream = new MemoryStream();
                _client.DownloadFile(path, stream);
                stream.Position = 0;
                return stream;
            }, ct);
        }

        public Task WriteAsync(string path, Stream content, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) return;
                EnsureConnected();
                _client.UploadFile(content, path);
            }, ct);
        }

        /// <summary>
        /// SFTP GetAttributes로 원격 파일 크기 조회.
        /// </summary>
        public Task<long> GetFileSizeAsync(string path, CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) return -1L;
                EnsureConnected();
                try
                {
                    var attrs = _client.GetAttributes(path);
                    return attrs.IsDirectory ? -1L : attrs.Size;
                }
                catch (Exception ex)
                {
                    DebugLogger.Log($"[SftpProvider] GetFileSizeAsync 오류 ({path}): {ex.Message}");
                    return -1L;
                }
            }, ct);
        }

        /// <summary>
        /// 진행률 콜백을 지원하는 SFTP 다운로드.
        /// SSH.NET의 Action&lt;ulong&gt; 콜백으로 전송 바이트 추적.
        /// </summary>
        public Task DownloadWithProgressAsync(string remotePath, Stream destStream, IProgress<long>? progress, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                if (_client == null) return;
                EnsureConnected();

                Action<ulong>? callback = progress != null
                    ? (ulong bytes) => progress.Report((long)bytes)
                    : null;

                _client.DownloadFile(remotePath, destStream, callback);
            }, ct);
        }

        /// <summary>
        /// 진행률 콜백을 지원하는 SFTP 업로드.
        /// SSH.NET의 Action&lt;ulong&gt; 콜백으로 전송 바이트 추적.
        /// </summary>
        public Task UploadWithProgressAsync(string remotePath, Stream sourceStream, IProgress<long>? progress, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                if (_client == null) return;
                EnsureConnected();

                Action<ulong>? callback = progress != null
                    ? (ulong bytes) => progress.Report((long)bytes)
                    : null;

                // Direct Edit 자동 저장이 기존 원격 파일을 덮어써야 하므로 명시적으로 허용한다.
                _client.UploadFile(sourceStream, remotePath, true, callback);
            }, ct);
        }

        /// <summary>원격 파일/폴더의 수정 시각을 조회한다.</summary>
        public Task<DateTime?> GetLastWriteTimeAsync(string path, CancellationToken ct = default)
        {
            return Task.Run<DateTime?>(() =>
            {
                if (_client == null) throw new InvalidOperationException("SFTP 연결이 초기화되지 않았습니다.");
                EnsureConnected();

                try
                {
                    var attributes = _client.GetAttributes(path);
                    return attributes.LastWriteTimeUtc == DateTime.MinValue
                        ? null
                        : attributes.LastWriteTimeUtc;
                }
                catch
                {
                    return null;
                }
            }, ct);
        }

        /// <summary>원격 파일의 수정 시각(UTC)을 설정한다.</summary>
        public Task SetLastWriteTimeAsync(
            string path,
            DateTime lastWriteTimeUtc,
            CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) throw new InvalidOperationException("SFTP 연결이 초기화되지 않았습니다.");
                EnsureConnected();
                _client.SetLastWriteTimeUtc(path, lastWriteTimeUtc);
            }, ct);
        }

        /// <summary>
        /// 원격 파일을 <paramref name="offset"/> 위치부터 읽어 로컬 스트림에 이어 쓴다.
        /// SSH.NET의 SftpFileStream은 seek를 지원하므로 REST/SFTP 오프셋 재개가 가능하다.
        /// </summary>
        public Task DownloadRangeAsync(
            string remotePath,
            Stream destination,
            long offset,
            IProgress<long>? progress,
            CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) throw new InvalidOperationException("SFTP 연결이 초기화되지 않았습니다.");
                EnsureConnected();

                using var source = _client.OpenRead(remotePath);
                if (offset > 0)
                    source.Seek(offset, SeekOrigin.Begin);

                var buffer = new byte[1024 * 1024];
                long total = offset;
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    destination.Write(buffer, 0, read);
                    total += read;
                    progress?.Report(total);
                }

                destination.Flush();
            }, ct);
        }

        /// <summary>
        /// 로컬 스트림의 <paramref name="offset"/> 위치부터 원격 파일에 이어 쓴다.
        /// 원격 임시 파일을 OpenOrCreate로 열고 해당 위치로 seek한다.
        /// </summary>
        public Task UploadRangeAsync(
            string remotePath,
            Stream source,
            long offset,
            IProgress<long>? progress,
            CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) throw new InvalidOperationException("SFTP 연결이 초기화되지 않았습니다.");
                EnsureConnected();

                using var remote = _client.Open(remotePath, FileMode.OpenOrCreate, FileAccess.Write);
                if (offset > 0)
                {
                    remote.Seek(offset, SeekOrigin.Begin);
                    source.Seek(offset, SeekOrigin.Begin);
                }

                try
                {
                    var buffer = new byte[1024 * 1024];
                    long total = offset;
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        remote.Write(buffer, 0, read);
                        total += read;
                        progress?.Report(total);
                    }
                }
                finally
                {
                    // 취소/실패 시에도 지금까지 받은 바이트를 원격에 남겨 재개 지점을 보존한다.
                    try { remote.Flush(); } catch { }
                }
            }, ct);
        }

        /// <summary>SFTP 속성의 권한 플래그를 chmod 모드 값으로 변환한다.</summary>
        private static short BuildUnixMode(Renci.SshNet.Sftp.SftpFileAttributes attributes)
        {
            short mode = 0;
            if (attributes.OwnerCanRead) mode |= 0x100;    // 0400
            if (attributes.OwnerCanWrite) mode |= 0x80;    // 0200
            if (attributes.OwnerCanExecute) mode |= 0x40;  // 0100
            if (attributes.GroupCanRead) mode |= 0x20;     // 0040
            if (attributes.GroupCanWrite) mode |= 0x10;    // 0020
            if (attributes.GroupCanExecute) mode |= 0x8;   // 0010
            if (attributes.OthersCanRead) mode |= 0x4;     // 0004
            if (attributes.OthersCanWrite) mode |= 0x2;    // 0002
            if (attributes.OthersCanExecute) mode |= 0x1;  // 0001
            if (attributes.IsUIDBitSet) mode |= 0x800;     // 04000
            if (attributes.IsGroupIDBitSet) mode |= 0x400; // 02000
            if (attributes.IsStickyBitSet) mode |= 0x200;  // 01000
            return mode;
        }

        /// <summary>완료된 임시 파일을 최종 경로로 교체한다. POSIX rename을 우선 시도한다.</summary>
        public Task ReplaceRemoteFileAsync(
            string sourcePath,
            string destinationPath,
            CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                if (_client == null) throw new InvalidOperationException("SFTP 연결이 초기화되지 않았습니다.");
                EnsureConnected();

                // 기존 파일의 POSIX 권한을 임시 파일에 복사한 뒤 교체한다.
                try
                {
                    if (_client.Exists(destinationPath))
                    {
                        var attributes = _client.GetAttributes(destinationPath);
                        _client.ChangePermissions(sourcePath, BuildUnixMode(attributes));
                    }
                }
                catch
                {
                    // 서버가 SETSTAT를 허용하지 않아도 파일 교체는 계속한다.
                }

                try
                {
                    _client.RenameFile(sourcePath, destinationPath, isPosix: true);
                }
                catch (SshException)
                {
                    // 서버가 posix-rename을 지원하지 않으면 기존 파일을 지우고 rename한다.
                    if (_client.Exists(destinationPath))
                        _client.DeleteFile(destinationPath);
                    _client.RenameFile(sourcePath, destinationPath);
                }
            }, ct);
        }

        private void DeleteDirectoryRecursive(string path, CancellationToken ct)
        {
            if (_client == null) return;

            foreach (var entry in _client.ListDirectory(path))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Name == "." || entry.Name == "..") continue;

                if (entry.IsDirectory)
                    DeleteDirectoryRecursive(entry.FullName, ct);
                else
                    _client.DeleteFile(entry.FullName);
            }
            _client.DeleteDirectory(path);
        }

        public void Dispose()
        {
            if (_client != null)
            {
                try
                {
                    if (_client.IsConnected) _client.Disconnect();
                }
                catch (Exception ex)
                {
                    DebugLogger.Log($"[SftpProvider] Disconnect 중 오류 (무시): {ex.Message}");
                }
                _client.Dispose();
                _client = null;
            }
        }
    }
}
