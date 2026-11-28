using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Span.Models;
using Span.Services.FileOperations;

namespace Span.Services
{
    /// <summary>동기화 시 복사할 파일 한 쌍.</summary>
    public sealed class SyncFilePair
    {
        public string SourcePath { get; init; } = string.Empty;
        public string DestinationPath { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public long Size { get; init; }
        public DateTime? SourceModified { get; init; }
        /// <summary>양방향 동기화에서 대상 → 원본 방향인지.</summary>
        public bool IsReverse { get; init; }
    }

    /// <summary>미러 동기화에서 삭제할 대상 파일.</summary>
    public sealed class SyncDeleteEntry
    {
        public string Path { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public long Size { get; init; }
    }

    /// <summary>원본 ↔ 대상 동기화 계획.</summary>
    public sealed class FolderSyncPlan
    {
        public string SourceRoot { get; init; } = string.Empty;
        public string DestinationRoot { get; init; } = string.Empty;
        public bool TwoWay { get; init; }
        public List<SyncFilePair> FilesToCopy { get; } = new();
        /// <summary>미러 동기화에서 대상에만 있는 파일(복사 성공 후 삭제).</summary>
        public List<SyncDeleteEntry> FilesToDelete { get; } = new();
        public long TotalBytes { get; set; }
        public int IdenticalCount { get; set; }
        public int DestinationNewerCount { get; set; }
        /// <summary>양방향에서 대상이 더 새로워 대상 → 원본으로 복사하는 수.</summary>
        public int ReverseCount { get; set; }
        public List<string> Errors { get; } = new();
        public int TotalSourceFiles { get; set; }
    }

    /// <summary>
    /// 두 폴더 트리를 비교해 원본에만 있거나 더 새로운 파일을 찾는다.
    /// 삭제는 하지 않는 안전한 단방향 동기화이며, 실제 전송은 전송 큐가 담당한다.
    /// </summary>
    public sealed class FolderSyncService
    {
        private static readonly TimeSpan TimestampTolerance = TimeSpan.FromSeconds(2);
        private const int MaxDepth = 64;
        private const int MaxFiles = 200_000;

        private readonly FileSystemRouter _router;

        public FolderSyncService(FileSystemRouter router)
        {
            _router = router ?? throw new ArgumentNullException(nameof(router));
        }

