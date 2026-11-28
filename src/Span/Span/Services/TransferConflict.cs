using System;
using Span.Services.FileOperations;

namespace Span.Services
{
    /// <summary>전송 계획 중 발견한 파일/폴더 충돌 정보.</summary>
    public sealed class TransferConflictRequest
    {
        public string SourcePath { get; init; } = string.Empty;
        public string DestinationPath { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public bool SourceIsDirectory { get; init; }
        public bool DestinationIsDirectory { get; init; }
        public long SourceSize { get; set; } = -1;
        public long DestinationSize { get; set; } = -1;
        public DateTime? SourceModified { get; set; }
        public DateTime? DestinationModified { get; set; }
    }

    /// <summary>사용자가 선택한 충돌 해결 방식.</summary>
    public sealed class TransferConflictDecision
    {
        public ConflictResolution Resolution { get; init; } = ConflictResolution.KeepBoth;
        public bool ApplyToAll { get; init; }
        /// <summary>true면 남은 계획을 중단하고 큐 등록을 취소한다.</summary>
        public bool Cancel { get; init; }
    }
}
