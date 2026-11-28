using System;
using Span.Models;

namespace Span.Services
{
    /// <summary>
    /// 서버가 제시한 호스트 키/인증서를 아직 신뢰하지 않아 연결을 중단했음을 알린다.
    /// UI는 Challenge의 지문을 사용자에게 보여주고, 수락 시 ConnectionInfo의
    /// TrustedHostKeyFingerprint / TrustedCertThumbprint를 갱신한 뒤 다시 연결한다.
    /// </summary>
    public sealed class RemoteTrustRequiredException : Exception
    {
        public RemoteTrustRequiredException(RemoteTrustChallenge challenge)
            : base("The remote server identity is not trusted yet.")
        {
            Challenge = challenge ?? throw new ArgumentNullException(nameof(challenge));
        }

        public RemoteTrustChallenge Challenge { get; }
    }
}
