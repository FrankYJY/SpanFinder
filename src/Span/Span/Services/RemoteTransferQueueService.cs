using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Span.Models;
using Span.Services.FileOperations;

namespace Span.Services
{
    /// <summary>
    /// 로컬↔원격 및 원격↔원격 파일 전송을 파일 단위로 큐에 넣고,
    /// 제한된 동시성으로 실행한다. 각 작업은 .spanpart 파일을 사용해
    /// 일시정지/실패/재시도/앱 재시작 후에도 이어받을 수 있다.
    /// </summary>
    public sealed partial class RemoteTransferQueueService
    {
        // 서로 다른 서버는 병렬로 전송할 수 있다. 같은 서버의 작업은
        // RemoteTransferEngine의 연결 단위 잠금으로 순차 실행된다.
        private const int DefaultMaxConcurrentTransfers = 2;
        private const int DefaultMaxAutoRetries = 2;

        private readonly FileSystemRouter _router;
        private readonly RemoteTransferEngine _engine;
        private readonly SettingsService _settings;
        private readonly object _sync = new();
        private readonly List<TransferJob> _pending = new();
        private readonly HashSet<string> _runningConnectionKeys =
            new(StringComparer.OrdinalIgnoreCase);

        private int _running;
        private int _nextJobId;
        private int _nextBatchId;

        /// <summary>UI에 표시되는 전체 작업 목록 (완료/실패 항목 포함).</summary>
        public Helpers.RangeObservableCollection<TransferJob> Jobs { get; } = new();

        /// <summary>
        /// 폴더 펼치기(스캔) 중인 배치 목록. 큐에 작업이 추가되기 전에도 UI에서
        /// 진행 상황을 보여주고 취소할 수 있다. 스캔이 끝나면 자동 제거된다.
        /// </summary>
        public Helpers.RangeObservableCollection<TransferScanProgress> ActiveScans { get; } = new();

        /// <summary>
        /// 앱 재시작 후 복원된 작업을 재개할 때, 저장된 자격 증명으로 원격 연결을
        /// 다시 맺는 훅. MainWindow가 설정한다.
        /// </summary>
        public Func<string, Task<bool>>? ConnectionRestorer { get; set; }

        /// <summary>
        /// 충돌이 발견될 때마다 사용자에게 물어보는 훅. null이면 안전하게 KeepBoth.
        /// ApplyToAll을 선택하면 이 배치의 남은 충돌에는 같은 선택을 적용한다.
        /// </summary>
        public Func<TransferConflictRequest, Task<TransferConflictDecision>>? ConflictPrompt { get; set; }

        /// <summary>
        /// 호출자가 완료 콜백을 지정하지 않은 배치(재시작 후 복원/재시도 등)가 끝났을 때
        /// 발생한다. UI 새로고침과 알림에 사용한다.
        /// </summary>
        public event Action<RemoteTransferBatch, OperationResult>? BatchCompleted;

        public RemoteTransferQueueService(FileSystemRouter router, SettingsService settings)
        {
            _router = router ?? throw new ArgumentNullException(nameof(router));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _engine = new RemoteTransferEngine(router);

            _settings.SettingChanged += OnSettingChanged;

            // 7일 넘은 로컬 부분 파일은 백그라운드에서 정리한다.
            _ = Task.Run(CleanupOldLocalParts);
        }

        private void OnSettingChanged(string key, object? value)
        {
            if (key == nameof(SettingsService.MaxConcurrentRemoteTransfers))
                StartQueuedJobs();
        }

        private int MaxConcurrentTransfers =>
            _settings?.MaxConcurrentRemoteTransfers ?? DefaultMaxConcurrentTransfers;

        private int MaxAutoRetries =>
            _settings?.MaxRemoteTransferAutoRetries ?? DefaultMaxAutoRetries;

