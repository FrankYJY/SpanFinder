using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Span.Services.FileOperations;

namespace Span.Services
{
    /// <summary>
    /// 전송 큐의 진행 상태를 디스크에 저장하고 앱 시작 시 복원한다.
    /// 실행 중이던 작업은 "일시정지"로 복원해 사용자가 명시적으로 재개하게 하고,
    /// .spanpart 파일을 이용해 중단 지점부터 이어받는다.
    /// </summary>
    public sealed partial class RemoteTransferQueueService
    {
        private const int PersistedStateVersion = 1;
        private const int MaxPersistedJobs = 10_000;

        private static readonly JsonSerializerOptions PersistJsonOptions = new()
        {
            WriteIndented = false
        };

        private readonly object _persistSync = new();
        private readonly SemaphoreSlim _persistWriteGate = new(1, 1);
        private readonly string _transferStatePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Span",
            "transfer-queue.json");

        private DispatcherQueue? _uiDispatcher;
        private DispatcherQueueTimer? _persistTimer;
        private bool _persistInitialized;
        private int _persistDirty;
        private long _stateGeneration;
        private long _lastWrittenGeneration;

        /// <summary>
        /// UI 스레드에서 한 번 호출한다. 이전 세션의 미완료 작업을 복원하고
        /// 주기적 저장 타이머를 시작한다. 여러 번 호출해도 한 번만 초기화된다.
        /// </summary>
        public void Initialize(DispatcherQueue? dispatcherQueue)
        {
            bool load;
            bool attachDispatcher = false;
            bool startTimer = false;

            lock (_persistSync)
            {
                if (dispatcherQueue != null && _uiDispatcher == null)
                {
                    _uiDispatcher = dispatcherQueue;
                    attachDispatcher = true;
                    startTimer = true;
                }

                load = !_persistInitialized;
                _persistInitialized = true;
                if (load)
                    startTimer = true;
            }

            if (load)
                LoadPersistedJobs(_uiDispatcher);

            if (attachDispatcher && _uiDispatcher != null)
            {
                foreach (var job in Jobs)
                {
                    job.DispatcherQueue = _uiDispatcher;
                    if (job.Batch != null)
                        job.Batch.DispatcherQueue = _uiDispatcher;
                }
            }

            if (startTimer && _persistTimer == null)
                StartPersistTimer(_uiDispatcher);
        }

        private void StartPersistTimer(DispatcherQueue? dispatcherQueue)
        {
            if (dispatcherQueue == null) return;

            try
            {
                _persistTimer = dispatcherQueue.CreateTimer();
                _persistTimer.Interval = TimeSpan.FromSeconds(4);
                _persistTimer.IsRepeating = true;
                _persistTimer.Tick += (_, _) =>
                {
                    if (Interlocked.Exchange(ref _persistDirty, 0) != 0)
                        PersistSnapshot();
                };
                _persistTimer.Start();
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[TransferQueue] Persist timer failed: {ex.Message}");
            }
        }

        private void MarkQueueDirty()
        {
            if (!_persistInitialized) return;
            Interlocked.Exchange(ref _persistDirty, 1);
        }

        /// <summary>완료/실패/취소 직후처럼 상태 유실을 피해야 할 때 즉시 저장한다.</summary>
        private void RequestImmediatePersist()
        {
            if (!_persistInitialized) return;
            Interlocked.Exchange(ref _persistDirty, 0);

            var dispatcher = _uiDispatcher;
            if (dispatcher == null || dispatcher.HasThreadAccess)
            {
                PersistSnapshot();
                return;
            }

            dispatcher.TryEnqueue(PersistSnapshot);
        }

