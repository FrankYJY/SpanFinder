using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Span.Services;
using Span.ViewModels;

namespace Span.Views.Controls;

/// <summary>
/// 파일 작업 진행률 표시 UserControl.
/// FileOperationManager의 활성 작업 목록을 실시간으로 표시하며,
/// 개별 작업의 일시중지/재개 및 취소 기능을 제공한다.
/// </summary>
public sealed partial class FileOperationProgressControl : UserControl
{
    public FileOperationProgressViewModel ViewModel { get; set; }

    private LocalizationService? _loc;
    private FileOperationManager? _boundManager;
    private RemoteTransferQueueService? _transferQueue;
    private bool _isPanelMinimized;

    public FileOperationProgressControl()
    {
        ViewModel = new FileOperationProgressViewModel();
        this.InitializeComponent();
        this.Loaded += (s, e) =>
        {
            _loc = App.Current.Services.GetService(typeof(LocalizationService)) as LocalizationService;
            LocalizeUI();
            if (_loc != null) _loc.LanguageChanged += LocalizeUI;
        };
        this.Unloaded += (s, e) =>
        {
            if (_loc != null) _loc.LanguageChanged -= LocalizeUI;
            if (_boundManager != null)
                _boundManager.ActiveOperations.CollectionChanged -= OnActiveOperationsChanged;
            if (_transferQueue != null)
            {
                _transferQueue.Jobs.CollectionChanged -= OnTransfersChanged;
                _transferQueue.ActiveScans.CollectionChanged -= OnActiveScansChanged;
                foreach (var job in _transferQueue.Jobs)
                    job.PropertyChanged -= OnTransferJobPropertyChanged;
                foreach (var scan in _transferQueue.ActiveScans)
                    scan.PropertyChanged -= OnScanPropertyChanged;
            }
        };
    }

    public FileOperationProgressControl(FileOperationProgressViewModel viewModel)
    {
        ViewModel = viewModel;
        this.InitializeComponent();
        this.Loaded += (s, e) =>
        {
            _loc = App.Current.Services.GetService(typeof(LocalizationService)) as LocalizationService;
            LocalizeUI();
            if (_loc != null) _loc.LanguageChanged += LocalizeUI;
        };
        this.Unloaded += (s, e) =>
        {
            if (_loc != null) _loc.LanguageChanged -= LocalizeUI;
            if (_boundManager != null)
                _boundManager.ActiveOperations.CollectionChanged -= OnActiveOperationsChanged;
            if (_transferQueue != null)
            {
                _transferQueue.Jobs.CollectionChanged -= OnTransfersChanged;
                _transferQueue.ActiveScans.CollectionChanged -= OnActiveScansChanged;
                foreach (var job in _transferQueue.Jobs)
                    job.PropertyChanged -= OnTransferJobPropertyChanged;
                foreach (var scan in _transferQueue.ActiveScans)
                    scan.PropertyChanged -= OnScanPropertyChanged;
            }
        };
    }

    /// <summary>
    /// Sets the FileOperationManager and binds the operations list.
    /// Call this after the control is created and the manager is available.
    /// </summary>
    public void SetOperationManager(FileOperationManager manager)
    {
        // Unsubscribe from previous manager if any
        if (_boundManager != null)
            _boundManager.ActiveOperations.CollectionChanged -= OnActiveOperationsChanged;

        _boundManager = manager;
        ViewModel.OperationManager = manager;
        OperationsList.ItemsSource = manager.ActiveOperations;

        // Show/hide based on whether there are active operations
        manager.ActiveOperations.CollectionChanged += OnActiveOperationsChanged;

        UpdatePanelVisibility();
    }

    /// <summary>
    /// 원격 전송 큐와 연결한다. 같은 패널 안에 파일 작업과 전송 큐를 함께 표시한다.
    /// </summary>
    public void SetTransferQueueService(RemoteTransferQueueService service)
    {
        if (_transferQueue != null)
        {
            _transferQueue.Jobs.CollectionChanged -= OnTransfersChanged;
            _transferQueue.ActiveScans.CollectionChanged -= OnActiveScansChanged;
            foreach (var job in _transferQueue.Jobs)
                job.PropertyChanged -= OnTransferJobPropertyChanged;
            foreach (var scan in _transferQueue.ActiveScans)
                scan.PropertyChanged -= OnScanPropertyChanged;
        }

        _transferQueue = service;
        service.Initialize(DispatcherQueue);
        TransfersList.ItemsSource = service.Jobs;
        _transferQueue.Jobs.CollectionChanged += OnTransfersChanged;
        foreach (var job in _transferQueue.Jobs)
            job.PropertyChanged += OnTransferJobPropertyChanged;
        _transferQueue.ActiveScans.CollectionChanged += OnActiveScansChanged;
        foreach (var scan in _transferQueue.ActiveScans)
            scan.PropertyChanged += OnScanPropertyChanged;

        UpdateScanningUi();
        UpdatePanelVisibility();
    }

