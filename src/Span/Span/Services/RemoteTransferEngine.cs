using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Span.Services
{
    /// <summary>
    /// 전송 작업 하나를 실제로 수행한다. 다운로드/업로드/서버 간 전송 모두
    /// 로컬 또는 원격의 .spanpart 파일에 부분 바이트를 남겨 재개할 수 있다.
    /// </summary>
    internal sealed class RemoteTransferEngine
    {
        private const int BufferSize = 1024 * 1024;
        private static readonly string LocalTempRoot =
            Path.Combine(Path.GetTempPath(), "Span_Transfers");

        internal static string LocalTempRootPath => LocalTempRoot;

        private readonly FileSystemRouter _router;

        public RemoteTransferEngine(FileSystemRouter router)
        {
            _router = router ?? throw new ArgumentNullException(nameof(router));
        }

        public async Task ExecuteAsync(TransferJob job, IProgress<long> progress, CancellationToken ct)
        {
            var connectionPaths = new List<string>(2);
            if (job.Direction != TransferDirection.LocalCopy)
            {
                if (FileSystemRouter.IsRemotePath(job.SourcePath))
                    connectionPaths.Add(job.SourcePath);
                if (FileSystemRouter.IsRemotePath(job.DestinationPath))
                    connectionPaths.Add(job.DestinationPath);
            }

            var gates = await RemoteConnectionLock.AcquireManyAsync(connectionPaths, ct)
                .ConfigureAwait(false);

            try
            {
                switch (job.Direction)
                {
                    case TransferDirection.Download:
                        await DownloadAsync(job, progress, ct).ConfigureAwait(false);
                        break;
                    case TransferDirection.Upload:
                        await UploadAsync(job, progress, ct).ConfigureAwait(false);
                        break;
                    case TransferDirection.RemoteToRemote:
                        await RemoteToRemoteAsync(job, progress, ct).ConfigureAwait(false);
                        break;
                    case TransferDirection.LocalCopy:
                        await LocalCopyAsync(job, progress, ct).ConfigureAwait(false);
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown transfer direction: {job.Direction}");
                }
            }
            finally
            {
                RemoteConnectionLock.ReleaseMany(gates);
            }
        }

        private async Task DownloadAsync(TransferJob job, IProgress<long> progress, CancellationToken ct)
        {
            var provider = GetProvider(job.SourcePath);
            var resumable = provider as IResumableFileTransferProvider;
            var remotePath = FileSystemRouter.ExtractRemotePath(job.SourcePath);

            long? remoteSize = await TryGetRemoteSizeAsync(resumable, remotePath, ct).ConfigureAwait(false);
            if (!remoteSize.HasValue && job.TotalBytes > 0)
                remoteSize = job.TotalBytes;

            var part = await DownloadToLocalPartAsync(
                job, provider, resumable, remotePath, remoteSize, progress, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            var dest = job.DestinationPath;
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            MoveFileAcrossVolumes(part, dest);
            progress.Report(new FileInfo(dest).Length);

            if (job.IsMove)
                await DeleteSourceAsync(job.SourcePath, ct).ConfigureAwait(false);
        }

        private async Task UploadAsync(TransferJob job, IProgress<long> progress, CancellationToken ct)
        {
            var source = job.SourcePath;
            if (!File.Exists(source))
                throw new FileNotFoundException("Local source file not found.", source);

            await UploadLocalFileAsync(job, source, progress, ct).ConfigureAwait(false);
            progress.Report(new FileInfo(source).Length);

            if (job.IsMove)
                File.Delete(source);
        }

        private async Task RemoteToRemoteAsync(TransferJob job, IProgress<long> progress, CancellationToken ct)
        {
            var sourceProvider = GetProvider(job.SourcePath);
            var sourceResumable = sourceProvider as IResumableFileTransferProvider;
            var sourceRemotePath = FileSystemRouter.ExtractRemotePath(job.SourcePath);

            long? sourceSize = await TryGetRemoteSizeAsync(sourceResumable, sourceRemotePath, ct).ConfigureAwait(false);
            if (!sourceSize.HasValue && job.TotalBytes > 0)
                sourceSize = job.TotalBytes / 2;

            var downloadProgress = new Progress<long>(bytes => progress.Report(bytes));

            var part = await DownloadToLocalPartAsync(
                job, sourceProvider, sourceResumable, sourceRemotePath, sourceSize, downloadProgress, ct)
                .ConfigureAwait(false);

            long actualSize = new FileInfo(part).Length;

            var uploadProgress = new Progress<long>(bytes => progress.Report(actualSize + bytes));
            await UploadLocalFileAsync(job, part, uploadProgress, ct).ConfigureAwait(false);
            progress.Report(actualSize * 2);

            // 업로드가 실패/취소되면 로컬 부분 파일을 남겨 다음 재시도에서 이어 쓴다.
            try { if (File.Exists(part)) File.Delete(part); } catch { }

            if (job.IsMove)
                await DeleteSourceAsync(job.SourcePath, ct).ConfigureAwait(false);
        }

        private Task LocalCopyAsync(TransferJob job, IProgress<long> progress, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                long expected = new FileInfo(job.SourcePath).Length;

                if (job.IsMove)
                    MoveFileAcrossVolumes(job.SourcePath, job.DestinationPath);
                else
                    File.Copy(job.SourcePath, job.DestinationPath, overwrite: true);

                long actual = new FileInfo(job.DestinationPath).Length;
                if (expected != actual)
                {
                    throw new IOException(
                        $"Local copy size mismatch: expected {expected}, got {actual}.");
                }

                progress.Report(job.TotalBytes);
            }, ct);
        }

        /// <summary>
        /// 원격 파일을 로컬 임시 .spanpart로 내려받는다. 기존 .spanpart 크기를
        /// 오프셋으로 사용해 중단된 지점부터 이어 받는다.
        /// </summary>
        private async Task<string> DownloadToLocalPartAsync(
            TransferJob job,
            IFileSystemProvider provider,
            IResumableFileTransferProvider? resumable,
            string remotePath,
            long? remoteSize,
            IProgress<long> progress,
            CancellationToken ct)
        {
            var part = GetLocalPartPath(job);
            var partDir = Path.GetDirectoryName(part);
            if (!string.IsNullOrEmpty(partDir))
                Directory.CreateDirectory(partDir);

            bool partExists = File.Exists(part);

            // 원격 크기를 알 수 없으면 이전 부분 파일이 같은 내용인지 보장할 수 없다.
            if (partExists && !remoteSize.HasValue)
            {
                File.Delete(part);
                partExists = false;
            }

            // 원격 크기가 큐 등록 시점과 달라졌다면 이전 부분 파일은 다른 내용일 수 있다.
            if (partExists && remoteSize.HasValue && job.TotalBytes > 0)
            {
                long expectedSize = job.Direction == TransferDirection.RemoteToRemote
                    ? Math.Max(job.TotalBytes / 2, 0)
                    : job.TotalBytes;

                if (expectedSize > 0 && remoteSize.Value != expectedSize)
                {
                    File.Delete(part);
                    partExists = false;
                }
            }

            long offset = partExists ? new FileInfo(part).Length : 0;

            if (remoteSize.HasValue && offset > remoteSize.Value)
            {
                // 이전 시도에서 대상 파일이 바뀌어 부분 파일이 더 큰 경우.
                File.Delete(part);
                offset = 0;
                partExists = false;
            }

            // 재개 전에 원격 파일의 수정 시각이 부분 파일을 만들 때와 같은지 확인한다.
            // 크기가 같은 내용 변경이면 offset 이어받기가 손상된 파일을 만들 수 있다.
            if (partExists && offset > 0)
            {
                var currentWriteTime = await TryGetRemoteWriteTimeAsync(
                    resumable, remotePath, ct).ConfigureAwait(false);
                if (currentWriteTime.HasValue)
                {
                    var remoteUtc = DateTime.SpecifyKind(
                        currentWriteTime.Value, DateTimeKind.Utc);
                    var partUtc = File.GetLastWriteTimeUtc(part);
                    if (Math.Abs((remoteUtc - partUtc).TotalSeconds) > 2)
                    {
                        File.Delete(part);
                        offset = 0;
                        partExists = false;
                    }
                }
            }

            bool needsDownload = !remoteSize.HasValue || offset < remoteSize.Value;
            if (needsDownload)
            {
                await using var dest = new FileStream(
                    part,
                    offset > 0 ? FileMode.Append : FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);

                if (resumable != null)
                {
                    await resumable.DownloadRangeAsync(remotePath, dest, offset, progress, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    using var source = await provider.OpenReadAsync(remotePath, ct).ConfigureAwait(false);
                    if (offset > 0)
                        await SkipBytesAsync(source, offset, ct).ConfigureAwait(false);
                    await source.CopyToAsync(dest, ct).ConfigureAwait(false);
                }

                await dest.FlushAsync(ct).ConfigureAwait(false);
            }

            // 0바이트 파일이거나 이미 완료된 경우에도 빈 부분 파일을 보장한다.
            if (!File.Exists(part))
                File.Create(part).Dispose();

            if (remoteSize.HasValue)
            {
                long actualSize = new FileInfo(part).Length;
                if (actualSize != remoteSize.Value)
                {
                    // 크기가 다르면 다음 재시도에서 손상된 부분 파일에 이어 쓰지 않는다.
                    try { File.Delete(part); } catch { }
                    throw new IOException(
                        $"Download size mismatch: expected {remoteSize.Value}, got {actualSize} ({remotePath}).");
                }
            }

            // 수정 시각을 보존해야 폴더 동기화가 다음 실행에서 변경 여부를 올바르게 판단한다.
            var remoteWriteTime = await TryGetRemoteWriteTimeAsync(resumable, remotePath, ct)
                .ConfigureAwait(false);
            if (remoteWriteTime.HasValue)
            {
                try
                {
                    File.SetLastWriteTimeUtc(
                        part, DateTime.SpecifyKind(remoteWriteTime.Value, DateTimeKind.Utc));
                }
                catch { }
            }

            ct.ThrowIfCancellationRequested();
            return part;
        }

        /// <summary>
        /// 로컬 파일을 원격 임시 .spanpart로 업로드하고, 완료 시 최종 경로로 교체한다.
        /// </summary>
        private async Task UploadLocalFileAsync(
            TransferJob job,
            string localFile,
            IProgress<long> progress,
            CancellationToken ct)
        {
            var provider = GetProvider(job.DestinationPath);
            var resumable = provider as IResumableFileTransferProvider;
            var remoteFinalPath = FileSystemRouter.ExtractRemotePath(job.DestinationPath);

            // 동기화/복원 등으로 대상 폴더가 아직 없을 수 있다. 배치 단위로 한 번만 확인한다.
            int parentSlash = remoteFinalPath.LastIndexOf('/');
            if (parentSlash > 0)
            {
                string parent = remoteFinalPath[..parentSlash];
                if (job.Batch == null || job.Batch.EnsuredRemoteDirectories.TryAdd(parent, 0))
                {
                    try
                    {
                        await EnsureRemoteDirectoryAsync(provider, parent, ct)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        job.Batch?.EnsuredRemoteDirectories.TryRemove(parent, out _);
                        throw;
                    }
                }
            }

            var remotePartPath = GetRemotePartPath(remoteFinalPath, localFile);

            long sourceSize = new FileInfo(localFile).Length;
            DateTime sourceTimeBefore = File.GetLastWriteTimeUtc(localFile);
            long offset = 0;

            if (resumable != null)
            {
                long remotePartSize = -1;
                try
                {
                    remotePartSize = await resumable.GetFileSizeAsync(remotePartPath, ct)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // 아직 임시 파일이 없거나 크기를 알 수 없음.
                }

                if (remotePartSize > 0)
                {
                    offset = remotePartSize;
                }
                else
                {
                    // 크기를 알 수 없으면 이전 부분 파일에 남은 바이트가 섞일 수 있으므로
                    // 재개하지 않고 새로 올린다.
                    try
                    {
                        if (await provider.ExistsAsync(remotePartPath, ct).ConfigureAwait(false))
                        {
                            await provider.DeleteAsync(remotePartPath, recursive: false, ct)
                                .ConfigureAwait(false);
                        }
                    }
                    catch { }
                    offset = 0;
                }

                if (offset > sourceSize)
                {
                    await provider.DeleteAsync(remotePartPath, recursive: false, ct).ConfigureAwait(false);
                    offset = 0;
                }
            }
            else if (await provider.ExistsAsync(remotePartPath, ct).ConfigureAwait(false))
            {
                await provider.DeleteAsync(remotePartPath, recursive: false, ct).ConfigureAwait(false);
            }

            if (sourceSize == 0 && offset == 0)
            {
                // 빈 파일도 원격 임시 파일을 만들어야 Replace가 성공한다.
                using var empty = new MemoryStream();
                await provider.WriteAsync(remotePartPath, empty, ct).ConfigureAwait(false);
            }
            else if (offset < sourceSize)
            {
                await using var source = new FileStream(
                    localFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);

                if (resumable != null)
                {
                    await resumable.UploadRangeAsync(remotePartPath, source, offset, progress, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    if (offset > 0)
                        source.Seek(offset, SeekOrigin.Begin);
                    await provider.WriteAsync(remotePartPath, source, ct).ConfigureAwait(false);
                }
            }

            ct.ThrowIfCancellationRequested();

            if (resumable != null)
            {
                long uploadedSize = await resumable.GetFileSizeAsync(remotePartPath, ct)
                    .ConfigureAwait(false);
                if (uploadedSize >= 0 && uploadedSize != sourceSize)
                {
                    try
                    {
                        await provider.DeleteAsync(remotePartPath, recursive: false, ct)
                            .ConfigureAwait(false);
                    }
                    catch { }
                    throw new IOException(
                        $"Upload size mismatch: expected {sourceSize}, got {uploadedSize} ({remotePartPath}).");
                }

                // 업로드 중 로컬 원본이 바뀌면 잘못된 스냅샷을 원격에 확정하지 않는다.
                var sourceInfo = new FileInfo(localFile);
                if (sourceInfo.Length != sourceSize ||
                    File.GetLastWriteTimeUtc(localFile) != sourceTimeBefore)
                {
                    try
                    {
                        await provider.DeleteAsync(remotePartPath, recursive: false, ct)
                            .ConfigureAwait(false);
                    }
                    catch { }
                    throw new IOException(
                        $"Local source changed during upload: {localFile}");
                }

                await resumable.ReplaceRemoteFileAsync(remotePartPath, remoteFinalPath, ct)
                    .ConfigureAwait(false);

                // 동기화 기준이 되는 원본 수정 시각을 원격에도 보존한다. 서버가
                // MFMT/SETSTAT을 지원하지 않아도 전송 자체는 성공으로 둔다.
                try
                {
                    await resumable.SetLastWriteTimeAsync(
                        remoteFinalPath,
                        sourceTimeBefore,
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Helpers.DebugLogger.Log(
                        $"[TransferEngine] Preserve mtime failed ({remoteFinalPath}): {ex.Message}");
                }
            }
            else
            {
                if (await provider.ExistsAsync(remoteFinalPath, ct).ConfigureAwait(false))
                {
                    await provider.DeleteAsync(remoteFinalPath, recursive: false, ct)
                        .ConfigureAwait(false);
                }
                await provider.RenameAsync(remotePartPath, remoteFinalPath, ct).ConfigureAwait(false);
            }
        }

        private IFileSystemProvider GetProvider(string path)
        {
            return _router.GetConnectionForPath(path)
                ?? throw new InvalidOperationException($"Remote connection not found: {path}");
        }

        private async Task<long?> TryGetRemoteSizeAsync(
            IResumableFileTransferProvider? provider,
            string remotePath,
            CancellationToken ct)
        {
            if (provider == null) return null;
            try
            {
                var size = await provider.GetFileSizeAsync(remotePath, ct).ConfigureAwait(false);
                return size >= 0 ? size : null;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<DateTime?> TryGetRemoteWriteTimeAsync(
            IResumableFileTransferProvider? provider,
            string remotePath,
            CancellationToken ct)
        {
            if (provider == null) return null;
            try
            {
                return await provider.GetLastWriteTimeAsync(remotePath, ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        private async Task DeleteSourceAsync(string sourcePath, CancellationToken ct)
        {
            if (FileSystemRouter.IsRemotePath(sourcePath))
            {
                var provider = GetProvider(sourcePath);
                await provider.DeleteAsync(
                    FileSystemRouter.ExtractRemotePath(sourcePath),
                    recursive: false,
                    ct).ConfigureAwait(false);
            }
            else
            {
                File.Delete(sourcePath);
            }
        }

        private static async Task EnsureRemoteDirectoryAsync(
            IFileSystemProvider provider,
            string remoteDirectory,
            CancellationToken ct)
        {
            string trimmed = remoteDirectory.TrimEnd('/');
            if (trimmed.Length == 0 || trimmed == "/") return;

            if (await provider.ExistsAsync(trimmed, ct).ConfigureAwait(false))
                return;

            int slash = trimmed.LastIndexOf('/');
            if (slash > 0)
            {
                await EnsureRemoteDirectoryAsync(
                    provider, trimmed[..slash], ct).ConfigureAwait(false);
            }

            try
            {
                await provider.CreateDirectoryAsync(trimmed, ct).ConfigureAwait(false);
            }
            catch
            {
                if (!await provider.ExistsAsync(trimmed, ct).ConfigureAwait(false))
                    throw;
            }
        }

        private static async Task SkipBytesAsync(Stream stream, long bytes, CancellationToken ct)        {
            var buffer = new byte[81920];
            while (bytes > 0)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, bytes)), ct)
                    .ConfigureAwait(false);
                if (read <= 0) break;
                bytes -= read;
            }
        }

        /// <summary>같은 볼륨이면 File.Move, 다른 볼륨이면 복사 후 삭제.</summary>
        private static void MoveFileAcrossVolumes(string source, string destination)
        {
            var sourceRoot = Path.GetPathRoot(source);
            var destRoot = Path.GetPathRoot(destination);

            if (string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(source, destination, overwrite: true);
            }
            else
            {
                File.Copy(source, destination, overwrite: true);
                File.Delete(source);
            }
        }

        /// <summary>
        /// 원격 임시 파일 이름에 로컬 소스의 크기/수정 시각을 넣어, 소스가 바뀐 뒤
        /// 이전 부분 파일에 잘못 이어 쓰지 않게 한다.
        /// </summary>
        internal static string GetRemotePartPath(string remoteFinalPath, string localFile)
        {
            try
            {
                var info = new FileInfo(localFile);
                var key = info.Length + "|" + info.LastWriteTimeUtc.Ticks;
                var hash = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8].ToLowerInvariant();
                return $"{remoteFinalPath}.{hash}.spanpart";
            }
            catch
            {
                return remoteFinalPath + ".spanpart";
            }
        }

        /// <summary>
        /// 원격 URI + 대상 경로 + 크기로 결정되는 로컬 부분 파일 경로.
        /// 앱을 재시작한 뒤 같은 전송을 다시 시작해도 같은 경로를 찾아 재개한다.
        /// </summary>
        internal static string GetLocalPartPath(TransferJob job)
        {
            var key = job.SourcePath + "|" + job.DestinationPath + "|" + job.TotalBytes;
            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();

            var extension = Path.GetExtension(job.DisplayName);
            foreach (var invalid in Path.GetInvalidFileNameChars())
                extension = extension.Replace(invalid, '_');
            if (extension.Length > 16)
                extension = extension[..16];

            return Path.Combine(LocalTempRoot, $"{hash}{extension}.spanpart");
        }
    }
}
