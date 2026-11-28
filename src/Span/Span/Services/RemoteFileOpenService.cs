using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Span.Helpers;
using Span.Services.FileOperations;

namespace Span.Services
{
    /// <summary>
    /// 원격(SFTP/FTP) 파일을 로컬 임시 파일로 내려받아 기본 앱으로 열고,
    /// 로컬에서 저장이 발생하면 원격 경로로 다시 업로드한다(Xftp Direct Edit에 해당).
    ///
    /// Windows ShellExecute는 sftp:// URI를 열 수 없으므로(연결 프로그램을 묻는
    /// 대화상자만 뜬다), 압축 파일 내부 항목을 임시로 풀어 여는 기존 흐름과 같은
    /// 방식으로 "원격 → 로컬 임시 파일 → ShellExecute" 경로를 만든다.
    ///
    /// 같은 원격 파일을 다시 열면 기존 로컬 사본을 재사용한다. 저장 중인 내용을
    /// 덮어쓰지 않고, 파일 경로도 안정적으로 유지해 에디터의 최근 파일/리로드와
    /// FileSystemWatcher가 함께 동작하게 하기 위함이다.
    /// </summary>
    public sealed class RemoteFileOpenService
    {
        private static readonly string TempRoot =
            Path.Combine(Path.GetTempPath(), "Span_Remote");

        private static readonly HashSet<string> ReservedFileNames =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
            };

        private readonly FileSystemRouter _router;
        private readonly IToolSettings _settings;

        /// <summary>같은 원격 URI를 동시에 열 때 중복 다운로드를 막는다.</summary>
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _openLocks =
            new(StringComparer.Ordinal);

        /// <summary>현재 열려 있는 원격 파일의 로컬 사본과 watcher.</summary>
        private readonly ConcurrentDictionary<string, RemoteOpenSession> _sessions =
            new(StringComparer.Ordinal);

        private static int _cleanupStarted;

        /// <summary>로컬 저장 내용이 서버로 업로드되면 발생. 인자는 표시 이름.</summary>
        public event Action<string>? RemoteEditUploaded;

        /// <summary>자동 업로드 실패 시 발생. 인자는 (표시 이름, 오류 메시지).</summary>
        public event Action<string, string>? RemoteEditUploadFailed;

        /// <summary>
        /// 원격 파일이 다운로드 이후 서버에서 바뀌어 자동 업로드를 건너뛸 때 발생.
        /// 인자는 (표시 이름, 원격 URI). 사용자가 명시적으로 덮어쓸 수 있다.
        /// </summary>
        public event Action<string, string>? RemoteEditConflictDetected;

