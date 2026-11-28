using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Span.Services;

namespace Span.Tests.Services
{
    [TestClass]
    public class RemoteConnectionLockTests
    {
        [TestMethod]
        public void GetConnectionKey_IgnoresPathButKeepsUserHostAndPort()
        {
            string a = RemoteConnectionLock.GetConnectionKey("sftp://alice@example.com:22/home/a.txt");
            string b = RemoteConnectionLock.GetConnectionKey("sftp://alice@example.com:22/var/b.txt");
            string c = RemoteConnectionLock.GetConnectionKey("sftp://alice@example.com:2222/var/b.txt");

            Assert.AreEqual(a, b);
            Assert.AreNotEqual(a, c);
        }

        [TestMethod]
        public async Task AcquireManyAsync_DeduplicatesSameConnection()
        {
            string one = "sftp://locktest@example.com:22/a/one.txt";
            string two = "sftp://locktest@example.com:22/b/two.txt";

            var gates = await RemoteConnectionLock.AcquireManyAsync(
                new[] { one, two }, default);

            try
            {
                Assert.AreEqual(1, gates.Count,
                    "같은 서버의 경로 두 개는 하나의 연결 잠금으로 처리되어야 한다.");
            }
            finally
            {
                RemoteConnectionLock.ReleaseMany(gates);
            }
        }

        [TestMethod]
        public async Task AcquireManyAsync_SameConnectionIsSerialized()
        {
            string path = "sftp://locktest2@example.com:22/file.txt";
            var first = await RemoteConnectionLock.AcquireAsync(path, default);
            bool secondEntered = false;

            var secondTask = Task.Run(async () =>
            {
                var second = await RemoteConnectionLock.AcquireAsync(path, default);
                try
                {
                    secondEntered = true;
                }
                finally
                {
                    RemoteConnectionLock.Release(second);
                }
            });

            await Task.Delay(100);
            Assert.IsFalse(secondEntered, "첫 잠금이 풀리기 전에 두 번째 작업이 들어가면 안 된다.");

            RemoteConnectionLock.Release(first);
            await secondTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(secondEntered);
        }

        [TestMethod]
        public async Task AcquireManyAsync_OverlappingRequests_DoNotDeadlock()
        {
            string a = "sftp://locka@example.com:22/a";
            string b = "sftp://lockb@example.com:22/b";

            var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
            {
                var paths = i % 2 == 0 ? new[] { a, b } : new[] { b, a };
                var gates = await RemoteConnectionLock.AcquireManyAsync(paths, default);
                try
                {
                    await Task.Yield();
                }
                finally
                {
                    RemoteConnectionLock.ReleaseMany(gates);
                }
            })).ToArray();

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
