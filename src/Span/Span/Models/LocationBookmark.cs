namespace Span.Models
{
    /// <summary>북마크를 열 때 사용할 창 배치.</summary>
    public enum BookmarkOpenMode
    {
        ActivePane = 0,
        LeftPane = 1,
        RightPane = 2,
        SplitView = 3
    }

    /// <summary>
    /// 특정 연결에 속한 로컬/원격 경로 쌍 북마크.
    /// RemotePath는 전체 URI(sftp://user@host:port/path)를 저장해 연결 정보가 바뀌어도
    /// 원래 위치를 복원할 수 있게 한다. ConnectionId가 null이면 전역 북마크다.
    /// </summary>
    public class LocationBookmark
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string? ConnectionId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? LocalPath { get; set; }
        public string? RemotePath { get; set; }
        public List<string> Tags { get; set; } = new();
        public int Order { get; set; }
        public bool SyncBrowsing { get; set; }
        /// <summary>열 때 이 북마크의 경로를 Miller 뷰의 루트로 사용한다.</summary>
        public bool OpenAsRoot { get; set; }
        public BookmarkOpenMode OpenMode { get; set; } = BookmarkOpenMode.SplitView;
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime LastUsedAt { get; set; }
    }
}
