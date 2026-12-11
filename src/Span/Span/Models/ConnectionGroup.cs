namespace Span.Models
{
    /// <summary>
    /// 원격 연결을 정리하는 계층형 폴더. Xshell/Xftp의 세션 폴더에 해당한다.
    /// </summary>
    public class ConnectionGroup
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = string.Empty;
        public string? ParentId { get; set; }
        public int Order { get; set; }
        public string? Color { get; set; }
    }
}