        public async Task<FolderSyncPlan> BuildPlanAsync(
            string sourceRoot,
            string destinationRoot,
            CancellationToken ct = default,
            bool twoWay = false,
            bool collectDeletions = false)
        {
            if (string.IsNullOrWhiteSpace(sourceRoot) ||
                string.IsNullOrWhiteSpace(destinationRoot))
            {
                throw new ArgumentException("Source and destination folders are required.");
            }

            if (string.Equals(
                    sourceRoot.TrimEnd('\\', '/'),
                    destinationRoot.TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    LocalizationService.L("CannotCopyToSelf"));
            }

            string normalizedSource = sourceRoot.TrimEnd('\\', '/');
            string normalizedDestination = destinationRoot.TrimEnd('\\', '/');
            if (normalizedDestination.StartsWith(
                    normalizedSource + "/", StringComparison.OrdinalIgnoreCase) ||
                normalizedDestination.StartsWith(
                    normalizedSource + "\\", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    LocalizationService.L("CannotCopyToSelf"));
            }

            bool sourceRemote = FileSystemRouter.IsRemotePath(sourceRoot);
            bool destinationRemote = FileSystemRouter.IsRemotePath(destinationRoot);

            var plan = new FolderSyncPlan
            {
                SourceRoot = sourceRoot,
                DestinationRoot = destinationRoot,
                TwoWay = twoWay
            };

            var gates = await RemoteConnectionLock.AcquireManyAsync(
                new[] { sourceRoot, destinationRoot }
                    .Where(FileSystemRouter.IsRemotePath),
                ct).ConfigureAwait(false);

            try
            {
                var sourceFiles = await EnumerateFilesAsync(
                    sourceRoot, sourceRemote, plan.Errors, ct).ConfigureAwait(false);
                var destinationFiles = await EnumerateFilesAsync(
                    destinationRoot, destinationRemote, plan.Errors, ct).ConfigureAwait(false);

                plan.TotalSourceFiles = sourceFiles.Count;

                foreach (var (relativePath, source) in sourceFiles)
                {
                    ct.ThrowIfCancellationRequested();

                    if (!destinationFiles.TryGetValue(relativePath, out var destination))
                    {
                        AddPair(
                            plan, relativePath,
                            source, CombineSyncPath(destinationRoot, relativePath, destinationRemote),
                            isReverse: false);
                        continue;
                    }

                    var decision = Compare(source, destination);
                    switch (decision)
                    {
                        case SyncDecision.Copy:
                            AddPair(
                                plan, relativePath,
                                source, CombineSyncPath(destinationRoot, relativePath, destinationRemote),
                                isReverse: false);
                            break;

                        case SyncDecision.Identical:
                            plan.IdenticalCount++;
                            break;

                        case SyncDecision.DestinationNewer:
                            if (twoWay)
                            {
                                AddPair(
                                    plan, relativePath,
                                    destination, CombineSyncPath(sourceRoot, relativePath, sourceRemote),
                                    isReverse: true);
                                plan.ReverseCount++;
                            }
                            else
                            {
                                plan.DestinationNewerCount++;
                            }
                            break;
                    }
                }

                if (twoWay)
                {
                    foreach (var (relativePath, destination) in destinationFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (sourceFiles.ContainsKey(relativePath)) continue;

                        AddPair(
                            plan, relativePath,
                            destination, CombineSyncPath(sourceRoot, relativePath, sourceRemote),
                            isReverse: true);
                        plan.ReverseCount++;
                    }
                }
                else if (collectDeletions)
                {
                    foreach (var (relativePath, destination) in destinationFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!sourceFiles.ContainsKey(relativePath))
                        {
                            plan.FilesToDelete.Add(new SyncDeleteEntry
                            {
                                Path = destination.FullPath,
                                RelativePath = relativePath,
                                Size = destination.Size
                            });
                        }
                    }
                }
            }
            finally
            {
                RemoteConnectionLock.ReleaseMany(gates);
            }

            return plan;
        }

        private static string CombineSyncPath(string root, string relativePath, bool remote)
        {
            string relative = remote
                ? relativePath
                : relativePath.Replace('/', Path.DirectorySeparatorChar);
            return FileOperationHelpers.CombinePath(root, relative, remote);
        }

        private static void AddPair(
            FolderSyncPlan plan,
            string relativePath,
            FileEntry source,
            string destinationPath,
            bool isReverse)
        {
            plan.FilesToCopy.Add(new SyncFilePair
            {
                SourcePath = source.FullPath,
                DestinationPath = destinationPath,
                RelativePath = relativePath,
                Size = source.Size,
                SourceModified = source.Modified,
                IsReverse = isReverse
            });
            plan.TotalBytes += Math.Max(0, source.Size);
        }

        private static SyncDecision Compare(FileEntry source, FileEntry destination)
        {
            bool sourceHasTime = source.Modified.HasValue && source.Modified.Value.Year >= 1601;
            bool destinationHasTime = destination.Modified.HasValue &&
                                      destination.Modified.Value.Year >= 1601;

            if (source.Size != destination.Size)
            {
                if (sourceHasTime && destinationHasTime &&
                    destination.Modified!.Value > source.Modified!.Value + TimestampTolerance)
                {
                    return SyncDecision.DestinationNewer;
                }

                return SyncDecision.Copy;
            }

            if (sourceHasTime && destinationHasTime)
            {
                var diff = source.Modified!.Value - destination.Modified!.Value;
                if (diff > TimestampTolerance)
                    return SyncDecision.Copy;
                if (-diff > TimestampTolerance)
                    return SyncDecision.DestinationNewer;
            }

            // 크기가 같고 수정 시각이 같거나 알 수 없으면 동일한 파일로 본다.
            return SyncDecision.Identical;
        }