        /// <summary>앱 종료 직전에 호출하면 마지막 진행 상태를 동기적으로 기록한다.</summary>
        public void FlushPersistence()
        {
            if (!_persistInitialized) return;
            Interlocked.Exchange(ref _persistDirty, 0);

            bool entered = false;
            try
            {
                entered = _persistWriteGate.Wait(TimeSpan.FromSeconds(2));
                if (!entered)
                {
                    Helpers.DebugLogger.Log("[TransferQueue] Flush skipped: writer busy");
                    return;
                }

                long generation = Interlocked.Increment(ref _stateGeneration);
                if (generation < _lastWrittenGeneration) return;

                var state = BuildState();
                string? json = state == null
                    ? null
                    : JsonSerializer.Serialize(state, PersistJsonOptions);
                Directory.CreateDirectory(Path.GetDirectoryName(_transferStatePath)!);

                if (json == null)
                {
                    if (File.Exists(_transferStatePath))
                        File.Delete(_transferStatePath);
                    _lastWrittenGeneration = generation;
                    return;
                }

                string tempPath = _transferStatePath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _transferStatePath, overwrite: true);
                _lastWrittenGeneration = generation;
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[TransferQueue] Flush failed: {ex.Message}");
            }
            finally
            {
                if (entered) _persistWriteGate.Release();
            }
        }

        private void PersistSnapshot()
        {
            // Jobs는 UI 바인딩 컬렉션이므로 UI 스레드에서만 열거한다.
            if (_uiDispatcher != null && !_uiDispatcher.HasThreadAccess)
            {
                _uiDispatcher.TryEnqueue(PersistSnapshot);
                return;
            }

            try
            {
                long generation = Interlocked.Increment(ref _stateGeneration);
                _ = WriteStateAsync(BuildState(), generation);
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[TransferQueue] Persist snapshot failed: {ex.Message}");
            }
        }

        private PersistedTransferQueue? BuildState()
        {
            var persistable = Jobs
                .Where(ShouldPersist)
                .Take(MaxPersistedJobs)
                .ToList();

            var state = new PersistedTransferQueue
            {
                Version = PersistedStateVersion
            };

            foreach (var group in persistable.GroupBy(j => j.Batch))
            {
                var first = group.First();
                var batch = first.Batch;
                state.Batches.Add(new PersistedTransferBatch
                {
                    Id = batch?.Id ?? 0,
                    Description = batch?.Description ?? first.DisplayName,
                    IsMove = batch?.IsMove ?? first.IsMove,
                    DestinationDirectory = batch?.DestinationDirectory
                        ?? GetParentPath(first.DestinationPath)
                        ?? string.Empty,
                    SourcePaths = batch?.SourcePaths?.ToList()
                        ?? group.Select(j => j.SourcePath).ToList(),
                    SourceDirectories = batch?.SourceDirectories?.ToList()
                        ?? new List<string>(),
                    Jobs = group.Select(ToPersistedJob).ToList()
                });
            }

            return state.Batches.Count == 0 ? null : state;
        }

        private static bool ShouldPersist(TransferJob job)
        {
            if (job.WasSkipped) return false;
            if (string.IsNullOrEmpty(job.SourcePath) || string.IsNullOrEmpty(job.DestinationPath))
                return false;

            return job.Status is TransferStatus.Queued
                or TransferStatus.Running
                or TransferStatus.Paused
                or TransferStatus.Failed;
        }

        private static PersistedTransferJob ToPersistedJob(TransferJob job)
            => new()
            {
                SourcePath = job.SourcePath,
                DestinationPath = job.DestinationPath,
                DisplayName = job.DisplayName,
                Direction = job.Direction,
                IsMove = job.IsMove,
                ConflictResolution = job.ConflictResolution,
                TotalBytes = job.TotalBytes,
                TransferredBytes = job.TransferredBytes,
                Status = job.Status,
                ErrorMessage = job.ErrorMessage
            };

        private async Task WriteStateAsync(PersistedTransferQueue? state, long generation)
        {
            await _persistWriteGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (generation < _lastWrittenGeneration) return;

                Directory.CreateDirectory(Path.GetDirectoryName(_transferStatePath)!);

                if (state == null)
                {
                    if (File.Exists(_transferStatePath))
                        File.Delete(_transferStatePath);
                    _lastWrittenGeneration = generation;
                    return;
                }

                // 대량 큐에서도 UI 스레드가 JSON 직렬화로 멈추지 않도록 DTO 스냅샷만
                // UI에서 만들고 직렬화/쓰기는 백그라운드에서 수행한다.
                string json = JsonSerializer.Serialize(state, PersistJsonOptions);
                string tempPath = _transferStatePath + ".tmp";
                await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);
                File.Move(tempPath, _transferStatePath, overwrite: true);
                _lastWrittenGeneration = generation;
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[TransferQueue] Persist write failed: {ex.Message}");
            }
            finally
            {
                _persistWriteGate.Release();
            }
        }

        private void LoadPersistedJobs(DispatcherQueue? dispatcherQueue)
        {
            try
            {
                if (!File.Exists(_transferStatePath)) return;

                var json = File.ReadAllText(_transferStatePath);
                var state = JsonSerializer.Deserialize<PersistedTransferQueue>(
                    json, PersistJsonOptions);
                if (state?.Batches == null) return;

                int restored = 0;
                int skipped = 0;

                foreach (var persistedBatch in state.Batches)
                {
                    var jobs = new List<TransferJob>();

                    foreach (var persistedJob in persistedBatch.Jobs)
                    {
                        if (persistedJob.Status is TransferStatus.Completed
                            or TransferStatus.Cancelled)
                        {
                            skipped++;
                            continue;
                        }

                        // 이전 프로세스에서 실행 중이던 작업은 일시정지 상태로 복원한다.
                        var status = persistedJob.Status switch
                        {
                            TransferStatus.Running or TransferStatus.Queued => TransferStatus.Paused,
                            TransferStatus.Failed => TransferStatus.Failed,
                            _ => TransferStatus.Paused
                        };

                        var job = new TransferJob
                        {
                            Id = Interlocked.Increment(ref _nextJobId),
                            SourcePath = persistedJob.SourcePath,
                            DestinationPath = persistedJob.DestinationPath,
                            DisplayName = string.IsNullOrEmpty(persistedJob.DisplayName)
                                ? FileOperationHelpers.GetFileName(persistedJob.SourcePath)
                                : persistedJob.DisplayName,
                            Direction = persistedJob.Direction,
                            IsMove = persistedJob.IsMove,
                            ConflictResolution = persistedJob.ConflictResolution,
                            TotalBytes = Math.Max(0, persistedJob.TotalBytes),
                            TransferredBytes = Math.Max(0, persistedJob.TransferredBytes),
                            Status = status,
                            ErrorMessage = status == TransferStatus.Failed
                                ? persistedJob.ErrorMessage
                                : null,
                            DispatcherQueue = dispatcherQueue
                        };
                        jobs.Add(job);
                    }

                    if (jobs.Count == 0) continue;

                    var batch = new RemoteTransferBatch
                    {
                        Id = Interlocked.Increment(ref _nextBatchId),
                        Description = persistedBatch.Description,
                        IsMove = persistedBatch.IsMove,
                        SourcePaths = persistedBatch.SourcePaths?.ToList()
                            ?? jobs.Select(j => j.SourcePath).ToList(),
                        DestinationDirectory = persistedBatch.DestinationDirectory,
                        Jobs = jobs,
                        RemainingJobs = jobs.Count,
                        DispatcherQueue = dispatcherQueue
                    };

                    if (persistedBatch.SourceDirectories != null)
                        batch.SourceDirectories.AddRange(persistedBatch.SourceDirectories);

                    foreach (var job in jobs)
                        job.Batch = batch;

                    Jobs.AddRange(jobs);
                    restored += jobs.Count;
                }

                if (restored > 0)
                {
                    Helpers.DebugLogger.Log(
                        $"[TransferQueue] Restored {restored} unfinished transfer(s) " +
                        $"({skipped} terminal item(s) discarded)");
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[TransferQueue] Restore failed: {ex.Message}");

                // 손상된 상태 파일은 보관해 두고 다음 저장에서 새로 만든다.
                try
                {
                    string corruptPath = _transferStatePath + ".corrupt";
                    File.Move(_transferStatePath, corruptPath, overwrite: true);
                }
                catch { }
            }
        }

        private static string? GetParentPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            if (FileSystemRouter.IsRemotePath(path))
            {
                int slash = path.LastIndexOf('/');
                return slash > 0 ? path[..slash] : null;
            }

            return Path.GetDirectoryName(path);
        }

        private sealed class PersistedTransferQueue
        {
            public int Version { get; set; }
            public List<PersistedTransferBatch> Batches { get; set; } = new();
        }

        private sealed class PersistedTransferBatch
        {
            public int Id { get; set; }
            public string Description { get; set; } = string.Empty;
            public bool IsMove { get; set; }
            public string DestinationDirectory { get; set; } = string.Empty;
            public List<string>? SourcePaths { get; set; }
            public List<string>? SourceDirectories { get; set; }
            public List<PersistedTransferJob> Jobs { get; set; } = new();
        }

        private sealed class PersistedTransferJob
        {
            public string SourcePath { get; set; } = string.Empty;
            public string DestinationPath { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
            public TransferDirection Direction { get; set; }
            public bool IsMove { get; set; }
            public ConflictResolution ConflictResolution { get; set; }
            public long TotalBytes { get; set; }
            public long TransferredBytes { get; set; }
            public TransferStatus Status { get; set; }
            public string? ErrorMessage { get; set; }
        }
    }
}