        private static void CleanupOldLocalParts()
        {
            try
            {
                string root = RemoteTransferEngine.LocalTempRootPath;
                if (!Directory.Exists(root)) return;

                var cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (var file in Directory.EnumerateFiles(root))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                            File.Delete(file);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[TransferQueue] Local part cleanup failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 붙여넣기/드래그 한 번에 해당하는 작업 묶음을 큐에 넣는다.
        /// 폴더는 파일 단위 작업으로 펼쳐서 큐에 표시한다.
        /// 반환된 배치의 Completion은 모든 파일 작업이 끝났을 때 결과를 준다.
        /// </summary>
        public async Task<RemoteTransferBatch> EnqueueAsync(
            IReadOnlyList<string> sourcePaths,
            string destinationDirectory,
            bool isMove,
            ConflictResolution conflictResolution,
            bool applyToAll,
            string description,
            DispatcherQueue? dispatcherQueue,
            Action<RemoteTransferBatch, OperationResult>? onCompleted = null,
            CancellationToken ct = default)
        {
            if (sourcePaths == null) throw new ArgumentNullException(nameof(sourcePaths));
            if (string.IsNullOrWhiteSpace(destinationDirectory))
                throw new ArgumentException("Destination directory is required.", nameof(destinationDirectory));

            Initialize(dispatcherQueue);

            var batch = new RemoteTransferBatch
            {
                Id = Interlocked.Increment(ref _nextBatchId),
                Description = description,
                IsMove = isMove,
                SourcePaths = sourcePaths,
                DestinationDirectory = destinationDirectory,
                DispatcherQueue = dispatcherQueue,
                CompletionCallback = onCompleted
            };

            // 폴더 펼치기 진행률/취소용. 호출자 ct와 스캔 취소 버튼을 연결한다.
            using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var effectiveCt = scanCts.Token;
            var scan = new TransferScanProgress
            {
                BatchId = batch.Id,
                Description = description
            };
            scan.AttachCancellation(scanCts);
            AddScan(scan, dispatcherQueue);

            try
            {
                // 폴더 펼치기/충돌 확인도 같은 서버 연결을 사용하므로, 실행 중인
                // 전송 작업과 겹치지 않게 연결 잠금을 잡고 수행한다.
                var connectionPaths = new List<string>();
                foreach (var sourcePath in sourcePaths)
                {
                    if (FileSystemRouter.IsRemotePath(sourcePath))
                        connectionPaths.Add(sourcePath);
                }
                if (FileSystemRouter.IsRemotePath(destinationDirectory))
                    connectionPaths.Add(destinationDirectory);

                List<SemaphoreSlim>? gates = await RemoteConnectionLock.AcquireManyAsync(
                    connectionPaths, effectiveCt).ConfigureAwait(false);

                // 충돌 대화상자를 기다리는 동안 서버 연결 잠금을 쥐고 있으면
                // 다른 전송/Direct Edit이 막힌다. 질문 전에 잠금을 놓고, 응답 후 다시 잡는다.
                Func<TransferConflictRequest, Task<TransferConflictDecision>>? conflictPrompt =
                    ConflictPrompt == null
                        ? null
                        : async request =>
                        {
                            var held = gates;
                            if (held != null)
                            {
                                gates = null;
                                RemoteConnectionLock.ReleaseMany(held);
                            }

                            try
                            {
                                return await ConflictPrompt(request).ConfigureAwait(false);
                            }
                            finally
                            {
                                if (gates == null)
                                {
                                    gates = await RemoteConnectionLock
                                        .AcquireManyAsync(connectionPaths, effectiveCt)
                                        .ConfigureAwait(false);
                                }
                            }
                        };

                var tracker = new ScanTracker(
                    (files, folders, bytes, currentPath) =>
                        ReportScan(scan, dispatcherQueue, files, folders, bytes, currentPath));

                List<TransferJob> jobs;
                try
                {
                    jobs = await BuildJobsAsync(
                        batch, sourcePaths, destinationDirectory, isMove,
                        conflictResolution, applyToAll, dispatcherQueue, effectiveCt,
                        conflictPrompt, tracker).ConfigureAwait(false);
                }
                catch
                {
                    // 계획 도중 취소/실패하면 큐에 작업이 추가되지 않는다.
                    // 계획 중 미리 만들어 둔 빈 대상 폴더도 정리한다.
                    await CleanupNewlyCreatedDirectoriesAsync(batch).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    if (gates != null)
                        RemoteConnectionLock.ReleaseMany(gates);
                }

                tracker.Flush();
                effectiveCt.ThrowIfCancellationRequested();

                batch.Jobs = jobs;
                batch.RemainingJobs = jobs.Count;

                foreach (var job in jobs)
                {
                    job.Batch = batch;
                    job.DispatcherQueue = dispatcherQueue;
                }

                AddJobsToCollection(jobs, dispatcherQueue);

                // 충돌로 건너뛴 항목은 이미 완료 상태다.
                foreach (var job in jobs.Where(j => j.IsTerminal).ToList())
                    MarkBatchTerminal(job, job.Status, job.ErrorMessage);

                lock (_sync)
                {
                    _pending.AddRange(jobs.Where(j => j.Status == TransferStatus.Queued));
                }

                StartQueuedJobs();

                if (jobs.Count == 0)
                    _ = FinalizeBatchAsync(batch);

                return batch;
            }
            finally
            {
                scan.DetachCancellation();
                RemoveScan(scan, dispatcherQueue);
            }
        }

        /// <summary>
        /// 폴더 동기화가 계산한 파일 쌍을 그대로 큐에 넣는다. 파일별 상대 경로를
        /// 유지한 채 원본→대상으로 복사하며, 이미 확인된 차이는 다시 묻지 않는다.
        /// </summary>
        public RemoteTransferBatch EnqueueFilePairs(
            IReadOnlyList<SyncFilePair> files,
            string destinationDirectory,
            string description,
            DispatcherQueue? dispatcherQueue,
            Action<RemoteTransferBatch, OperationResult>? onCompleted = null)
        {
            if (files == null) throw new ArgumentNullException(nameof(files));
            Initialize(dispatcherQueue);

            var batch = new RemoteTransferBatch
            {
                Id = Interlocked.Increment(ref _nextBatchId),
                Description = description,
                IsMove = false,
                SourcePaths = files.Select(f => f.SourcePath).Distinct().ToList(),
                DestinationDirectory = destinationDirectory,
                DispatcherQueue = dispatcherQueue,
                CompletionCallback = onCompleted
            };

            var jobs = new List<TransferJob>(files.Count);
            foreach (var pair in files)
            {
                var direction = GetDirection(pair.SourcePath, pair.DestinationPath);
                long totalBytes = direction == TransferDirection.RemoteToRemote
                    ? Math.Max(pair.Size * 2, 2)
                    : Math.Max(pair.Size, 1);

                var job = new TransferJob
                {
                    Id = Interlocked.Increment(ref _nextJobId),
                    SourcePath = pair.SourcePath,
                    DestinationPath = pair.DestinationPath,
                    DisplayName = FileOperationHelpers.GetFileName(pair.SourcePath),
                    Direction = direction,
                    IsMove = false,
                    ConflictResolution = ConflictResolution.Replace,
                    TotalBytes = totalBytes,
                    DispatcherQueue = dispatcherQueue
                };

                batch.PlannedDestinations.Add(pair.DestinationPath);
                jobs.Add(job);
            }

            batch.Jobs = jobs;
            batch.RemainingJobs = jobs.Count;

            foreach (var job in jobs)
                job.Batch = batch;

            AddJobsToCollection(jobs, dispatcherQueue);

            lock (_sync)
            {
                _pending.AddRange(jobs);
            }

            MarkQueueDirty();
            StartQueuedJobs();

            if (jobs.Count == 0)
                _ = FinalizeBatchAsync(batch);

            return batch;
        }

        public void PauseJob(int jobId)
        {
            var job = FindJob(jobId);
            if (job == null) return;

            if (job.Status == TransferStatus.Queued)
            {
                SetJobStatus(job, TransferStatus.Paused);
                return;
            }

            if (job.Status == TransferStatus.Running)
            {
                job.PauseRequested = true;
                try { job.Cts?.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void ResumeJob(int jobId)
        {
            var job = FindJob(jobId);
            if (job == null) return;

            if (job.Status == TransferStatus.Paused)
                RequeueJob(job);
        }

        public void TogglePause(int jobId)
        {
            var job = FindJob(jobId);
            if (job == null) return;

            if (job.Status == TransferStatus.Paused)
                RequeueJob(job);
            else
                PauseJob(jobId);
        }

        public void CancelJob(int jobId)
        {
            var job = FindJob(jobId);
            if (job == null) return;

            if (job.Status == TransferStatus.Running)
            {
                job.CancelRequested = true;
                try { job.Cts?.Cancel(); } catch (ObjectDisposedException) { }
                return;
            }

            if (job.Status is TransferStatus.Queued or TransferStatus.Paused)
            {
                job.CancelRequested = true;
                SetJobStatus(job, TransferStatus.Cancelled);
                MarkBatchTerminal(job, TransferStatus.Cancelled, null);
            }
        }

        public void RetryJob(int jobId)
        {
            var job = FindJob(jobId);
            if (job == null) return;
            if (job.Status is TransferStatus.Failed or TransferStatus.Cancelled)
                RetryJobs(new[] { job }, job.Batch?.Description ?? job.DisplayName);
        }

        public void PauseAll()
        {
            foreach (var job in Jobs.ToList())
            {
                if (job.Status is TransferStatus.Running or TransferStatus.Queued)
                    PauseJob(job.Id);
            }
        }

        public void ResumeAll()
        {
            foreach (var job in Jobs.ToList())
            {
                if (job.Status == TransferStatus.Paused)
                    RequeueJob(job);
            }
        }

        public void RetryFailed()
        {
            var jobs = Jobs
                .Where(j => j.Status is TransferStatus.Failed or TransferStatus.Cancelled)
                .ToList();

            if (jobs.Count == 0) return;
            RetryJobs(jobs, LocalizationService.L("Transfer_RetryFailed"));
        }

        /// <summary>
        /// 실패/취소된 작업을 새 배치로 묶어 다시 큐에 넣는다. 배치가 이미
        /// 완료된 뒤에도 재시도 결과를 UI에 통지하기 위해 새 Completion을 만든다.
        /// </summary>
        private void RetryJobs(IReadOnlyList<TransferJob> jobs, string description)
        {
            if (jobs.Count == 0) return;

            var oldBatches = jobs
                .Select(j => j.Batch)
                .Where(b => b != null)
                .Distinct()
                .ToList();

            var batch = new RemoteTransferBatch
            {
                Id = Interlocked.Increment(ref _nextBatchId),
                Description = description,
                IsMove = jobs.Any(j => j.IsMove),
                SourcePaths = jobs[0].Batch?.SourcePaths
                    ?? jobs.Select(j => j.SourcePath).ToList(),
                DestinationDirectory = jobs[0].Batch?.DestinationDirectory ?? string.Empty,
                IsRetry = true,
                DispatcherQueue = jobs[0].DispatcherQueue,
                CompletionCallback = jobs[0].Batch?.CompletionCallback,
                Jobs = jobs,
                RemainingJobs = jobs.Count
            };

            foreach (var oldBatch in oldBatches)
                batch.SourceDirectories.AddRange(oldBatch!.SourceDirectories);

            foreach (var job in jobs)
            {
                job.Batch = batch;
                job.PauseRequested = false;
                job.CancelRequested = false;
                job.ErrorMessage = null;
                job.SpeedBytesPerSecond = 0;
                job.EstimatedTimeRemaining = TimeSpan.Zero;
                SetJobStatus(job, TransferStatus.Queued);
            }

            lock (_sync)
            {
                foreach (var job in jobs)
                {
                    if (!_pending.Contains(job))
                        _pending.Add(job);
                }
            }

            MarkQueueDirty();
            StartQueuedJobs();
        }

        /// <summary>완료/실패/취소된 항목을 목록에서 제거하고 부분 파일을 정리한다.</summary>
        public void ClearCompleted()
        {
            foreach (var job in Jobs.Where(j => j.IsTerminal).ToList())
            {
                Jobs.Remove(job);
                _ = CleanupJobArtifactsAsync(job);
            }

            MarkQueueDirty();
            RequestImmediatePersist();
        }

        private void RequeueJob(TransferJob job)
        {
            if (job.Status == TransferStatus.Running) return;

            job.PauseRequested = false;
            job.CancelRequested = false;
            job.ErrorMessage = null;
            job.SpeedBytesPerSecond = 0;
            job.EstimatedTimeRemaining = TimeSpan.Zero;
            SetJobStatus(job, TransferStatus.Queued);

            lock (_sync)
            {
                if (!_pending.Contains(job))
                    _pending.Add(job);
            }

            StartQueuedJobs();
        }

        private void StartQueuedJobs()
        {
            while (true)
            {
                TransferJob? next;
                lock (_sync)
                {
                    if (_running >= MaxConcurrentTransfers) return;

                    next = _pending.FirstOrDefault(j =>
                        j.Status == TransferStatus.Queued &&
                        !HasRunningConnectionConflict(j));
                    if (next == null)
                    {
                        // 같은 서버의 작업만 남았다면 잠금 대기를 감수하고 시작한다.
                        next = _pending.FirstOrDefault(j => j.Status == TransferStatus.Queued);
                    }

                    if (next == null)
                    {
                        _pending.Clear();
                        return;
                    }

                    _pending.Remove(next);
                    _running++;
                    foreach (var key in GetConnectionKeys(next))
                        _runningConnectionKeys.Add(key);
                }

                StartJob(next);
            }
        }

        private void StartJob(TransferJob job)
        {
            // 스케줄러가 큐에서 꺼낸 직후 사용자가 취소/일시정지한 경우 시작하지 않는다.
            if (job.CancelRequested || job.Status == TransferStatus.Cancelled)
            {
                ReleaseRunningSlot(job);
                SetJobStatus(job, TransferStatus.Cancelled);
                MarkBatchTerminal(job, TransferStatus.Cancelled, null);
                StartQueuedJobs();
                return;
            }

            if (job.PauseRequested || job.Status == TransferStatus.Paused)
            {
                ReleaseRunningSlot(job);
                SetJobStatus(job, TransferStatus.Paused);
                StartQueuedJobs();
                return;
            }

            if (job.IsTerminal)
            {
                ReleaseRunningSlot(job);
                MarkBatchTerminal(job, job.Status, job.ErrorMessage);
                StartQueuedJobs();
                return;
            }

            var cts = new CancellationTokenSource();
            job.Cts = cts;
            job.PauseRequested = false;
            job.CancelRequested = false;
            job.LastProgressUiAt = DateTime.UtcNow;
            job.LastReportedBytes = job.TransferredBytes;

            SetJobStatus(job, TransferStatus.Running);
            _ = Task.Run(() => RunJobAsync(job, cts));
        }

        private async Task RunJobAsync(TransferJob job, CancellationTokenSource cts)
        {
            TransferStatus status;
            string? error = null;

            try
            {
                int autoRetry = 0;
                while (true)
                {
                    try
                    {
                        await EnsureConnectionsAsync(job, cts.Token).ConfigureAwait(false);

                        if (job.Batch != null)
                            await PrepareBatchAsync(job.Batch).ConfigureAwait(false);

                        var progress = new Progress<long>(bytes => ReportProgress(job, bytes));
                        await _engine.ExecuteAsync(job, progress, cts.Token).ConfigureAwait(false);
                        status = TransferStatus.Completed;
                        break;
                    }
                    catch (OperationCanceledException ex)
                    {
                        (status, error) = ClassifyCancellation(job, ex);
                        break;
                    }
                    catch (Exception ex) when (
                        autoRetry < MaxAutoRetries &&
                        !job.CancelRequested && !job.PauseRequested &&
                        IsTransientTransferError(ex))
                    {
                        autoRetry++;
                        Helpers.DebugLogger.Log(
                            $"[TransferQueue] Auto-retry {autoRetry}/{MaxAutoRetries} " +
                            $"for {job.DisplayName}: {ex.Message}");
                        OnJobUi(job, () => job.ErrorMessage = ex.Message);
                        await Task.Delay(
                            autoRetry == 1 ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(5),
                            cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        status = TransferStatus.Failed;
                        error = ex.Message;
                        break;
                    }
                }
            }
            catch (OperationCanceledException ex)
            {
                // 재시도 대기 중 취소/일시정지된 경우.
                (status, error) = ClassifyCancellation(job, ex);
            }
            catch (Exception ex)
            {
                status = TransferStatus.Failed;
                error = ex.Message;
            }
            finally
            {
                try { cts.Dispose(); } catch { }
                job.Cts = null;
                ReleaseRunningSlot(job);
            }

            if (status == TransferStatus.Completed)
            {
                OnJobUi(job, () =>
                {
                    job.ErrorMessage = null;
                    job.SpeedBytesPerSecond = 0;
                    job.EstimatedTimeRemaining = TimeSpan.Zero;
                    if (job.TotalBytes < job.TransferredBytes)
                        job.TotalBytes = job.TransferredBytes;
                    else if (job.TotalBytes <= 0)
                        job.TotalBytes = Math.Max(job.TransferredBytes, 1);
                    job.TransferredBytes = job.TotalBytes;
                });
            }

            SetJobStatus(job, status, error);

            if (status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled)
                MarkBatchTerminal(job, status, error);

            StartQueuedJobs();
        }

        private async Task EnsureConnectionsAsync(TransferJob job, CancellationToken ct)
        {
            if (ConnectionRestorer == null) return;

            foreach (var path in new[] { job.SourcePath, job.DestinationPath })
            {
                ct.ThrowIfCancellationRequested();
                if (!FileSystemRouter.IsRemotePath(path)) continue;
                if (_router.GetConnectionForPath(path) != null) continue;

                bool connected = await ConnectionRestorer(path).ConfigureAwait(false);
                if (!connected || _router.GetConnectionForPath(path) == null)
                {
                    throw new InvalidOperationException(
                        LocalizationService.L("Error_ConnectionNotFound"));
                }
            }
        }

        /// <summary>
        /// 배치에서 "대체"하기로 한 기존 폴더/파일을 실제 전송 직전에 한 번만 지우고,
        /// 대상 폴더 구조를 다시 만든다. 여러 파일 작업이 동시에 시작되어도
        /// PreparationTask를 공유하므로 삭제는 한 번만 일어난다.
        /// </summary>
        private async Task PrepareBatchAsync(RemoteTransferBatch batch)
        {
            Task preparation;
            lock (batch.Sync)
            {
                batch.PreparationTask ??= PrepareBatchCoreAsync(batch);
                preparation = batch.PreparationTask;
            }

            try
            {
                await preparation.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                batch.PreparationError = ex;
                throw;
            }
        }

        private async Task PrepareBatchCoreAsync(RemoteTransferBatch batch)
        {
            if (batch.DeferredReplacePaths.Count == 0) return;

            var replacePaths = batch.DeferredReplacePaths
                .OrderByDescending(CountPathSeparators)
                .ToList();

            var remotePaths = replacePaths
                .Where(p => FileSystemRouter.IsRemotePath(p))
                .ToList();

            var gates = await RemoteConnectionLock.AcquireManyAsync(
                remotePaths, CancellationToken.None).ConfigureAwait(false);
            try
            {
                foreach (var path in replacePaths)
                {
                    try
                    {
                        if (FileSystemRouter.IsRemotePath(path))
                        {
                            var provider = _router.GetConnectionForPath(path)
                                ?? throw new InvalidOperationException(
                                    LocalizationService.L("Error_ConnectionNotFound"));
                            var remotePath = FileSystemRouter.ExtractRemotePath(path);
                            if (await provider.ExistsAsync(remotePath, CancellationToken.None)
                                    .ConfigureAwait(false))
                            {
                                await provider.DeleteAsync(
                                    remotePath, recursive: true, CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                        }
                        else if (Directory.Exists(path))
                        {
                            Directory.Delete(path, recursive: true);
                        }
                        else if (File.Exists(path))
                        {
                            File.Delete(path);
                        }
                    }
                    catch (Exception ex) when (
                        ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        // 다른 작업이나 사용자가 이미 지운 경우.
                    }
                }

                foreach (var directory in batch.PlannedDirectories
                             .OrderBy(CountPathSeparators))
                {
                    if (FileSystemRouter.IsRemotePath(directory))
                    {
                        var provider = _router.GetConnectionForPath(directory)
                            ?? throw new InvalidOperationException(
                                LocalizationService.L("Error_ConnectionNotFound"));
                        await EnsureRemoteDirectoryAsync(
                            provider,
                            FileSystemRouter.ExtractRemotePath(directory),
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        Directory.CreateDirectory(directory);
                    }
                }
            }
            finally
            {
                RemoteConnectionLock.ReleaseMany(gates);
            }
        }

        private static async Task EnsureRemoteDirectoryAsync(
            IFileSystemProvider provider,
            string remotePath,
            CancellationToken ct)
        {
            string trimmed = remotePath.TrimEnd('/');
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
                // 동시에 다른 작업이 만들었을 수 있다.
                if (!await provider.ExistsAsync(trimmed, ct).ConfigureAwait(false))
                    throw;
            }
        }

        private static int CountPathSeparators(string path)
            => path.Count(c => c is '/' or '\\');

        private void ReleaseRunningSlot(TransferJob job)
        {
            lock (_sync)
            {
                _running--;
                foreach (var key in GetConnectionKeys(job))
                    _runningConnectionKeys.Remove(key);
            }
        }

        private static (TransferStatus status, string? error) ClassifyCancellation(
            TransferJob job,
            OperationCanceledException ex)
        {
            if (job.CancelRequested)
                return (TransferStatus.Cancelled, null);
            if (job.PauseRequested)
                return (TransferStatus.Paused, null);

            // 사용자 취소/일시정지가 아닌 네트워크 타임아웃 등은 실패로 분류한다.
            return (TransferStatus.Failed, ex.Message);
        }

        /// <summary>
        /// 일시적인 네트워크 오류만 자동 재시도한다. 권한/경로/디스크 오류는
        /// 재시도해도 결과가 같으므로 즉시 실패로 남긴다.
        /// </summary>
        private static bool IsTransientTransferError(Exception ex)
        {
            for (Exception? current = ex; current != null; current = current.InnerException)
            {
                if (current is TimeoutException or System.Net.Sockets.SocketException)
                    return true;

                if (current is Renci.SshNet.Common.SshConnectionException or
                    Renci.SshNet.Common.SshOperationTimeoutException)
                {
                    return true;
                }

                if (current is IOException and not FileNotFoundException
                    and not DirectoryNotFoundException and not DriveNotFoundException)
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasRunningConnectionConflict(TransferJob job)
        {
            foreach (var key in GetConnectionKeys(job))
            {
                if (_runningConnectionKeys.Contains(key))
                    return true;
            }
            return false;
        }

        private static IEnumerable<string> GetConnectionKeys(TransferJob job)
        {
            if (FileSystemRouter.IsRemotePath(job.SourcePath))
                yield return RemoteConnectionLock.GetConnectionKey(job.SourcePath);
            if (FileSystemRouter.IsRemotePath(job.DestinationPath))
                yield return RemoteConnectionLock.GetConnectionKey(job.DestinationPath);
        }

        private void MarkBatchTerminal(TransferJob job, TransferStatus status, string? error)
        {
            var batch = job.Batch;
            if (batch == null) return;

            bool isLast = false;
            lock (batch.Sync)
            {
                if (!batch.MarkedJobs.Add(job.Id)) return;

                if (status == TransferStatus.Completed)
                {
                    if (!job.WasSkipped)
                        batch.AffectedPaths.Add(job.DestinationPath);
                }
                else if (status == TransferStatus.Failed)
                {
                    batch.FailedCount++;
                    if (!string.IsNullOrEmpty(error))
                        batch.Errors.Add(error);
                }
                else if (status == TransferStatus.Cancelled)
                {
                    batch.CancelledCount++;
                    batch.WasCancelled = true;
                }

                batch.RemainingJobs--;
                isLast = batch.RemainingJobs <= 0;
            }

            if (isLast)
                _ = FinalizeBatchAsync(batch);
        }

        private async Task FinalizeBatchAsync(RemoteTransferBatch batch)
        {
            if (batch.CompletionSource.Task.IsCompleted) return;

            // 이동: 모든 파일이 성공했고 건너뛴 항목이 없을 때만 빈 소스 폴더를 정리한다.
            if (batch.IsMove && batch.FailedCount == 0 && batch.CancelledCount == 0 && !batch.AnySkipped)
            {
                foreach (var directory in batch.SourceDirectories)
                {
                    try
                    {
                        if (FileSystemRouter.IsRemotePath(directory))
                        {
                            var gate = await RemoteConnectionLock.AcquireAsync(
                                directory, CancellationToken.None).ConfigureAwait(false);
                            try
                            {
                                var provider = GetProvider(directory);
                                await DeleteEmptyRemoteDirectoryTreeAsync(
                                    provider,
                                    FileSystemRouter.ExtractRemotePath(directory),
                                    CancellationToken.None).ConfigureAwait(false);
                            }
                            finally
                            {
                                RemoteConnectionLock.Release(gate);
                            }
                        }
                        else
                        {
                            DeleteEmptyLocalDirectoryTree(directory);
                        }
                    }
                    catch (Exception ex)
                    {
                        Helpers.DebugLogger.Log($"[TransferQueue] Source cleanup failed ({directory}): {ex.Message}");
                    }
                }
            }

            bool success = batch.FailedCount == 0 && batch.CancelledCount == 0;
            var result = new OperationResult
            {
                Success = success,
                ErrorMessage = success
                    ? null
                    : batch.Errors.FirstOrDefault() ?? LocalizationService.L("Transfer_SomeFailed"),
                AffectedPaths = batch.AffectedPaths.ToList()
            };

            batch.Result = result;
            if (!batch.CompletionSource.TrySetResult(result))
                return;

            if (batch.CompletionCallback != null)
            {
                try
                {
                    batch.CompletionCallback(batch, result);
                }
                catch (Exception ex)
                {
                    Helpers.DebugLogger.Log($"[TransferQueue] Completion callback failed: {ex.Message}");
                }
            }
            else
            {
                try
                {
                    BatchCompleted?.Invoke(batch, result);
                }
                catch (Exception ex)
                {
                    Helpers.DebugLogger.Log($"[TransferQueue] BatchCompleted handler failed: {ex.Message}");
                }
            }
        }

        private async Task<bool> DeleteEmptyRemoteDirectoryTreeAsync(
            IFileSystemProvider provider,
            string remotePath,
            CancellationToken ct)
        {
            var items = await provider.GetItemsAsync(remotePath, ct).ConfigureAwait(false);
            foreach (var folder in items.OfType<FolderItem>())
                await DeleteEmptyRemoteDirectoryTreeAsync(provider, folder.Path, ct).ConfigureAwait(false);

            items = await provider.GetItemsAsync(remotePath, ct).ConfigureAwait(false);
            if (items.Count == 0)
            {
                await provider.DeleteAsync(remotePath, recursive: false, ct).ConfigureAwait(false);
                return true;
            }

            return false;
        }

        private static bool DeleteEmptyLocalDirectoryTree(string directory)
        {
            foreach (var child in Directory.EnumerateDirectories(directory))
                DeleteEmptyLocalDirectoryTree(child);

            if (Directory.GetFileSystemEntries(directory).Length == 0)
            {
                Directory.Delete(directory);
                return true;
            }

            return false;
        }

        private async Task<List<TransferJob>> BuildJobsAsync(
            RemoteTransferBatch batch,
            IReadOnlyList<string> sourcePaths,
            string destinationDirectory,
            bool isMove,
            ConflictResolution conflictResolution,
            bool applyToAll,
            DispatcherQueue? dispatcherQueue,
            CancellationToken ct,
            Func<TransferConflictRequest, Task<TransferConflictDecision>>? conflictPrompt = null,
            ScanTracker? tracker = null)
        {
            var jobs = new List<TransferJob>();
            var conflictState = new ConflictState { Prompt = conflictPrompt, Tracker = tracker };

            foreach (var sourcePath in sourcePaths)
            {
                ct.ThrowIfCancellationRequested();

                if (FileSystemRouter.IsRemotePath(sourcePath))
                {
                    var provider = GetProvider(sourcePath);
                    var remotePath = FileSystemRouter.ExtractRemotePath(sourcePath);

                    if (await provider.IsDirectoryAsync(remotePath, ct).ConfigureAwait(false))
                    {
                        if (IsDestinationInsideSourceDirectory(sourcePath, destinationDirectory))
                            throw new InvalidOperationException(LocalizationService.L("CannotCopyToSelf"));

                        batch.SourceDirectories.Add(sourcePath);
                        await AddRemoteDirectoryAsync(
                            batch, jobs, conflictState, provider, sourcePath, remotePath,
                            destinationDirectory, isMove, conflictResolution, applyToAll,
                            dispatcherQueue, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        long size = await TryGetRemoteSizeAsync(provider, remotePath, ct).ConfigureAwait(false) ?? 0;
                        var destination = FileOperationHelpers.CombinePath(
                            destinationDirectory,
                            FileOperationHelpers.GetFileName(sourcePath),
                            FileSystemRouter.IsRemotePath(destinationDirectory));
                        await AddFileJobAsync(
                            batch, jobs, conflictState, sourcePath, size, destination, isMove,
                            conflictResolution, applyToAll, dispatcherQueue, ct).ConfigureAwait(false);
                    }
                }
                else if (Directory.Exists(sourcePath))
                {
                    if (IsDestinationInsideSourceDirectory(sourcePath, destinationDirectory))
                        throw new InvalidOperationException(LocalizationService.L("CannotCopyToSelf"));

                    batch.SourceDirectories.Add(sourcePath);
                    await AddLocalDirectoryAsync(
                        batch, jobs, conflictState, sourcePath, destinationDirectory, isMove,
                        conflictResolution, applyToAll, dispatcherQueue, ct).ConfigureAwait(false);
                }
                else if (File.Exists(sourcePath))
                {
                    var destination = FileOperationHelpers.CombinePath(
                        destinationDirectory,
                        Path.GetFileName(sourcePath),
                        FileSystemRouter.IsRemotePath(destinationDirectory));
                    await AddFileJobAsync(
                        batch, jobs, conflictState, sourcePath, new FileInfo(sourcePath).Length,
                        destination, isMove, conflictResolution, applyToAll, dispatcherQueue, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    throw new FileNotFoundException("Transfer source not found.", sourcePath);
                }
            }

            return jobs;
        }

        private async Task AddRemoteDirectoryAsync(
            RemoteTransferBatch batch,
            List<TransferJob> jobs,
            ConflictState conflictState,
            IFileSystemProvider sourceProvider,
            string sourceDirUri,
            string sourceRemoteDir,
            string destinationParentDir,
            bool isMove,
            ConflictResolution conflictResolution,
            bool applyToAll,
            DispatcherQueue? dispatcherQueue,
            CancellationToken ct)
        {
            bool destIsRemote = FileSystemRouter.IsRemotePath(destinationParentDir);
            string displayName = FileOperationHelpers.GetFileName(sourceDirUri);
            conflictState.Tracker?.AddFolder(sourceDirUri);
            string destinationDir = FileOperationHelpers.CombinePath(
                destinationParentDir, displayName, destIsRemote);

            var (resolvedDestination, childConflictResolution) =
                await ResolveDestinationDirectoryAsync(
                    batch, conflictState, sourceDirUri, destinationDir, destIsRemote,
                    conflictResolution, applyToAll, ct).ConfigureAwait(false);

            if (resolvedDestination == null)
            {
                jobs.Add(CreateSkippedJob(
                    sourceDirUri, destinationDir, displayName, isMove, ConflictResolution.Skip));
                batch.AnySkipped = true;
                return;
            }

            var items = await sourceProvider.GetItemsAsync(sourceRemoteDir, ct).ConfigureAwait(false);
            string uriPrefix = FileSystemRouter.GetUriPrefix(sourceDirUri);

            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();

                string childSourceUri = uriPrefix + item.Path;
                if (item is FolderItem)
                {
                    await AddRemoteDirectoryAsync(
                        batch, jobs, conflictState, sourceProvider, childSourceUri, item.Path,
                        resolvedDestination, isMove, childConflictResolution, applyToAll,
                        dispatcherQueue, ct).ConfigureAwait(false);
                }
                else if (item is FileItem file)
                {
                    string childDestination = FileOperationHelpers.CombinePath(
                        resolvedDestination, item.Name, destIsRemote);
                    await AddFileJobAsync(
                        batch, jobs, conflictState, childSourceUri, file.Size, childDestination,
                        isMove, childConflictResolution, applyToAll, dispatcherQueue, ct)
                        .ConfigureAwait(false);
                }
            }
        }

        private async Task AddLocalDirectoryAsync(
            RemoteTransferBatch batch,
            List<TransferJob> jobs,
            ConflictState conflictState,
            string sourceDir,
            string destinationParentDir,
            bool isMove,
            ConflictResolution conflictResolution,
            bool applyToAll,
            DispatcherQueue? dispatcherQueue,
            CancellationToken ct)
        {
            bool destIsRemote = FileSystemRouter.IsRemotePath(destinationParentDir);
            string displayName = Path.GetFileName(sourceDir.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(displayName)) displayName = sourceDir;
            conflictState.Tracker?.AddFolder(sourceDir);

            string destinationDir = destIsRemote
                ? FileOperationHelpers.CombinePath(destinationParentDir, displayName, true)
                : Path.Combine(destinationParentDir, displayName);

            var (resolvedDestination, childConflictResolution) =
                await ResolveDestinationDirectoryAsync(
                    batch, conflictState, sourceDir, destinationDir, destIsRemote,
                    conflictResolution, applyToAll, ct).ConfigureAwait(false);

            if (resolvedDestination == null)
            {
                jobs.Add(CreateSkippedJob(
                    sourceDir, destinationDir, displayName, isMove, ConflictResolution.Skip));
                batch.AnySkipped = true;
                return;
            }

            foreach (var file in Directory.EnumerateFiles(sourceDir))
            {
                ct.ThrowIfCancellationRequested();
                string destination = destIsRemote
                    ? FileOperationHelpers.CombinePath(resolvedDestination, Path.GetFileName(file), true)
                    : Path.Combine(resolvedDestination, Path.GetFileName(file));
                await AddFileJobAsync(
                    batch, jobs, conflictState, file, new FileInfo(file).Length, destination,
                    isMove, childConflictResolution, applyToAll, dispatcherQueue, ct)
                    .ConfigureAwait(false);
            }

            foreach (var directory in Directory.EnumerateDirectories(sourceDir))
            {
                ct.ThrowIfCancellationRequested();
                await AddLocalDirectoryAsync(
                    batch, jobs, conflictState, directory, resolvedDestination, isMove,
                    childConflictResolution, applyToAll, dispatcherQueue, ct).ConfigureAwait(false);
            }
        }

        private async Task AddFileJobAsync(
            RemoteTransferBatch batch,
            List<TransferJob> jobs,
            ConflictState conflictState,
            string sourcePath,
            long size,
            string destinationPath,
            bool isMove,
            ConflictResolution conflictResolution,
            bool applyToAll,
            DispatcherQueue? dispatcherQueue,
            CancellationToken ct)
        {
            // FTP LIST가 크기를 0으로 주는 서버가 있어, 크기가 없으면 SIZE/속성으로 보강한다.
            if (size <= 0 && FileSystemRouter.IsRemotePath(sourcePath))
            {
                try
                {
                    var sourceProvider = GetProvider(sourcePath);
                    size = await TryGetRemoteSizeAsync(
                        sourceProvider,
                        FileSystemRouter.ExtractRemotePath(sourcePath),
                        ct).ConfigureAwait(false) ?? 0;
                }
                catch { /* 크기 미상 → 엔진이 전송 중 실제 크기를 사용한다 */ }
            }

            conflictState.Tracker?.AddFile(sourcePath, size);

            bool destIsRemote = FileSystemRouter.IsRemotePath(destinationPath);
            bool exists;
            bool destIsDirectory = false;

            if (destIsRemote)
            {
                var destinationProvider = GetProvider(destinationPath);
                var remoteDestination = FileSystemRouter.ExtractRemotePath(destinationPath);
                exists = await destinationProvider.ExistsAsync(remoteDestination, ct).ConfigureAwait(false);
                if (exists)
                {
                    destIsDirectory = await destinationProvider
                        .IsDirectoryAsync(remoteDestination, ct).ConfigureAwait(false);
                }
            }
            else
            {
                exists = File.Exists(destinationPath) || Directory.Exists(destinationPath);
                destIsDirectory = Directory.Exists(destinationPath);
            }

            string finalDestination = destinationPath;

            if (exists)
            {
                var resolution = await ResolveFileConflictAsync(
                    conflictState, conflictResolution, applyToAll,
                    sourcePath, destinationPath, size, sourceIsDirectory: false,
                    destinationIsDirectory: destIsDirectory, ct)
                    .ConfigureAwait(false);

                if (resolution == ConflictResolution.Skip)
                {
                    jobs.Add(CreateSkippedJob(
                        sourcePath, destinationPath, FileOperationHelpers.GetFileName(sourcePath),
                        isMove, ConflictResolution.Skip));
                    batch.AnySkipped = true;
                    return;
                }

                if (destIsDirectory)
                {
                    if (resolution == ConflictResolution.Replace)
                    {
                        // 기존 폴더를 파일로 대체해야 한다. 삭제는 실제 전송 직전에
                        // 수행해 큐 등록만으로 데이터가 사라지지 않게 한다.
                        batch.DeferredReplacePaths.Add(destinationPath);
                    }
                    else
                    {
                        finalDestination = await GetUniqueDestinationAsync(
                            destinationPath, destIsRemote, ct).ConfigureAwait(false);
                    }
                }
                else if (resolution == ConflictResolution.KeepBoth)
                {
                    finalDestination = await GetUniqueDestinationAsync(
                        destinationPath, destIsRemote, ct).ConfigureAwait(false);
                }
            }

            // 같은 배치 안에서 서로 다른 소스가 같은 대상 이름을 노리는 경우
            // (예: 서로 다른 폴더의 동명 파일) 먼저 예약된 쪽을 덮어쓰지 않도록 이름을 분리한다.
            while (batch.PlannedDestinations.Contains(finalDestination))
            {
                finalDestination = await GetUniqueDestinationAsync(
                    finalDestination, destIsRemote, ct).ConfigureAwait(false);
            }
            batch.PlannedDestinations.Add(finalDestination);

            var direction = GetDirection(sourcePath, finalDestination);
            long totalBytes = direction == TransferDirection.RemoteToRemote
                ? Math.Max(size * 2, 2)
                : Math.Max(size, 1);

            jobs.Add(new TransferJob
            {
                Id = Interlocked.Increment(ref _nextJobId),
                SourcePath = sourcePath,
                DestinationPath = finalDestination,
                DisplayName = FileOperationHelpers.GetFileName(sourcePath),
                Direction = direction,
                IsMove = isMove,
                ConflictResolution = conflictState.ForcedResolution ?? conflictResolution,
                TotalBytes = totalBytes,
                DispatcherQueue = dispatcherQueue
            });
        }

        private async Task<ConflictResolution> ResolveFileConflictAsync(
            ConflictState state,
            ConflictResolution requested,
            bool applyToAll,
            string sourcePath,
            string destinationPath,
            long sourceSize,
            bool sourceIsDirectory,
            bool destinationIsDirectory,
            CancellationToken ct)
        {
            if (state.ForcedResolution.HasValue)
                return state.ForcedResolution.Value;

            if (requested != ConflictResolution.Prompt)
                return requested;

            var prompt = state.Prompt ?? ConflictPrompt;
            if (prompt == null)
                return ConflictResolution.KeepBoth;

            var request = new TransferConflictRequest
            {
                SourcePath = sourcePath,
                DestinationPath = destinationPath,
                DisplayName = FileOperationHelpers.GetFileName(sourcePath),
                SourceIsDirectory = sourceIsDirectory,
                SourceSize = !sourceIsDirectory && sourceSize > 0 ? sourceSize : -1,
                DestinationIsDirectory = destinationIsDirectory,
                SourceModified = TryGetLocalWriteTime(sourcePath),
                DestinationModified = TryGetLocalWriteTime(destinationPath)
            };

            await FillRemoteConflictMetadataAsync(request, ct).ConfigureAwait(false);

            var decision = await prompt(request).ConfigureAwait(false);
            if (decision.Cancel)
                throw new OperationCanceledException("Conflict resolution cancelled.");

            if (decision.ApplyToAll)
                state.ForcedResolution = decision.Resolution;

            return decision.Resolution is ConflictResolution.Skip
                or ConflictResolution.Replace
                or ConflictResolution.KeepBoth
                    ? decision.Resolution
                    : ConflictResolution.KeepBoth;
        }

        private static DateTime? TryGetLocalWriteTime(string path)
        {
            if (FileSystemRouter.IsRemotePath(path)) return null;
            try
            {
                return File.Exists(path) || Directory.Exists(path)
                    ? File.GetLastWriteTimeUtc(path)
                    : null;
            }
            catch
            {
                return null;
            }
        }

        private async Task FillRemoteConflictMetadataAsync(
            TransferConflictRequest request,
            CancellationToken ct)
        {
            try
            {
                if (FileSystemRouter.IsRemotePath(request.SourcePath))
                {
                    var provider = GetProvider(request.SourcePath);
                    if (provider is IResumableFileTransferProvider resumable)
                    {
                        var remotePath = FileSystemRouter.ExtractRemotePath(request.SourcePath);
                        if (request.SourceSize <= 0)
                        {
                            long size = await resumable.GetFileSizeAsync(remotePath, ct)
                                .ConfigureAwait(false);
                            if (size >= 0)
                                request.SourceSize = size;
                        }

                        request.SourceModified ??=
                            await resumable.GetLastWriteTimeAsync(remotePath, ct)
                                .ConfigureAwait(false);
                    }
                }

                if (FileSystemRouter.IsRemotePath(request.DestinationPath))
                {
                    var provider = GetProvider(request.DestinationPath);
                    if (provider is IResumableFileTransferProvider resumable)
                    {
                        var remotePath = FileSystemRouter.ExtractRemotePath(request.DestinationPath);
                        if (request.DestinationSize < 0 && !request.DestinationIsDirectory)
                        {
                            long size = await resumable.GetFileSizeAsync(remotePath, ct)
                                .ConfigureAwait(false);
                            if (size >= 0)
                                request.DestinationSize = size;
                        }

                        request.DestinationModified ??=
                            await resumable.GetLastWriteTimeAsync(remotePath, ct)
                                .ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // 메타데이터 보강 실패는 충돌 해결을 막지 않는다.
            }
        }

        /// <summary>한 배치 안에서 "모든 충돌에 적용" 선택을 기억한다.</summary>
        private sealed class ConflictState
        {
            public ConflictResolution? ForcedResolution { get; set; }
            public Func<TransferConflictRequest, Task<TransferConflictDecision>>? Prompt { get; init; }
            public ScanTracker? Tracker { get; init; }
        }

        /// <summary>
        /// 폴더 재귀 열거 중 파일/폴더/용량을 세고 UI 스레드 부하를 줄이기 위해
        /// 100ms 간격으로 진행률을 보고한다.
        /// </summary>
        private sealed class ScanTracker
        {
            private readonly Action<int, int, long, string> _report;
            private int _files;
            private int _folders;
            private long _bytes;
            private string _lastPath = string.Empty;
            private DateTime _lastReportUtc = DateTime.MinValue;

            public ScanTracker(Action<int, int, long, string> report)
            {
                _report = report;
            }

            public void AddFile(string path, long size)
            {
                _files++;
                if (size > 0 && _bytes <= long.MaxValue - size)
                    _bytes += size;
                Report(path, force: false);
            }

            public void AddFolder(string path)
            {
                _folders++;
                Report(path, force: false);
            }

            public void Flush() => Report(_lastPath, force: true);

            private void Report(string path, bool force)
            {
                _lastPath = path;
                var now = DateTime.UtcNow;
                if (!force && (now - _lastReportUtc).TotalMilliseconds < 100)
                    return;

                _lastReportUtc = now;
                _report(_files, _folders, _bytes, path);
            }
        }

        private TransferJob CreateSkippedJob(
            string sourcePath,
            string destinationPath,
            string displayName,
            bool isMove,
            ConflictResolution conflictResolution)
        {
            return new TransferJob
            {
                Id = Interlocked.Increment(ref _nextJobId),
                SourcePath = sourcePath,
                DestinationPath = destinationPath,
                DisplayName = displayName,
                Direction = GetDirection(sourcePath, destinationPath),
                IsMove = isMove,
                ConflictResolution = conflictResolution,
                WasSkipped = true,
                Status = TransferStatus.Completed,
                TotalBytes = 0,
                TransferredBytes = 0
            };
        }

        private async Task<(string? path, ConflictResolution resolution)> ResolveDestinationDirectoryAsync(
            RemoteTransferBatch batch,
            ConflictState conflictState,
            string sourceDir,
            string destinationDir,
            bool destIsRemote,
            ConflictResolution conflictResolution,
            bool applyToAll,
            CancellationToken ct)
        {
            if (destIsRemote)
            {
                var provider = GetProvider(destinationDir);
                var remoteDir = FileSystemRouter.ExtractRemotePath(destinationDir);

                if (await provider.ExistsAsync(remoteDir, ct).ConfigureAwait(false))
                {
                    var resolution = await ResolveFileConflictAsync(
                        conflictState, conflictResolution, applyToAll,
                        sourceDir, destinationDir, -1, sourceIsDirectory: true,
                        destinationIsDirectory: true, ct).ConfigureAwait(false);

                    if (resolution == ConflictResolution.Skip)
                        return (null, resolution);

                    if (resolution == ConflictResolution.Replace)
                    {
                        // 삭제는 실제 전송 직전(PrepareBatchAsync)으로 미룬다.
                        batch.DeferredReplacePaths.Add(destinationDir);
                        batch.PlannedDirectories.Add(destinationDir);
                        return (destinationDir, resolution);
                    }

                    var uniqueDir = await GetUniqueRemoteDirectoryAsync(destinationDir, provider, ct)
                        .ConfigureAwait(false);
                    await provider.CreateDirectoryAsync(
                        FileSystemRouter.ExtractRemotePath(uniqueDir), ct).ConfigureAwait(false);
                    batch.PlannedDirectories.Add(uniqueDir);
                    batch.NewlyCreatedDirectories.Add(uniqueDir);
                    return (uniqueDir, resolution);
                }

                await provider.CreateDirectoryAsync(remoteDir, ct).ConfigureAwait(false);
                batch.PlannedDirectories.Add(destinationDir);
                batch.NewlyCreatedDirectories.Add(destinationDir);
                return (destinationDir, conflictResolution);
            }

            if (File.Exists(destinationDir) || Directory.Exists(destinationDir))
            {
                var resolution = await ResolveFileConflictAsync(
                    conflictState, conflictResolution, applyToAll,
                    sourceDir, destinationDir, -1, sourceIsDirectory: true,
                    destinationIsDirectory: Directory.Exists(destinationDir), ct)
                    .ConfigureAwait(false);

                if (resolution == ConflictResolution.Skip)
                    return (null, resolution);

                if (resolution == ConflictResolution.Replace)
                {
                    // 삭제는 실제 전송 직전으로 미룬다. 기존 폴더에 병합된 뒤
                    // 대상 폴더 구조를 다시 만들 수 있도록 계획에 남긴다.
                    batch.DeferredReplacePaths.Add(destinationDir);
                    batch.PlannedDirectories.Add(destinationDir);
                    return (destinationDir, resolution);
                }

                destinationDir = FileOperationHelpers.GetUniqueFileName(destinationDir);
                Directory.CreateDirectory(destinationDir);
                batch.PlannedDirectories.Add(destinationDir);
                batch.NewlyCreatedDirectories.Add(destinationDir);
                return (destinationDir, resolution);
            }

            Directory.CreateDirectory(destinationDir);
            batch.PlannedDirectories.Add(destinationDir);
            batch.NewlyCreatedDirectories.Add(destinationDir);
            return (destinationDir, conflictResolution);
        }

        /// <summary>
        /// 계획 수립 중 새로 만든 빈 대상 폴더를 역순(깊은 경로 먼저)으로 제거한다.
        /// 내용이 생겼거나 삭제에 실패한 폴더는 건드리지 않는다.
        /// </summary>
        private async Task CleanupNewlyCreatedDirectoriesAsync(RemoteTransferBatch batch)
        {
            foreach (var directory in batch.NewlyCreatedDirectories
                         .OrderByDescending(CountPathSeparators))
            {
                try
                {
                    if (FileSystemRouter.IsRemotePath(directory))
                    {
                        var provider = _router.GetConnectionForPath(directory);
                        if (provider == null) continue;
                        var remoteDir = FileSystemRouter.ExtractRemotePath(directory);
                        if (await provider.ExistsAsync(remoteDir, CancellationToken.None)
                                .ConfigureAwait(false))
                        {
                            // recursive:false — 비어 있지 않으면 서버가 거부하므로 데이터는 안전하다.
                            await provider.DeleteAsync(remoteDir, recursive: false, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                    else if (Directory.Exists(directory) &&
                             Directory.GetFileSystemEntries(directory).Length == 0)
                    {
                        Directory.Delete(directory, recursive: false);
                    }
                }
                catch (Exception ex)
                {
                    Helpers.DebugLogger.Log(
                        $"[TransferQueue] Scan cleanup skipped '{directory}': {ex.Message}");
                }
            }
        }

        private async Task<string> GetUniqueDestinationAsync(
            string destinationPath,
            bool destIsRemote,
            CancellationToken ct)
        {
            if (!destIsRemote)
                return FileOperationHelpers.GetUniqueFileName(destinationPath);

            var provider = GetProvider(destinationPath);
            int slash = destinationPath.LastIndexOf('/');
            if (slash <= 0)
                throw new IOException($"Invalid remote destination: {destinationPath}");

            string parent = destinationPath[..slash];
            string fileName = FileOperationHelpers.GetFileName(destinationPath);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);

            for (int i = 1; i < 10_000; i++)
            {
                string candidate = parent + "/" + $"{stem} ({i}){extension}";
                if (!await provider.ExistsAsync(
                        FileSystemRouter.ExtractRemotePath(candidate), ct).ConfigureAwait(false))
                {
                    return candidate;
                }
            }

            throw new IOException("Could not generate a unique remote file name.");
        }

        private async Task<string> GetUniqueRemoteDirectoryAsync(
            string destinationDir,
            IFileSystemProvider provider,
            CancellationToken ct)
        {
            string trimmed = destinationDir.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            if (slash <= 0)
                throw new IOException($"Invalid remote directory: {destinationDir}");

            string parent = trimmed[..slash];
            string name = FileOperationHelpers.GetFileName(trimmed);

            for (int i = 1; i < 10_000; i++)
            {
                string candidate = parent + "/" + $"{name} ({i})";
                if (!await provider.ExistsAsync(
                        FileSystemRouter.ExtractRemotePath(candidate), ct).ConfigureAwait(false))
                {
                    return candidate;
                }
            }

            throw new IOException("Could not generate a unique remote folder name.");
        }

        private async Task CleanupJobArtifactsAsync(TransferJob job)
        {
            string localPart = RemoteTransferEngine.GetLocalPartPath(job);

            if (job.Direction is TransferDirection.Upload or TransferDirection.RemoteToRemote)
            {
                SemaphoreSlim? gate = null;
                try
                {
                    string remoteFinal = FileSystemRouter.ExtractRemotePath(job.DestinationPath);
                    string? remotePart = null;

                    if (job.Direction == TransferDirection.Upload && File.Exists(job.SourcePath))
                    {
                        remotePart = RemoteTransferEngine.GetRemotePartPath(remoteFinal, job.SourcePath);
                    }
                    else if (job.Direction == TransferDirection.RemoteToRemote && File.Exists(localPart))
                    {
                        // 로컬 부분 파일의 크기/수정 시각으로 원격 임시 이름을 계산한다.
                        remotePart = RemoteTransferEngine.GetRemotePartPath(remoteFinal, localPart);
                    }

                    gate = await RemoteConnectionLock.AcquireAsync(
                        job.DestinationPath, CancellationToken.None).ConfigureAwait(false);
                    var provider = GetProvider(job.DestinationPath);

                    if (remotePart != null &&
                        await provider.ExistsAsync(remotePart, CancellationToken.None)
                            .ConfigureAwait(false))
                    {
                        await provider.DeleteAsync(
                            remotePart, recursive: false, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    else if (remotePart == null)
                    {
                        // 재시작 등으로 로컬 부분 파일이 사라진 경우에도 남은 임시 파일을 지운다.
                        await DeleteRemoteSpanPartsForAsync(
                            provider, remoteFinal, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Helpers.DebugLogger.Log(
                        $"[TransferQueue] Remote part cleanup failed: {ex.Message}");
                }
                finally
                {
                    if (gate != null)
                        RemoteConnectionLock.Release(gate);
                }
            }

            try
            {
                if (File.Exists(localPart)) File.Delete(localPart);
            }
            catch { }
        }

        private static async Task DeleteRemoteSpanPartsForAsync(
            IFileSystemProvider provider,
            string remoteFinalPath,
            CancellationToken ct)
        {
            int slash = remoteFinalPath.LastIndexOf('/');
            if (slash <= 0) return;

            string parent = remoteFinalPath[..slash];
            string fileName = remoteFinalPath[(slash + 1)..];
            if (string.IsNullOrEmpty(fileName)) return;

            IReadOnlyList<IFileSystemItem> items;
            try
            {
                items = await provider.GetItemsAsync(parent, ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            foreach (var item in items)
            {
                if (item is not FileItem) continue;
                if (!item.Name.StartsWith(fileName + ".", StringComparison.Ordinal)) continue;
                if (!item.Name.EndsWith(".spanpart", StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    await provider.DeleteAsync(item.Path, recursive: false, ct)
                        .ConfigureAwait(false);
                }
                catch { }
            }
        }

        private async Task<long?> TryGetRemoteSizeAsync(
            IFileSystemProvider provider,
            string remotePath,
            CancellationToken ct)
        {
            if (provider is not IResumableFileTransferProvider resumable)
                return null;

            try
            {
                var size = await resumable.GetFileSizeAsync(remotePath, ct).ConfigureAwait(false);
                return size >= 0 ? size : null;
            }
            catch
            {
                return null;
            }
        }

        private IFileSystemProvider GetProvider(string path)
        {
            return _router.GetConnectionForPath(path)
                ?? throw new InvalidOperationException(
                    LocalizationService.L("Error_ConnectionNotFound"));
        }

        /// <summary>
        /// 폴더를 자기 자신 또는 자신의 하위 폴더로 복사하면 무한 재귀가 발생한다.
        /// 로컬/원격 모두에서 막는다.
        /// </summary>
        private static bool IsDestinationInsideSourceDirectory(
            string sourceDirectory,
            string destinationDirectory)
        {
            bool sourceRemote = FileSystemRouter.IsRemotePath(sourceDirectory);
            bool destRemote = FileSystemRouter.IsRemotePath(destinationDirectory);

            if (sourceRemote && destRemote)
            {
                if (!Uri.TryCreate(sourceDirectory, UriKind.Absolute, out var sourceUri) ||
                    !Uri.TryCreate(destinationDirectory, UriKind.Absolute, out var destUri))
                {
                    return false;
                }

                if (!string.Equals(sourceUri.Scheme, destUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(sourceUri.Host, destUri.Host, StringComparison.OrdinalIgnoreCase) ||
                    sourceUri.Port != destUri.Port ||
                    !string.Equals(sourceUri.UserInfo, destUri.UserInfo, StringComparison.Ordinal))
                {
                    return false;
                }

                string sourcePath = sourceUri.AbsolutePath.TrimEnd('/') + "/";
                string destPath = destUri.AbsolutePath.TrimEnd('/') + "/";
                return destPath.StartsWith(sourcePath, StringComparison.Ordinal);
            }

            if (!sourceRemote && !destRemote)
            {
                try
                {
                    string sourcePath = Path.GetFullPath(sourceDirectory)
                        .TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                    string destPath = Path.GetFullPath(destinationDirectory)
                        .TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                    return destPath.StartsWith(sourcePath, StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }

        private static TransferDirection GetDirection(string sourcePath, string destinationPath)
        {
            bool sourceRemote = FileSystemRouter.IsRemotePath(sourcePath);
            bool destinationRemote = FileSystemRouter.IsRemotePath(destinationPath);

            if (sourceRemote && destinationRemote) return TransferDirection.RemoteToRemote;
            if (sourceRemote) return TransferDirection.Download;
            if (destinationRemote) return TransferDirection.Upload;
            return TransferDirection.LocalCopy;
        }

        private TransferJob? FindJob(int jobId)
        {
            foreach (var job in Jobs)
            {
                if (job.Id == jobId) return job;
            }
            return null;
        }

        private void SetJobStatus(TransferJob job, TransferStatus status, string? error = null)
        {
            OnJobUi(job, () =>
            {
                if (error != null)
                    job.ErrorMessage = error;
                if (status == TransferStatus.Completed)
                    job.ErrorMessage = null;

                job.Status = status;
                if (status != TransferStatus.Running)
                {
                    job.SpeedBytesPerSecond = 0;
                    job.EstimatedTimeRemaining = TimeSpan.Zero;
                }

                MarkQueueDirty();
                if (status is TransferStatus.Completed or TransferStatus.Failed
                    or TransferStatus.Cancelled or TransferStatus.Paused)
                {
                    // 완료/실패 직후 앱이 종료돼도 다음 실행에서 이미 끝난 작업을
                    // 다시 전송하지 않도록 상태를 즉시 기록한다.
                    RequestImmediatePersist();
                }
            });
        }

        private void ReportProgress(TransferJob job, long bytes)
        {
            OnJobUi(job, () =>
            {
                // 완료/실패/일시정지 후 늦게 도착한 진행률 콜백이 상태 표시를 덮지 않게 한다.
                if (job.Status is TransferStatus.Completed or TransferStatus.Failed
                    or TransferStatus.Cancelled or TransferStatus.Paused)
                {
                    return;
                }

                var now = DateTime.UtcNow;
                bool isFinal = job.TotalBytes > 0 && bytes >= job.TotalBytes;
                if (!isFinal && (now - job.LastProgressUiAt).TotalMilliseconds < 150)
                    return;

                double elapsed = (now - job.LastProgressUiAt).TotalSeconds;
                long deltaBytes = bytes - job.LastReportedBytes;

                job.LastProgressUiAt = now;
                job.LastReportedBytes = bytes;
                job.TransferredBytes = bytes;
                MarkQueueDirty();

                if (deltaBytes > 0 && elapsed > 0.001)
                {
                    double instantSpeed = deltaBytes / elapsed;
                    // 짧은 구간의 튐을 줄이기 위해 지수 평활화.
                    job.SpeedBytesPerSecond = job.SpeedBytesPerSecond > 0
                        ? (job.SpeedBytesPerSecond * 0.7) + (instantSpeed * 0.3)
                        : instantSpeed;

                    if (job.TotalBytes > bytes && job.SpeedBytesPerSecond > 0)
                    {
                        job.EstimatedTimeRemaining =
                            TimeSpan.FromSeconds((job.TotalBytes - bytes) / job.SpeedBytesPerSecond);
                    }
                    else
                    {
                        job.EstimatedTimeRemaining = TimeSpan.Zero;
                    }
                }
            });
        }

        private static void OnJobUi(TransferJob job, Action action)
        {
            var dispatcher = job.DispatcherQueue;
            if (dispatcher == null || dispatcher.HasThreadAccess)
            {
                action();
                return;
            }

            dispatcher.TryEnqueue(() => action());
        }

        /// <summary>현재 폴더 펼치기 중인 모든 배치의 스캔을 취소한다.</summary>
        public void CancelActiveScans()
        {
            foreach (var scan in ActiveScans.ToList())
                scan.Cancel();
        }

        private void AddScan(TransferScanProgress scan, DispatcherQueue? dispatcherQueue)
        {
            if (dispatcherQueue == null || dispatcherQueue.HasThreadAccess)
            {
                ActiveScans.Add(scan);
                return;
            }

            dispatcherQueue.TryEnqueue(() => ActiveScans.Add(scan));
        }

        private void RemoveScan(TransferScanProgress scan, DispatcherQueue? dispatcherQueue)
        {
            void Remove() => ActiveScans.Remove(scan);
            if (dispatcherQueue == null || dispatcherQueue.HasThreadAccess)
            {
                Remove();
                return;
            }

            dispatcherQueue.TryEnqueue(Remove);
        }

        private static void ReportScan(
            TransferScanProgress scan,
            DispatcherQueue? dispatcherQueue,
            int files,
            int folders,
            long bytes,
            string currentPath)
        {
            void Apply()
            {
                scan.ScannedFiles = files;
                scan.ScannedFolders = folders;
                scan.ScannedBytes = bytes;
                scan.CurrentPath = currentPath;
            }

            if (dispatcherQueue == null || dispatcherQueue.HasThreadAccess)
            {
                Apply();
                return;
            }

            dispatcherQueue.TryEnqueue(Apply);
        }

        private void AddJobsToCollection(
            IReadOnlyList<TransferJob> jobs,
            DispatcherQueue? dispatcherQueue)
        {
            if (dispatcherQueue == null || dispatcherQueue.HasThreadAccess)
            {
                Jobs.AddRange(jobs);
                MarkQueueDirty();
                return;
            }

            dispatcherQueue.TryEnqueue(() =>
            {
                Jobs.AddRange(jobs);
                MarkQueueDirty();
            });
        }
    }
}