        private async Task<Dictionary<string, FileEntry>> EnumerateFilesAsync(
            string root,
            bool isRemote,
            List<string> errors,
            CancellationToken ct)
        {
            var files = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);

            if (isRemote)
            {
                await EnumerateRemoteAsync(root, files, errors, ct).ConfigureAwait(false);
            }
            else
            {
                // 대량 로컬 폴더 스캔이 UI 스레드를 막지 않도록 백그라운드에서 수행한다.
                await Task.Run(() =>
                {
                    EnumerateLocal(root, files, errors, ct);
                    return files;
                }, ct).ConfigureAwait(false);
            }

            return files;
        }

        private static void EnumerateLocal(
            string root,
            Dictionary<string, FileEntry> files,
            List<string> errors,
            CancellationToken ct)
        {
            if (!Directory.Exists(root)) return;

            var stack = new Stack<(string Directory, string RelativePrefix, int Depth)>();
            stack.Push((root, "", 0));

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (directory, prefix, depth) = stack.Pop();
                if (depth > MaxDepth) continue;

                try
                {
                    foreach (var file in Directory.EnumerateFiles(directory))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (files.Count >= MaxFiles) return;

                        try
                        {
                            var info = new FileInfo(file);
                            string relative = prefix + info.Name;
                            files[relative] = new FileEntry(
                                file, info.Length, info.LastWriteTimeUtc);
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"{file}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{directory}: {ex.Message}");
                }

                try
                {
                    foreach (var child in Directory.EnumerateDirectories(directory))
                    {
                        ct.ThrowIfCancellationRequested();
                        stack.Push((child, prefix + Path.GetFileName(child) + "/", depth + 1));
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{directory}: {ex.Message}");
                }
            }
        }

        private async Task EnumerateRemoteAsync(
            string root,
            Dictionary<string, FileEntry> files,
            List<string> errors,
            CancellationToken ct)
        {
            var provider = _router.GetConnectionForPath(root);
            if (provider == null)
                throw new InvalidOperationException(LocalizationService.L("Error_ConnectionNotFound"));

            string uriPrefix = FileSystemRouter.GetUriPrefix(root);
            var stack = new Stack<(string RemotePath, string RelativePrefix, int Depth)>();
            stack.Push((FileSystemRouter.ExtractRemotePath(root), "", 0));

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (directory, prefix, depth) = stack.Pop();
                if (depth > MaxDepth) continue;

                IReadOnlyList<IFileSystemItem> items;
                try
                {
                    items = await provider.GetItemsAsync(directory, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors.Add($"{directory}: {ex.Message}");
                    continue;
                }

                foreach (var item in items)
                {
                    ct.ThrowIfCancellationRequested();

                    if (item is FolderItem)
                    {
                        stack.Push((item.Path, prefix + item.Name + "/", depth + 1));
                    }
                    else if (item is FileItem file)
                    {
                        if (files.Count >= MaxFiles) return;
                        files[prefix + file.Name] = new FileEntry(
                            uriPrefix + file.Path,
                            file.Size,
                            NormalizeRemoteTime(file.DateModified));
                    }
                }
            }
        }

        private enum SyncDecision
        {
            Copy,
            Identical,
            DestinationNewer
        }

        /// <summary>
        /// 로컬 파일의 UTC 시각과 비교할 수 있도록 원격 목록의 시각을 정규화한다.
        /// FTP 서버 시각(Unspecified)은 서버가 기록한 값을 그대로 UTC 필드로 취급한다.
        /// </summary>
        private static DateTime? NormalizeRemoteTime(DateTime value)
        {
            if (value == default || value.Year < 1601) return null;

            return value.Kind switch
            {
                DateTimeKind.Utc => value,
                DateTimeKind.Local => value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
            };
        }

        private sealed record FileEntry(string FullPath, long Size, DateTime? Modified);
    }
}
