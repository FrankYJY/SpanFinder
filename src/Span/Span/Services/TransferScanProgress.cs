using System;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Span.Services
{
    /// <summary>
    /// 폴더 펼치기(전송 계획 수립) 중인 배치 하나의 진행 상태.
    /// 큐에 파일 작업이 추가되기 전에도 UI에 스캔 진행 상황을 보여주고 취소할 수 있다.
    /// </summary>
    public sealed partial class TransferScanProgress : ObservableObject
    {
        public int BatchId { get; init; }
        public string Description { get; init; } = string.Empty;

        [ObservableProperty]
        private int _scannedFiles;

        [ObservableProperty]
        private int _scannedFolders;

        [ObservableProperty]
        private long _scannedBytes;

        [ObservableProperty]
        private string _currentPath = string.Empty;

        private CancellationTokenSource? _cts;

        internal void AttachCancellation(CancellationTokenSource cts) => _cts = cts;
        internal void DetachCancellation() => _cts = null;

        /// <summary>이 배치의 폴더 펼치기만 취소한다. 이미 큐에 들어간 작업은 건드리지 않는다.</summary>
        public void Cancel()
        {
            try { _cts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }
}
