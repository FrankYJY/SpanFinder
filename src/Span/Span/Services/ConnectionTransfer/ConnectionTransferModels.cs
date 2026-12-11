using Span.Models;

namespace Span.Services.ConnectionTransfer;

/// <summary>가져오기/내보내기 중 하나의 연결과 그에 딸린 북마크를 표현한다.</summary>
public sealed class TransferConnection
{
    public ConnectionInfo Connection { get; set; } = new();
    public string? GroupPath { get; set; }
    public List<LocationBookmark> Bookmarks { get; set; } = new();
    public string? Password { get; set; }
    public string SourceFormat { get; set; } = string.Empty;
    public List<string> Warnings { get; } = new();

    public string SelectionKey => Connection.Id;
}

/// <summary>어댑터가 파싱한 결과. UI는 이 목록을 체크박스로 보여준다.</summary>
public sealed class ImportPreview
{
    public string FormatId { get; set; } = string.Empty;
    public string FormatName { get; set; } = string.Empty;
    public List<TransferConnection> Connections { get; } = new();
    public List<string> Warnings { get; } = new();
}

public enum ImportConflictPolicy
{
    Skip = 0,
    Overwrite = 1,
    KeepBoth = 2
}

public sealed class TransferImportOptions
{
    public ImportConflictPolicy ConflictPolicy { get; set; } = ImportConflictPolicy.Skip;
    public string? Passphrase { get; set; }

    /// <summary>가져온 모든 연결에 동일하게 저장할 비밀번호/키 암호(선택).</summary>
    public string? CredentialOverride { get; set; }
}

public sealed class TransferExportOptions
{
    public bool IncludePasswords { get; set; }
    public bool IncludeBookmarks { get; set; } = true;
    public bool IncludeKeyFiles { get; set; }
    public string? Passphrase { get; set; }
}

public sealed class TransferImportResult
{
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Skipped { get; set; }
    public int BookmarksAdded { get; set; }
    public int PasswordsImported { get; set; }
    public List<string> Warnings { get; } = new();
    public bool Success => Warnings.Count == 0 || Added > 0 || Updated > 0;
}
