using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Span.Services
{
    /// <summary>
    /// 원격 파일 전송을 바이트 오프셋부터 재개할 수 있는 프로바이더 인터페이스.
    /// FTP/SFTP가 구현하며, 전송 큐의 다운로드/업로드 재개에 사용한다.
    /// </summary>
    public interface IResumableFileTransferProvider
    {
        /// <summary>원격 파일 크기. 조회할 수 없으면 -1.</summary>
        Task<long> GetFileSizeAsync(string path, CancellationToken ct = default);

        /// <summary>원격 파일 수정 시각. 서버가 지원하지 않으면 null.</summary>
        Task<DateTime?> GetLastWriteTimeAsync(string path, CancellationToken ct = default);
    Task SetLastWriteTimeAsync(string path, DateTime lastWriteTimeUtc, CancellationToken ct = default);

        /// <summary>
        /// <paramref name="offset"/> 바이트부터 원격 파일을 읽어 <paramref name="destination"/>에 쓴다.
        /// destination은 해당 오프셋에 이어 쓸 수 있게 호출자가 준비한다.
        /// progress는 offset을 포함한 누적 바이트를 보고한다.
        /// </summary>
        Task DownloadRangeAsync(
            string remotePath,
            Stream destination,
            long offset,
            IProgress<long>? progress,
            CancellationToken ct = default);

        /// <summary>
        /// 로컬 <paramref name="source"/>의 <paramref name="offset"/> 바이트부터 원격 파일에 이어 쓴다.
        /// 원격 파일이 offset보다 짧으면 새로 만들고, 길면 그 지점부터 덮어쓴다.
        /// progress는 offset을 포함한 누적 바이트를 보고한다.
        /// </summary>
        Task UploadRangeAsync(
            string remotePath,
            Stream source,
            long offset,
            IProgress<long>? progress,
            CancellationToken ct = default);

        /// <summary>
        /// 완료된 임시 원격 파일을 최종 경로로 원자적으로 교체한다.
        /// 대상이 이미 있으면 덮어쓴다.
        /// </summary>
        Task ReplaceRemoteFileAsync(
            string sourcePath,
            string destinationPath,
            CancellationToken ct = default);
    }
}
