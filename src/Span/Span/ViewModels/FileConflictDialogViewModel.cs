using System;
using CommunityToolkit.Mvvm.ComponentModel;
using Span.Services.FileOperations;

namespace Span.ViewModels
{
    /// <summary>
    /// ViewModel for the file conflict resolution dialog.
    /// Presents source/destination file information and allows the user
    /// to choose a resolution strategy (Replace, Skip, KeepBoth).
    /// </summary>
    public partial class FileConflictDialogViewModel : ObservableObject
    {
        [ObservableProperty]
        private string _sourcePath = string.Empty;

        [ObservableProperty]
        private string _destinationPath = string.Empty;

        [ObservableProperty]
        private ConflictResolution _selectedResolution = ConflictResolution.KeepBoth;

        [ObservableProperty]
        private bool _applyToAll = false;

        /// <summary>
        /// 큐의 파일별 충돌처럼 "모두 적용"을 사용자가 선택할 수 있는 대화상자인지.
        /// 기존 일괄 프롬프트에서는 엔진이 파일별 질문을 지원하지 않아 비활성화한다.
        /// </summary>
        public bool CanChooseApplyToAll { get; set; }

        // 원격 메타데이터를 읽지 못한 경우 -1 = "알 수 없음"으로 표시한다.
        public long SourceSize { get; set; } = -1;
        public DateTime SourceModified { get; set; }
        public long DestinationSize { get; set; } = -1;
        public DateTime DestinationModified { get; set; }
        public bool SourceIsDirectory { get; set; }
        public bool DestinationIsDirectory { get; set; }
    }
}
