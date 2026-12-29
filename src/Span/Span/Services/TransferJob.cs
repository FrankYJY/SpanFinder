using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Span.Services.FileOperations;

namespace Span.Services
{
    public enum TransferDirection
    {
        Download,
        Upload,
        RemoteToRemote,
        LocalCopy
    }

    public enum TransferStatus
    {
        Queued,
        Running,
        Paused,
        Completed,
        Failed,
        Cancelled
    }

    /// <summary>
    /// 전송 큐에 표시되는 파일 단위 작업. 실제 I/O는 RemoteTransferEngine이 수행한다.
    /// </summary>
    public partial class TransferJob : ObservableObject
    {
        public int Id { get; init; }
        public string SourcePath { get; init; } = string.Empty;
        public string DestinationPath { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public TransferDirection Direction { get; init; }
        public bool IsMove { get; init; }
        public ConflictResolution ConflictResolution { get; init; }

        /// <summary>충돌 시 건너뛴 항목. 소스 삭제 대상이 아니다.</summary>
        public bool WasSkipped { get; init; }

        public RemoteTransferBatch? Batch { get; internal set; }
        internal DispatcherQueue? DispatcherQueue { get; set; }
        internal CancellationTokenSource? Cts { get; set; }
        internal bool PauseRequested { get; set; }
        internal bool CancelRequested { get; set; }
        internal DateTime LastProgressUiAt { get; set; }
        internal long LastReportedBytes { get; set; }

        [ObservableProperty]
        private long _totalBytes;

        [ObservableProperty]
        private long _transferredBytes;

        [ObservableProperty]
        private double _speedBytesPerSecond;

        [ObservableProperty]
        private TimeSpan _estimatedTimeRemaining;

        [ObservableProperty]
        private TransferStatus _status = TransferStatus.Queued;

        [ObservableProperty]
        private string? _errorMessage;

        public bool IsTerminal => Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled;
        public bool IsRunning => Status == TransferStatus.Running;
        public bool IsPaused => Status == TransferStatus.Paused;
        public bool IsQueued => Status == TransferStatus.Queued;
        public bool IsFailed => Status == TransferStatus.Failed;
        public bool IsCancelled => Status == TransferStatus.Cancelled;
        public bool IsCompleted => Status == TransferStatus.Completed;

        public bool CanPauseOrResume => Status is TransferStatus.Running or TransferStatus.Paused or TransferStatus.Queued;
        public bool CanCancel => Status is TransferStatus.Running or TransferStatus.Paused or TransferStatus.Queued;
        public bool CanRetry => Status is TransferStatus.Failed or TransferStatus.Cancelled;

        public string PauseResumeIcon => Status == TransferStatus.Paused ? "" : "";
        public string PauseResumeTooltip => Status == TransferStatus.Paused
            ? LocalizationService.L("Progress_Resume")
            : LocalizationService.L("Progress_Pause");
        public string RetryTooltip => LocalizationService.L("Retry");
        public string CancelTooltip => LocalizationService.L("Cancel");

        public bool IsIndeterminate => !WasSkipped && TotalBytes <= 0;
        public int Percentage => TotalBytes > 0
            ? (int)Math.Min(100L, TransferredBytes * 100L / TotalBytes)
            : 0;

        public string PercentageText => WasSkipped || IsIndeterminate
            ? string.Empty
            : $"{Percentage}%";

        public string StatusText => Status switch
        {
            TransferStatus.Queued => LocalizationService.L("Transfer_Queued"),
            TransferStatus.Running => Direction switch
            {
                TransferDirection.Download => LocalizationService.L("Transfer_Downloading"),
                TransferDirection.Upload => LocalizationService.L("Transfer_Uploading"),
                TransferDirection.RemoteToRemote => LocalizationService.L("Transfer_RemoteToRemote"),
                _ => LocalizationService.L("Transfer_Copying")
            },
            TransferStatus.Paused => LocalizationService.L("Transfer_Paused"),
            TransferStatus.Completed => WasSkipped
                ? LocalizationService.L("Transfer_Skipped")
                : LocalizationService.L("Transfer_Completed"),
            TransferStatus.Failed => LocalizationService.L("Transfer_Failed"),
            TransferStatus.Cancelled => LocalizationService.L("Transfer_Cancelled"),
            _ => string.Empty
        };

        public string DirectionGlyph => Direction switch
        {
            TransferDirection.Download => "↓",
            TransferDirection.Upload => "↑",
            TransferDirection.RemoteToRemote => "⇄",
            _ => "→"
        };

        /// <summary>여러 서버를 함께 쓸 때 어느 서버에서 어디로 가는지 한 줄로 보여준다.</summary>
        public string RouteSummary =>
            $"{DescribeEndpoint(SourcePath)} → {DescribeEndpoint(DestinationPath)}";

        /// <summary>전체 경로 툴팁.</summary>
        public string PathTooltip => $"{SourcePath}\n→ {DestinationPath}";

        private static string DescribeEndpoint(string path)
        {
            if (!FileSystemRouter.IsRemotePath(path))
            {
                try
                {
                    return Path.GetPathRoot(path)?.TrimEnd('\\', '/') ?? "PC";
                }
                catch
                {
                    return "PC";
                }
            }

            try
            {
                var uri = new Uri(path, UriKind.Absolute);
                string user = string.IsNullOrEmpty(uri.UserInfo) ? "" : uri.UserInfo + "@";
                int defaultPort = uri.Scheme.Equals("sftp", StringComparison.OrdinalIgnoreCase) ? 22 : 21;
                string port = uri.Port > 0 && uri.Port != defaultPort ? $":{uri.Port}" : "";
                return $"{uri.Scheme}://{user}{uri.Host}{port}";
            }
            catch
            {
                return "Remote";
            }
        }

        public string SizeText => WasSkipped
            ? string.Empty
            : TotalBytes > 0
                ? $"{FormatBytes(TransferredBytes)} / {FormatBytes(TotalBytes)}"
                : FormatBytes(TransferredBytes);

        public string SpeedText => Status == TransferStatus.Running && SpeedBytesPerSecond > 0
            ? FormatSpeed(SpeedBytesPerSecond)
            : string.Empty;

        public string EtaText => Status == TransferStatus.Running && EstimatedTimeRemaining > TimeSpan.Zero
            ? FormatTime(EstimatedTimeRemaining)
            : string.Empty;

        public Visibility ErrorVisibility => string.IsNullOrEmpty(ErrorMessage)
            ? Visibility.Collapsed
            : Visibility.Visible;

        public Visibility RetryVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;

        partial void OnTransferredBytesChanged(long value)
        {
            OnPropertyChanged(nameof(Percentage));
            OnPropertyChanged(nameof(PercentageText));
            OnPropertyChanged(nameof(SizeText));
            OnPropertyChanged(nameof(SpeedText));
            OnPropertyChanged(nameof(EtaText));
        }

        partial void OnTotalBytesChanged(long value)
        {
            OnPropertyChanged(nameof(Percentage));
            OnPropertyChanged(nameof(PercentageText));
            OnPropertyChanged(nameof(SizeText));
            OnPropertyChanged(nameof(IsIndeterminate));
        }

        partial void OnStatusChanged(TransferStatus value)
        {
            OnPropertyChanged(nameof(IsTerminal));
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(IsQueued));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(IsCancelled));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(CanPauseOrResume));
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(PauseResumeIcon));
            OnPropertyChanged(nameof(PauseResumeTooltip));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(SpeedText));
            OnPropertyChanged(nameof(EtaText));
            OnPropertyChanged(nameof(RetryVisibility));
        }

        partial void OnErrorMessageChanged(string? value)
        {
            OnPropertyChanged(nameof(ErrorVisibility));
        }

        partial void OnSpeedBytesPerSecondChanged(double value) => OnPropertyChanged(nameof(SpeedText));
        partial void OnEstimatedTimeRemainingChanged(TimeSpan value) => OnPropertyChanged(nameof(EtaText));

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
            if (bytes < 1024L * 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            return $"{bytes / (1024.0 * 1024 * 1024 * 1024):F2} TB";
        }

        private static string FormatSpeed(double bytesPerSecond)
        {
            if (bytesPerSecond < 1024) return $"{bytesPerSecond:F0} B/s";
            if (bytesPerSecond < 1024 * 1024) return $"{bytesPerSecond / 1024:F1} KB/s";
            if (bytesPerSecond < 1024.0 * 1024 * 1024) return $"{bytesPerSecond / (1024.0 * 1024):F1} MB/s";
            return $"{bytesPerSecond / (1024.0 * 1024 * 1024):F1} GB/s";
        }

        private static string FormatTime(TimeSpan time)
        {
            if (time.TotalSeconds < 60)
                return string.Format(LocalizationService.L("Progress_SecRemaining"), time.TotalSeconds.ToString("F0"));
            if (time.TotalMinutes < 60)
                return string.Format(LocalizationService.L("Progress_MinRemaining"), time.TotalMinutes.ToString("F0"));
            return string.Format(LocalizationService.L("Progress_HoursRemaining"), time.TotalHours.ToString("F1"));
        }
    }

    /// <summary>
    /// 한 번의 붙여넣기/드래그 작업으로 생긴 전송 작업 묶음.
    /// 큐의 모든 작업이 끝나면 Completion이 결과를 반환한다.
    /// </summary>
    public sealed class RemoteTransferBatch
    {
        private readonly TaskCompletionSource<OperationResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Id { get; init; }
        public string Description { get; init; } = string.Empty;
        public bool IsMove { get; init; }
        public IReadOnlyList<string> SourcePaths { get; init; } = Array.Empty<string>();
        public string DestinationDirectory { get; init; } = string.Empty;
        public IReadOnlyList<TransferJob> Jobs { get; internal set; } = Array.Empty<TransferJob>();
        public Task<OperationResult> Completion => _completion.Task;
        public bool IsRetry { get; init; }
        public OperationResult? Result { get; internal set; }

        internal TaskCompletionSource<OperationResult> CompletionSource => _completion;
        internal DispatcherQueue? DispatcherQueue { get; set; }
        internal Action<RemoteTransferBatch, OperationResult>? CompletionCallback { get; set; }
        internal int RemainingJobs;
        internal int FailedCount;
        internal int CancelledCount;
        internal bool AnySkipped;
        internal bool WasCancelled;
        internal readonly List<string> AffectedPaths = new();
        internal readonly List<string> Errors = new();
        internal readonly List<string> SourceDirectories = new();
        internal readonly HashSet<int> MarkedJobs = new();
        internal readonly HashSet<string> PlannedDestinations = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 폴더/파일을 "대체"할 때 기존 대상을 지우는 작업. 큐에 넣는 시점이 아니라
        /// 실제 전송 직전에 한 번만 수행해, 사용자가 취소했을 때 데이터가 미리
        /// 삭제되는 일을 막는다.
        /// </summary>
        internal readonly HashSet<string> DeferredReplacePaths = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>전송 전에 다시 만들어야 하는 대상 폴더 목록(대체 후 복구용).</summary>
        internal readonly HashSet<string> PlannedDirectories = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 폴더 펼치기(계획 수립) 중 새로 만든 빈 대상 폴더. 계획이 취소/실패하면
        /// 큐에 작업이 추가되지 않으므로 이 폴더들도 되돌려 빈 껍데기를 남기지 않는다.
        /// </summary>
        internal readonly List<string> NewlyCreatedDirectories = new();

        /// <summary>이 배치에서 이미 존재를 확인/생성한 원격 상위 폴더.</summary>
        internal readonly ConcurrentDictionary<string, byte> EnsuredRemoteDirectories =
            new(StringComparer.OrdinalIgnoreCase);

        internal Task? PreparationTask;
        internal Exception? PreparationError;

        internal readonly object Sync = new();
    }
}
