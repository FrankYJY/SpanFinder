using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Span.Models;
using Span.Services;

namespace Span.Tests.Integration
{
    /// <summary>
    /// 실제 SFTP/FTP/FTPS 서버에 대한 공급자 수준 통합 테스트.
    /// 엔드포인트는 아래 환경 변수로 지정한다(없으면 Inconclusive로 스킵):
    ///   SPAN_TEST_SFTP_HOST / PORT / USER / PASSWORD
    ///   SPAN_TEST_FTP_HOST  / PORT / USER / PASSWORD
    ///   SPAN_TEST_FTPS_HOST / PORT / USER / PASSWORD
    /// FTPS는 Explicit 모드를 기본으로 검증한다(IMPLICIT=1이면 Implicit).
    /// 테스트는 원격 루트 아래 고유 폴더만 만들고 마지막에 삭제한다.
    /// </summary>
    [TestClass]
    public class RemoteProviderIntegrationTests
    {
        [TestMethod]
        public async Task Sftp_UploadResumeReplaceDownloadAndDelete()
        {
            var (host, port, user, password) = RequireEnv("SPAN_TEST_SFTP");
            string basePath = Environment.GetEnvironmentVariable("SPAN_TEST_SFTP_BASE_PATH") ?? "/";
            string? keyPath = Environment.GetEnvironmentVariable("SPAN_TEST_SFTP_KEY");
            var info = new ConnectionInfo
            {
                Protocol = RemoteProtocol.SFTP,
                Host = host,
                Port = port,
                Username = user,
                RemotePath = basePath,
                AuthMethod = string.IsNullOrEmpty(keyPath)
                    ? AuthMethod.Password
                    : AuthMethod.SshKey,
                SshKeyPath = string.IsNullOrEmpty(keyPath) ? null : keyPath
            };

            var provider = await ConnectSftpWithTrustAsync(
                info, string.IsNullOrEmpty(keyPath) ? password : "");
            try
            {
                await ExerciseProviderAsync(provider, basePath);
            }
            finally
            {
                provider.Dispose();
            }
        }

        [TestMethod]
        public async Task Ftp_UploadResumeReplaceDownloadAndDelete()
        {
            var (host, port, user, password) = RequireEnv("SPAN_TEST_FTP");
            string basePath = Environment.GetEnvironmentVariable("SPAN_TEST_FTP_BASE_PATH") ?? "/";
            var info = new ConnectionInfo
            {
                Protocol = RemoteProtocol.FTP,
                Host = host,
                Port = port,
                Username = user,
                RemotePath = basePath
            };

            var provider = new FtpProvider();
            try
            {
                await provider.ConnectAsync(info, password);
                await ExerciseProviderAsync(provider, basePath);
            }
            finally
            {
                await provider.DisposeAsync();
            }
        }

        [TestMethod]
        public async Task Ftps_UploadResumeReplaceDownloadAndDelete()
        {
            var (host, port, user, password) = RequireEnv("SPAN_TEST_FTPS");
            string basePath = Environment.GetEnvironmentVariable("SPAN_TEST_FTPS_BASE_PATH") ?? "/";
            var info = new ConnectionInfo
            {
                Protocol = RemoteProtocol.FTPS,
                Host = host,
                Port = port,
                Username = user,
                RemotePath = basePath,
                FtpsMode = Environment.GetEnvironmentVariable("SPAN_TEST_FTPS_IMPLICIT") == "1"
                    ? FtpsEncryptionMode.Implicit
                    : FtpsEncryptionMode.Explicit
            };

            // Allow a test harness to pre-trust the test certificate so that the
            // implicit-TLS handshake can be exercised without the first-use challenge.
            string? thumbprint = Environment.GetEnvironmentVariable("SPAN_TEST_FTPS_THUMBPRINT");
            if (!string.IsNullOrWhiteSpace(thumbprint))
                info.TrustedCertThumbprint = thumbprint.Replace(":", "").Trim();

            var provider = await ConnectFtpWithTrustAsync(info, password);
            try
            {
                await ExerciseProviderAsync(provider, basePath);
            }
            finally
            {
                await provider.DisposeAsync();
            }
        }

