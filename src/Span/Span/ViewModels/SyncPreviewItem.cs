using CommunityToolkit.Mvvm.ComponentModel;
using Span.Services;

namespace Span.ViewModels
{
    /// <summary>동기화 미리보기 목록의 한 항목(복사 또는 삭제).</summary>
    public partial class SyncPreviewItem : ObservableObject
    {
        public SyncFilePair? Pair { get; private init; }
        public SyncDeleteEntry? Delete { get; private init; }

        [ObservableProperty]
        private bool _isSelected = true;

        public bool IsDeletion => Delete != null;
        public string DirectionGlyph => IsDeletion ? "✕" : (Pair?.IsReverse == true ? "←" : "→");
        public string DisplayPath => IsDeletion ? Delete!.RelativePath : Pair!.RelativePath;
        public string SizeText => TransferJob.FormatBytes(
            IsDeletion ? Delete!.Size : Pair!.Size);
        public string PathTooltip => IsDeletion ? Delete!.Path : Pair!.SourcePath;

        public static SyncPreviewItem FromPair(SyncFilePair pair)
            => new() { Pair = pair };

        public static SyncPreviewItem FromDelete(SyncDeleteEntry entry)
            => new() { Delete = entry };
    }
}
