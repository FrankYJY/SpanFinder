namespace Span.Services.ConnectionTransfer;

/// <summary>
/// 연결/북마크 가져오기·내보내기 형식 어댑터.
/// 새 프로그램을 지원하려면 이 인터페이스를 구현해 ConnectionTransferService에 등록한다.
/// </summary>
public interface IConnectionFormatAdapter
{
    string Id { get; }
    string DisplayName { get; }
    bool CanImport { get; }
    bool CanExport { get; }
    string ImportFilter { get; }
    string ExportFilter { get; }
    string DefaultExtension { get; }

    /// <summary>경로(확장자/내용/폴더)로 이 어댑터가 처리 가능한지 판단한다.</summary>
    bool CanHandle(string path);

    Task<ImportPreview> ImportAsync(
        string path,
        string? passphrase,
        CancellationToken cancellationToken = default);

    Task ExportAsync(
        string path,
        IReadOnlyList<TransferConnection> connections,
        TransferExportOptions options,
        CancellationToken cancellationToken = default);
}