        private static async Task ExerciseProviderAsync(
            IFileSystemProvider provider,
            string basePath)
        {
            var resumable = provider as IResumableFileTransferProvider;
            Assert.IsNotNull(resumable, "Provider must implement IResumableFileTransferProvider.");
            var resume = resumable!;

            string root = basePath.TrimEnd('/');
            string dir = $"{root}/span-it-{Guid.NewGuid():N}";
            string file = dir + "/sample.txt";
            string temp = dir + "/sample.tmp";
            string download = dir + "/download.txt";

            try
            {
                await provider.CreateDirectoryAsync(dir);

                var payload = Encoding.UTF8.GetBytes("Hello world");
                await using (var source = new MemoryStream(payload))
                    await provider.WriteAsync(file, source);

                Assert.IsTrue(await provider.ExistsAsync(file));
                Assert.AreEqual(payload.Length, await resume.GetFileSizeAsync(file));

                // Resume: full source, start at remote length (FTP uses remote size).
                var appended = Encoding.UTF8.GetBytes("Hello world world");
                await using (var source = new MemoryStream(appended))
                    await resume.UploadRangeAsync(file, source, payload.Length, null);

                Assert.AreEqual(appended.Length, await resume.GetFileSizeAsync(file));

                // Range download from offset 6 should return "world world".
                await using (var destination = new MemoryStream())
                {
                    await resume.DownloadRangeAsync(file, destination, 6, null);
                    string tail = Encoding.UTF8.GetString(destination.ToArray());
                    Assert.AreEqual("world world", tail);
                }

                // Full download via OpenReadAsync.
                await using (var stream = await provider.OpenReadAsync(file))
                await using (var destination = new MemoryStream())
                {
                    await stream.CopyToAsync(destination);
                    Assert.AreEqual(appended.Length, destination.Length);
                }

                // Atomic replace: upload temp, replace final, verify size.
                await using (var source = new MemoryStream(Encoding.UTF8.GetBytes("replacement")))
                    await provider.WriteAsync(temp, source);
                await resume.ReplaceRemoteFileAsync(temp, download);
                Assert.IsTrue(await provider.ExistsAsync(download));
                Assert.AreEqual(11, await resume.GetFileSizeAsync(download));
                Assert.IsFalse(await provider.ExistsAsync(temp));

                // Modification time preservation (best effort; FTP servers vary).
                var target = DateTime.UtcNow.AddHours(-2);
                try
                {
                    await resume.SetLastWriteTimeAsync(file, target);
                    var actual = await resume.GetLastWriteTimeAsync(file);
                    if (actual.HasValue)
                        Assert.IsTrue(Math.Abs((actual.Value - target).TotalMinutes) < 3,
                            $"mtime mismatch: {actual:o} vs {target:o}");
                }
                catch (Exception)
                {
                    // 서버가 MFMT/SETSTAT을 지원하지 않으면 전송 실패로 보지 않는다.
                }

                await provider.DeleteAsync(download, recursive: false);
                await provider.DeleteAsync(file, recursive: false);
                Assert.IsFalse(await provider.ExistsAsync(file));
            }
            finally
            {
                try { await provider.DeleteAsync(dir, recursive: true); } catch { }
            }
        }

        private static async Task<SftpProvider> ConnectSftpWithTrustAsync(
            ConnectionInfo info,
            string password)
        {
            var provider = new SftpProvider();
            try
            {
                await provider.ConnectAsync(info, password);
                return provider;
            }
            catch (RemoteTrustRequiredException ex)
            {
                provider.Dispose();
                info.TrustedHostKeyFingerprint = ex.Challenge.Fingerprint;
                var retry = new SftpProvider();
                await retry.ConnectAsync(info, password);
                return retry;
            }
        }

        private static async Task<FtpProvider> ConnectFtpWithTrustAsync(
            ConnectionInfo info,
            string password)
        {
            var provider = new FtpProvider();
            try
            {
                await provider.ConnectAsync(info, password);
                return provider;
            }
            catch (RemoteTrustRequiredException ex)
            {
                await provider.DisposeAsync();
                info.TrustedCertThumbprint = ex.Challenge.Fingerprint;
                var retry = new FtpProvider();
                await retry.ConnectAsync(info, password);
                return retry;
            }
        }

        private static (string host, int port, string user, string password) RequireEnv(
            string prefix)
        {
            string? host = Environment.GetEnvironmentVariable(prefix + "_HOST");
            string? portText = Environment.GetEnvironmentVariable(prefix + "_PORT");
            string? user = Environment.GetEnvironmentVariable(prefix + "_USER");
            string? password = Environment.GetEnvironmentVariable(prefix + "_PASSWORD");

            int port = 0;
            if (string.IsNullOrWhiteSpace(host) ||
                string.IsNullOrWhiteSpace(portText) ||
                !int.TryParse(portText, out port) ||
                string.IsNullOrWhiteSpace(user) ||
                password == null)
            {
                Assert.Inconclusive(
                    $"{prefix}_* environment variables are not configured. " +
                    "Start a test server or use tools/remote-test-servers.");
            }

            return (host!, port, user!, password!);
        }
    }
}
