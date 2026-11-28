using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Span.Services
{
    /// <summary>
    /// FTP/SFTP 프로바이더는 서버 연결 하나를 공유하므로, 같은 서버에 대한
    /// 전송/다운로드/업로드를 연결 단위로 직렬화한다.
    /// 전송 큐와 원격 파일 열기(Direct Edit)가 같은 잠금을 사용한다.
    /// </summary>
    internal static class RemoteConnectionLock
    {
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
            new(StringComparer.OrdinalIgnoreCase);

        public static async Task<SemaphoreSlim> AcquireAsync(string path, CancellationToken ct)
        {
            var gate = Gates.GetOrAdd(KeyFor(path), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            return gate;
        }

        /// <summary>
        /// 여러 연결을 잠글 때는 키를 정렬해 교착 상태를 피한다.
        /// </summary>
        public static async Task<List<SemaphoreSlim>> AcquireManyAsync(
            IEnumerable<string> paths,
            CancellationToken ct)
        {
            var keys = paths
                .Where(p => !string.IsNullOrEmpty(p))
                .Select(KeyFor)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var acquired = new List<SemaphoreSlim>(keys.Count);
            try
            {
                foreach (var key in keys)
                {
                    var gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    acquired.Add(gate);
                }

                return acquired;
            }
            catch
            {
                ReleaseMany(acquired);
                throw;
            }
        }

        public static void Release(SemaphoreSlim gate)
        {
            gate.Release();
        }

        public static void ReleaseMany(IReadOnlyList<SemaphoreSlim> gates)
        {
            for (int i = gates.Count - 1; i >= 0; i--)
                gates[i].Release();
        }

        /// <summary>스케줄러가 같은 서버의 작업을 동시에 시작하지 않도록 키를 노출한다.</summary>
        internal static string GetConnectionKey(string path) => KeyFor(path);

        private static string KeyFor(string path)
        {
            var prefix = FileSystemRouter.GetUriPrefix(path);
            return string.IsNullOrEmpty(prefix) ? path : prefix;
        }
    }
}
