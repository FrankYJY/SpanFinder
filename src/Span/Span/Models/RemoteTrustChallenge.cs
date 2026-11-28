using System;

namespace Span.Models
{
    /// <summary>원격 서버 신뢰 확인이 필요한 종류.</summary>
    public enum RemoteTrustKind
    {
        SshHostKey,
        TlsCertificate
    }

    /// <summary>
    /// SFTP 호스트 키 또는 FTPS 인증서가 저장된 값과 다르거나 처음 보이는 경우,
    /// 사용자에게 보여줄 지문/주체 정보.
    /// </summary>
    public sealed class RemoteTrustChallenge
    {
        public RemoteTrustKind Kind { get; init; }
        public string Host { get; init; } = string.Empty;
        public int Port { get; init; }
        public string Fingerprint { get; init; } = string.Empty;
        public string? Subject { get; init; }
        public bool IsChanged { get; init; }
        public string? PreviousFingerprint { get; init; }
    }
}