    private void OnActiveOperationsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // 새로 추가된 항목에 로컬라이즈된 텍스트 적용
            if (e.NewItems != null && _loc != null)
            {
                foreach (var item in e.NewItems)
                {
                    if (item is FileOperationEntry entry)
                    {
                        entry._cancellingText = _loc.Get("Cancelling");
                    }
                }
            }

            UpdateCancelAllButtonState();
            UpdatePanelVisibility();
        });
    }

    private void OnTransfersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            // AddRange는 Reset 하나만 발생시키므로 현재 목록 전체를 다시 구독한다.
            if (_transferQueue != null)
            {
                foreach (var item in _transferQueue.Jobs)
                {
                    item.PropertyChanged -= OnTransferJobPropertyChanged;
                    item.PropertyChanged += OnTransferJobPropertyChanged;
                }
            }
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (var item in e.OldItems.OfType<TransferJob>())
                    item.PropertyChanged -= OnTransferJobPropertyChanged;
            }

            if (e.NewItems != null)
            {
                foreach (var item in e.NewItems.OfType<TransferJob>())
                    item.PropertyChanged += OnTransferJobPropertyChanged;
            }
        }

        DispatcherQueue.TryEnqueue(UpdatePanelVisibility);
    }

    private void OnTransferJobPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TransferJob.Status)) return;
        DispatcherQueue.TryEnqueue(UpdateTransferButtonsState);
    }

    private void OnActiveScansChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_transferQueue == null) return;

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var scan in _transferQueue.ActiveScans)
            {
                scan.PropertyChanged -= OnScanPropertyChanged;
                scan.PropertyChanged += OnScanPropertyChanged;
            }
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (var scan in e.OldItems.OfType<TransferScanProgress>())
                    scan.PropertyChanged -= OnScanPropertyChanged;
            }

            if (e.NewItems != null)
            {
                foreach (var scan in e.NewItems.OfType<TransferScanProgress>())
                    scan.PropertyChanged += OnScanPropertyChanged;
            }
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateScanningUi();
            UpdatePanelVisibility();
        });
    }

    private void OnScanPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(UpdateScanningUi);
    }

    private void UpdateScanningUi()
    {
        var scans = _transferQueue?.ActiveScans;
        bool hasScans = scans != null && scans.Count > 0;
        ScanningPanel.Visibility = hasScans ? Visibility.Visible : Visibility.Collapsed;
        CancelScanButton.IsEnabled = hasScans;
        if (!hasScans || scans == null) return;

        int files = 0, folders = 0;
        foreach (var scan in scans)
        {
            files += scan.ScannedFiles;
            folders += scan.ScannedFolders;
        }

        string scanning = _loc?.Get("Transfer_Scanning") ?? "Scanning…";
        string summaryFormat = _loc?.Get("Transfer_ScanSummary") ?? "{0} files · {1} folders";
        ScanningText.Text = $"{scanning} {string.Format(summaryFormat, files, folders)}";
        CancelScanButton.Content = _loc?.Get("Transfer_ScanCancel") ?? "Cancel scan";

        string path = scans.Count == 1
            ? scans[0].CurrentPath
            : string.Join("  ·  ", scans.Select(s => s.Description));
        ScanningPathText.Text = path;
        ScanningPathText.Visibility = string.IsNullOrEmpty(path)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnCancelScanClick(object sender, RoutedEventArgs e)
    {
        CancelScanButton.IsEnabled = false;
        _transferQueue?.CancelActiveScans();
    }

    private void UpdatePanelVisibility()
    {
        bool hasOperations = _boundManager?.ActiveOperations.Count > 0;
        bool hasTransfers = _transferQueue?.Jobs.Count > 0 ||
                            _transferQueue?.ActiveScans.Count > 0;
        bool hasAny = hasOperations || hasTransfers;

        MultiOperationPanel.Visibility = hasAny
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!hasAny)
        {
            // 패널이 완전히 비면 접힘 상태를 초기화해 다음 작업은 펼친 상태로 보여준다.
            _isPanelMinimized = false;
        }

        if (hasAny && _isPanelMinimized)
        {
            CollapsedPanelButton.Visibility = Visibility.Visible;
            OperationsHeader.Visibility = Visibility.Collapsed;
            OperationsList.Visibility = Visibility.Collapsed;
            TransferSection.Visibility = Visibility.Collapsed;
            MultiOperationPanel.Width = double.NaN;
            UpdateCollapsedSummary(hasOperations, hasTransfers);
        }
        else
        {
            CollapsedPanelButton.Visibility = Visibility.Collapsed;
            MultiOperationPanel.Width = 340;
            OperationsHeader.Visibility = hasOperations ? Visibility.Visible : Visibility.Collapsed;
            OperationsList.Visibility = hasOperations ? Visibility.Visible : Visibility.Collapsed;
            TransferSection.Visibility = hasTransfers ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateTransferButtonsState();
    }

    private void UpdateCollapsedSummary(bool hasOperations, bool hasTransfers)
    {
        var parts = new List<string>();
        if (hasTransfers && _transferQueue != null)
        {
            string label = _loc?.Get("Transfers") ?? "Transfers";
            parts.Add($"{label} {_transferQueue.Jobs.Count}");
            if (_transferQueue.ActiveScans.Count > 0)
                parts.Add(_loc?.Get("Transfer_Scanning") ?? "Scanning…");
        }
        if (hasOperations && _boundManager != null)
        {
            string label = _loc?.Get("FileOperations") ?? "File Operations";
            parts.Add($"{label} {_boundManager.ActiveOperations.Count}");
        }

        CollapsedPanelText.Text = string.Join(" · ", parts);
    }

    private void OnMinimizePanelClick(object sender, RoutedEventArgs e)
    {
        _isPanelMinimized = true;
        UpdatePanelVisibility();
    }

    private void OnExpandPanelClick(object sender, RoutedEventArgs e)
    {
        _isPanelMinimized = false;
        UpdatePanelVisibility();
    }

    private void UpdateTransferButtonsState()
    {
        var jobs = _transferQueue?.Jobs;
        if (jobs == null)
        {
            TransfersPauseAllButton.IsEnabled = false;
            TransfersRetryFailedButton.IsEnabled = false;
            TransfersClearButton.IsEnabled = false;
            return;
        }

        bool hasActive = jobs.Any(j =>
            j.Status is TransferStatus.Running or TransferStatus.Queued);
        bool hasPaused = jobs.Any(j => j.Status == TransferStatus.Paused);

        TransfersPauseAllButton.IsEnabled = hasActive || hasPaused;
        TransfersPauseAllButton.Content = hasPaused && !hasActive
            ? (_loc?.Get("Transfer_ResumeAll") ?? "Resume All")
            : (_loc?.Get("Transfer_PauseAll") ?? "Pause All");

        TransfersRetryFailedButton.IsEnabled = jobs.Any(j =>
            j.Status is TransferStatus.Failed or TransferStatus.Cancelled);
        TransfersClearButton.IsEnabled = jobs.Any(j => j.IsTerminal);
    }

    private void OnPauseResumeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int operationId)
        {
            ViewModel.OperationManager?.TogglePause(operationId);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int operationId)
        {
            ViewModel.OperationManager?.CancelOperation(operationId);
            // 취소 후 CancelAll 버튼 상태 업데이트
            UpdateCancelAllButtonState();
        }
    }

    private void OnTransferPauseResumeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int jobId)
            _transferQueue?.TogglePause(jobId);
    }

    private void OnTransferRetryClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int jobId)
            _transferQueue?.RetryJob(jobId);
    }

    private void OnTransferCancelClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int jobId)
            _transferQueue?.CancelJob(jobId);
    }

    private void OnTransferPauseAllClick(object sender, RoutedEventArgs e)
    {
        if (_transferQueue == null) return;

        if (_transferQueue.Jobs.Any(j =>
                j.Status is TransferStatus.Running or TransferStatus.Queued))
        {
            _transferQueue.PauseAll();
        }
        else
        {
            _transferQueue.ResumeAll();
        }
    }

    private void OnTransferRetryFailedClick(object sender, RoutedEventArgs e)
        => _transferQueue?.RetryFailed();

    private void OnTransferClearClick(object sender, RoutedEventArgs e)
    {
        _transferQueue?.ClearCompleted();
        UpdatePanelVisibility();
    }

    /// <summary>
    /// 모든 작업이 Cancelling 상태이면 CancelAll 버튼 비활성화
    /// </summary>
    private void UpdateCancelAllButtonState()
    {
        if (_boundManager == null) return;
        bool hasCancel = false;
        foreach (var op in _boundManager.ActiveOperations)
        {
            if (op.CanCancel)
            {
                hasCancel = true;
                break;
            }
        }
        CancelAllButton.IsEnabled = hasCancel;
    }

    private void LocalizeUI()
    {
        if (_loc == null) return;
        HeaderText.Text = _loc.Get("FileOperations");
        CancelAllButton.Content = _loc.Get("CancelAll");
        TransfersHeaderText.Text = _loc.Get("Transfers");
        TransfersRetryFailedButton.Content = _loc.Get("Transfer_RetryFailed");
        TransfersClearButton.Content = _loc.Get("Transfer_ClearCompleted");

        string minimizeLabel = _loc.Get("Transfer_MinimizePanel");
        string expandLabel = _loc.Get("Transfer_ExpandPanel");
        ToolTipService.SetToolTip(OperationsMinimizeButton, minimizeLabel);
        ToolTipService.SetToolTip(TransfersMinimizeButton, minimizeLabel);
        ToolTipService.SetToolTip(CollapsedPanelButton, expandLabel);

        // 언어 변경 시 각 작업의 상태/툴팁 바인딩도 새 언어로 다시 평가되게 한다.
        if (_transferQueue != null)
        {
            TransfersList.ItemsSource = null;
            TransfersList.ItemsSource = _transferQueue.Jobs;
        }

        UpdateScanningUi();
        UpdateTransferButtonsState();
    }
}