        public RemoteFileOpenService(FileSystemRouter router, IToolSettings settings)
        {
            _router = router ?? throw new ArgumentNullException(nameof(router));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));

            // 오래된 임시 파일 정리는 백그라운드에서 한 번만. 앱 시작을 막지 않는다.
            if (Interlocked.Exchange(ref _cleanupStarted, 1) == 0)
                _ = Task.Run(CleanupOldTempFiles);
        }

        /// <summary>
        /// 원격 파일을 로컬 임시 파일로 내려받고 경로를 반환한다.
        /// 이미 열려 있는 파일이면 로컬 사본을 그대로 재사용한다(저장 중 내용 보존).
        /// </summary>
        public async Task<string> DownloadToTempAsync(string remoteUri, CancellationToken ct = default)
        {
            if (!FileSystemRouter.IsRemotePath(remoteUri))
                throw new ArgumentException("Not a remote path.", nameof(remoteUri));

            var openGate = _openLocks.GetOrAdd(remoteUri, _ => new SemaphoreSlim(1, 1));
            await openGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_sessions.TryGetValue(remoteUri, out var existing))
                {
                    if (File.Exists(existing.LocalPath))
                        return existing.LocalPath;

                    existing.Dispose();
                    _sessions.TryRemove(remoteUri, out _);
                }

                var localPath = BuildLocalPath(remoteUri);
                var partPath = localPath + ".part";
                Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);

                try
                {
                    await DownloadCoreAsync(remoteUri, partPath, ct).ConfigureAwait(false);

                    try
                    {
                        File.Move(partPath, localPath, overwrite: true);
                    }
                    catch (IOException)
                    {
                        // 이전 실행에서 남은 임시 파일을 다른 에디터가 잠그고 있으면
                        // 고유 이름으로 우회한다.
                        localPath = BuildLocalPath(remoteUri, unique: true);
                        File.Move(partPath, localPath);
                    }
                }
                catch
                {
                    try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                    throw;
                }

                var hash = await ComputeFileHashAsync(localPath, ct).ConfigureAwait(false);
                var displayName = FileOperationHelpers.GetFileName(remoteUri);
                long localSize = new FileInfo(localPath).Length;
                DateTime? remoteWriteTime = await TryGetRemoteWriteTimeAsync(remoteUri, ct)
                    .ConfigureAwait(false);
                var session = new RemoteOpenSession(
                    remoteUri, localPath, displayName, hash, localSize, remoteWriteTime);
                StartWatcher(session);
                _sessions[remoteUri] = session;

                DebugLogger.Log($"[RemoteFileOpen] Downloaded {remoteUri} -> {localPath}");
                return localPath;
            }
            finally
            {
                openGate.Release();
            }
        }

        /// <summary>
        /// 미리보기용 읽기 전용 로컬 사본을 준비한다. Direct Edit 세션이 이미 있으면
        /// 그 로컬 사본(편집 중 내용)을 그대로 보여주고, 없으면 임시 폴더로 내려받는다.
        /// FileSystemWatcher를 만들지 않으므로 미리보기만으로 업로드가 발생하지 않는다.
        /// </summary>
        public async Task<string> DownloadToTempForReadAsync(
            string remoteUri,
            long maxBytes,
            CancellationToken ct = default)
        {
            if (!FileSystemRouter.IsRemotePath(remoteUri))
                throw new ArgumentException("Not a remote path.", nameof(remoteUri));

            if (_sessions.TryGetValue(remoteUri, out var existing) &&
                File.Exists(existing.LocalPath))
            {
                return existing.LocalPath;
            }

            var gate = _openLocks.GetOrAdd(
                remoteUri + "|preview", _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string localPath = BuildPreviewPath(remoteUri);
                string partPath = localPath + ".part";
                Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);

                try
                {
                    await DownloadCoreAsync(remoteUri, partPath, ct, maxBytes).ConfigureAwait(false);
                    File.Move(partPath, localPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
                    throw;
                }

                return localPath;
            }
            finally
            {
                gate.Release();
            }
        }

        private static string BuildPreviewPath(string remoteUri)
        {
            var fileName = SanitizeFileName(remoteUri);
            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(remoteUri)))[..16].ToLowerInvariant();
            return Path.Combine(TempRoot, "preview", hash, fileName);
        }

        private static string SanitizeFileName(string remoteUri)
        {
            var fileName = FileOperationHelpers.GetFileName(remoteUri);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "remote-file";

            foreach (var invalid in Path.GetInvalidFileNameChars())
                fileName = fileName.Replace(invalid, '_');

            fileName = fileName.Trim().TrimEnd('.');
            if (string.IsNullOrEmpty(fileName)) fileName = "remote-file";

            var extension = Path.GetExtension(fileName);
            var stem = Path.GetFileNameWithoutExtension(fileName);
            if (string.IsNullOrEmpty(stem)) stem = "remote-file";
            if (stem.Length > 80) stem = stem[..80];
            if (extension.Length > 24) extension = extension[..24];
            if (ReservedFileNames.Contains(stem)) stem = "_" + stem;

            return stem + extension;
        }

        private async Task DownloadCoreAsync(
            string remoteUri,
            string destPath,
            CancellationToken ct,
            long maxBytes = long.MaxValue)
        {
            var provider = _router.GetConnectionForPath(remoteUri)
                ?? throw new InvalidOperationException("Remote connection not found.");

            var remotePath = FileSystemRouter.ExtractRemotePath(remoteUri);
            var gate = await RemoteConnectionLock.AcquireAsync(remoteUri, ct).ConfigureAwait(false);
            try
            {
                if (provider is IResumableFileTransferProvider resumable)
                {
                    long size = await resumable.GetFileSizeAsync(remotePath, ct).ConfigureAwait(false);
                    if (size > maxBytes)
                    {
                        throw new IOException(
                            $"Remote file is too large for this preview ({size} bytes).");
                    }
                }

                await using var dest = new FileStream(
                    destPath, FileMode.Create, FileAccess.Write, FileShare.None,
                    1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

                // FTP/SFTP은 스트리밍 다운로드를 제공한다. OpenReadAsync(내부적으로
                // MemoryStream에 전체 파일을 받는 경로)를 피해 큰 파일의 메모리 사용을 줄인다.
                switch (provider)
                {
                    case FtpProvider ftp:
                        await ftp.DownloadWithProgressAsync(remotePath, dest, null, ct)
                            .ConfigureAwait(false);
                        break;

                    case SftpProvider sftp:
                        await sftp.DownloadWithProgressAsync(remotePath, dest, null, ct)
                            .ConfigureAwait(false);
                        break;

                    default:
                        using (var source = await provider.OpenReadAsync(remotePath, ct)
                                   .ConfigureAwait(false))
                        {
                            await source.CopyToAsync(dest, ct).ConfigureAwait(false);
                        }
                        break;
                }
            }
            finally
            {
                RemoteConnectionLock.Release(gate);
            }
        }

        private void StartWatcher(RemoteOpenSession session)
        {
            try
            {
                var directory = Path.GetDirectoryName(session.LocalPath);
                var fileName = Path.GetFileName(session.LocalPath);
                if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName)) return;

                var watcher = new FileSystemWatcher(directory, fileName)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite |
                                   NotifyFilters.Size | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };

                watcher.Changed += (_, _) => ScheduleUpload(session);
                watcher.Created += (_, _) => ScheduleUpload(session);
                watcher.Renamed += (_, _) => ScheduleUpload(session);
                // 원자적 저장(삭제 후 생성)에서 삭제 이벤트만 먼저 올 수 있다.
                watcher.Deleted += (_, _) => ScheduleUpload(session);
                watcher.Error += (_, e) =>
                {
                    DebugLogger.Log($"[RemoteFileOpen] Watcher error ({session.RemoteUri}): {e.GetException().Message}");
                    // 버퍼 오버플로 등으로 이벤트를 놓쳤을 수 있으므로 현재 내용을 한 번 동기화한다.
                    ScheduleUpload(session);
                };

                session.Watcher = watcher;
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[RemoteFileOpen] Failed to watch {session.LocalPath}: {ex.Message}");
            }
        }

        private void ScheduleUpload(RemoteOpenSession session)
        {
            if (session.Disposed) return;

            lock (session.DebounceLock)
            {
                if (session.Disposed) return;

                // 에디터가 여러 번 쓰는 동안 매번 업로드하지 않도록 디바운스.
                session.Debounce?.Dispose();
                session.Debounce = new Timer(
                    _ => UploadOnceAsync(session).FireAndForget("RemoteEditUpload"),
                    null, 1500, Timeout.Infinite);
            }
        }

        private async Task UploadOnceAsync(RemoteOpenSession session)
        {
            if (session.Disposed || !_settings.AutoUploadRemoteEdits) return;

            await session.UploadGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (session.Disposed || !_settings.AutoUploadRemoteEdits) return;

                if (!File.Exists(session.LocalPath))
                {
                    // 원자적 저장은 삭제 → 생성 사이에 잠깐 파일이 없을 수 있다.
                    await Task.Delay(700).ConfigureAwait(false);
                    if (!File.Exists(session.LocalPath)) return;
                }

                var hash = await ComputeFileHashWithRetryAsync(session.LocalPath).ConfigureAwait(false);
                if (hash == null) return;

                // 다운로드 직후와 같은 내용이면 업로드하지 않는다.
                if (string.Equals(hash, session.LastSyncedHash, StringComparison.Ordinal))
                    return;

                // 다른 클라이언트/사용자가 원격 파일을 바꿨다면 로컬 수정으로 덮어쓰지 않는다.
                if (await HasRemoteChangedAsync(session).ConfigureAwait(false))
                {
                    if (!string.Equals(hash, session.LastConflictHash, StringComparison.Ordinal))
                    {
                        session.LastConflictHash = hash;
                        DebugLogger.Log(
                            $"[RemoteFileOpen] Remote changed since open, upload skipped: {session.RemoteUri}");
                        RemoteEditConflictDetected?.Invoke(session.DisplayName, session.RemoteUri);
                    }
                    return;
                }

                await UploadCoreAsync(session, hash, CancellationToken.None).ConfigureAwait(false);

                // 업로드 중에 로컬이 또 바뀌었으면 한 번 더 업로드한다.
                var afterHash = await ComputeFileHashWithRetryAsync(session.LocalPath).ConfigureAwait(false);
                if (afterHash != null && !string.Equals(afterHash, hash, StringComparison.Ordinal))
                {
                    ScheduleUpload(session);
                    return;
                }

                session.LastSyncedHash = hash;
                session.LastRemoteSize = new FileInfo(session.LocalPath).Length;
                session.LastRemoteWriteTime = await TryGetRemoteWriteTimeAsync(
                    session.RemoteUri, CancellationToken.None).ConfigureAwait(false);
                session.LastConflictHash = null;
                RemoteEditUploaded?.Invoke(session.DisplayName);
            }
            catch (FileNotFoundException)
            {
                // 원자적 저장의 삭제/이름 변경 구간과 겹친 경우. 다음 watcher 이벤트에서 다시 시도한다.
            }
            catch (DirectoryNotFoundException)
            {
                // 위와 동일.
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[RemoteFileOpen] Upload failed ({session.RemoteUri}): {ex.Message}");
                RemoteEditUploadFailed?.Invoke(session.DisplayName, ex.Message);
            }
            finally
            {
                session.UploadGate.Release();
            }
        }

        /// <summary>
        /// 원격 변경 충돌을 사용자가 명시적으로 덮어쓸 때 호출한다.
        /// 자동 업로드 설정과 무관하게 로컬 저장 내용을 원자적으로 업로드한다.
        /// </summary>
        public async Task<bool> ForceUploadAsync(string remoteUri)
        {
            if (!_sessions.TryGetValue(remoteUri, out var session) || session.Disposed)
                return false;

            await session.UploadGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (session.Disposed || !File.Exists(session.LocalPath))
                    return false;

                string hash = await ComputeFileHashWithRetryAsync(session.LocalPath)
                    .ConfigureAwait(false) ?? throw new IOException("Could not read local file.");
                await UploadCoreAsync(session, hash, CancellationToken.None)
                    .ConfigureAwait(false);

                session.LastSyncedHash = hash;
                session.LastRemoteSize = new FileInfo(session.LocalPath).Length;
                session.LastRemoteWriteTime = await TryGetRemoteWriteTimeAsync(
                    session.RemoteUri, CancellationToken.None).ConfigureAwait(false);
                session.LastConflictHash = null;
                RemoteEditUploaded?.Invoke(session.DisplayName);
                return true;
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[RemoteFileOpen] Forced upload failed ({remoteUri}): {ex.Message}");
                RemoteEditUploadFailed?.Invoke(session.DisplayName, ex.Message);
                return false;
            }
            finally
            {
                session.UploadGate.Release();
            }
        }

        private async Task UploadCoreAsync(RemoteOpenSession session, string localHash, CancellationToken ct)
        {
            var provider = _router.GetConnectionForPath(session.RemoteUri)
                ?? throw new InvalidOperationException("Remote connection not found.");

            var remotePath = FileSystemRouter.ExtractRemotePath(session.RemoteUri);
            var gate = await RemoteConnectionLock.AcquireAsync(session.RemoteUri, ct)
                .ConfigureAwait(false);
            try
            {
                var resumable = provider as IResumableFileTransferProvider;
                if (resumable == null)
                {
                    // 임시 파일 + 원자적 교체를 지원하지 않는 공급자는 기존처럼 직접 업로드.
                    await using var direct = OpenLocalForRead(session.LocalPath);
                    switch (provider)
                    {
                        case FtpProvider ftp:
                            await ftp.UploadWithProgressAsync(remotePath, direct, null, ct)
                                .ConfigureAwait(false);
                            break;

                        case SftpProvider sftp:
                            await sftp.UploadWithProgressAsync(remotePath, direct, null, ct)
                                .ConfigureAwait(false);
                            break;

                        default:
                            await provider.WriteAsync(remotePath, direct, ct).ConfigureAwait(false);
                            break;
                    }
                    return;
                }

                // 에디터가 저장한 내용을 원격 임시 파일에 먼저 쓴 뒤 rename으로 교체한다.
                // 업로드 도중 연결이 끊겨도 기존 원격 파일이 잘린 채 남지 않는다.
                string remotePart = $"{remotePath}.{session.TempSuffix}.spanpart";
                long expectedSize = new FileInfo(session.LocalPath).Length;
                try
                {
                    if (await provider.ExistsAsync(remotePart, ct).ConfigureAwait(false))
                    {
                        await provider.DeleteAsync(remotePart, recursive: false, ct)
                            .ConfigureAwait(false);
                    }

                    await using (var source = OpenLocalForRead(session.LocalPath))
                    {
                        await provider.WriteAsync(remotePart, source, ct).ConfigureAwait(false);
                    }

                    long uploadedSize = await resumable.GetFileSizeAsync(remotePart, ct)
                        .ConfigureAwait(false);
                    if (uploadedSize >= 0 && uploadedSize != expectedSize)
                    {
                        throw new IOException(
                            $"Remote edit upload size mismatch: expected {expectedSize}, got {uploadedSize}.");
                    }

                    ct.ThrowIfCancellationRequested();
                    await resumable.ReplaceRemoteFileAsync(remotePart, remotePath, ct)
                        .ConfigureAwait(false);

                    // 로컬에서 저장한 시각을 원격에도 반영해 동기화/충돌 판정과 일치시킨다.
                    try
                    {
                        await resumable.SetLastWriteTimeAsync(
                            remotePath,
                            File.GetLastWriteTimeUtc(session.LocalPath),
                            ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        DebugLogger.Log(
                            $"[RemoteFileOpen] Preserve mtime failed ({remotePath}): {ex.Message}");
                    }

                    DebugLogger.Log(
                        $"[RemoteFileOpen] Atomic upload {session.RemoteUri} ({localHash[..Math.Min(12, localHash.Length)]})");
                }
                catch
                {
                    try
                    {
                        if (await provider.ExistsAsync(remotePart, CancellationToken.None)
                                .ConfigureAwait(false))
                        {
                            await provider.DeleteAsync(
                                remotePart, recursive: false, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                    catch { }
                    throw;
                }
            }
            finally
            {
                RemoteConnectionLock.Release(gate);
            }
        }

        private static FileStream OpenLocalForRead(string path)
            => new(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

        /// <summary>
        /// 다운로드 당시 기록한 크기/수정 시각과 현재 원격 메타데이터를 비교한다.
        /// 메타데이터를 읽을 수 없으면 안전하게 "변경되지 않음"으로 본다.
        /// </summary>
        private async Task<bool> HasRemoteChangedAsync(RemoteOpenSession session)
        {
            var provider = _router.GetConnectionForPath(session.RemoteUri);
            if (provider is not IResumableFileTransferProvider resumable)
                return false;

            var remotePath = FileSystemRouter.ExtractRemotePath(session.RemoteUri);
            var gate = await RemoteConnectionLock.AcquireAsync(session.RemoteUri, CancellationToken.None)
                .ConfigureAwait(false);
            try
            {
                long size = -1;
                try
                {
                    size = await resumable.GetFileSizeAsync(remotePath, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch { }

                DateTime? writeTime = null;
                try
                {
                    writeTime = await resumable.GetLastWriteTimeAsync(remotePath, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch { }

                bool sizeChanged = size >= 0 && session.LastRemoteSize >= 0 &&
                                   size != session.LastRemoteSize;
                bool timeChanged = writeTime.HasValue && session.LastRemoteWriteTime.HasValue &&
                                   Math.Abs((writeTime.Value - session.LastRemoteWriteTime.Value).TotalSeconds) > 2;
                return sizeChanged || timeChanged;
            }
            finally
            {
                RemoteConnectionLock.Release(gate);
            }
        }

        private async Task<DateTime?> TryGetRemoteWriteTimeAsync(string remoteUri, CancellationToken ct)
        {
            var provider = _router.GetConnectionForPath(remoteUri);
            if (provider is not IResumableFileTransferProvider resumable)
                return null;

            var remotePath = FileSystemRouter.ExtractRemotePath(remoteUri);
            var gate = await RemoteConnectionLock.AcquireAsync(remoteUri, ct).ConfigureAwait(false);
            try
            {
                return await resumable.GetLastWriteTimeAsync(remotePath, ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
            finally
            {
                RemoteConnectionLock.Release(gate);
            }
        }

        private static async Task<string?> ComputeFileHashWithRetryAsync(string path, int attempts = 6)
        {
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    return await ComputeFileHashAsync(path, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (i == attempts - 1) throw;
                    await Task.Delay(200).ConfigureAwait(false);
                }
            }
            return null;
        }

        private static async Task<string> ComputeFileHashAsync(string path, CancellationToken ct)
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

            var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            return Convert.ToHexString(hash);
        }

        private static string BuildLocalPath(string remoteUri, bool unique = false)
        {
            string fileName = SanitizeFileName(remoteUri);
            var extension = Path.GetExtension(fileName);
            var stem = Path.GetFileNameWithoutExtension(fileName);

            // 원격 URI별 하위 폴더 + 64비트 해시. 같은 이름의 다른 원격 파일도 충돌하지 않고,
            // 같은 파일을 다시 열면 같은 경로를 재사용한다.
            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(remoteUri)))[..16].ToLowerInvariant();

            var suffix = unique
                ? "_" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
                : "";

            return Path.Combine(TempRoot, hash, $"{stem}{suffix}{extension}");
        }

        private static void CleanupOldTempFiles()
        {
            try
            {
                if (!Directory.Exists(TempRoot)) return;

                var cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (var file in Directory.EnumerateFiles(TempRoot, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                            File.Delete(file);
                    }
                    catch
                    {
                        // 다른 앱이 아직 열고 있거나 접근이 거부된 파일은 다음에 정리.
                    }
                }

                foreach (var directory in Directory.EnumerateDirectories(TempRoot, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (Directory.GetFileSystemEntries(directory).Length == 0 &&
                            Directory.GetLastWriteTimeUtc(directory) < cutoff)
                        {
                            Directory.Delete(directory);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                DebugLogger.Log($"[RemoteFileOpen] Temp cleanup failed: {ex.Message}");
            }
        }

        private sealed class RemoteOpenSession : IDisposable
        {
            public RemoteOpenSession(
                string remoteUri,
                string localPath,
                string displayName,
                string initialHash,
                long initialRemoteSize,
                DateTime? initialRemoteWriteTime)
            {
                RemoteUri = remoteUri;
                LocalPath = localPath;
                DisplayName = displayName;
                LastSyncedHash = initialHash;
                LastRemoteSize = initialRemoteSize;
                LastRemoteWriteTime = initialRemoteWriteTime;
                TempSuffix = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(remoteUri)))[..12].ToLowerInvariant();
            }

            public string RemoteUri { get; }
            public string LocalPath { get; }
            public string DisplayName { get; }
            public string TempSuffix { get; }
            public string LastSyncedHash { get; set; }
            public long LastRemoteSize { get; set; }
            public DateTime? LastRemoteWriteTime { get; set; }
            public string? LastConflictHash { get; set; }
            public FileSystemWatcher? Watcher { get; set; }
            public Timer? Debounce { get; set; }
            public object DebounceLock { get; } = new();
            public SemaphoreSlim UploadGate { get; } = new(1, 1);
            public volatile bool Disposed;

            public void Dispose()
            {
                Disposed = true;

                try { Watcher?.Dispose(); } catch { }

                lock (DebounceLock)
                {
                    Debounce?.Dispose();
                    Debounce = null;
                }
            }
        }
    }
}
