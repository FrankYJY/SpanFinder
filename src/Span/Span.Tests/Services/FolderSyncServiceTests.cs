using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Span.Services;

namespace Span.Tests.Services
{
    [TestClass]
    public class FolderSyncServiceTests
    {
        private string _root = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "SpanSyncTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        [TestMethod]
        public async Task BuildPlan_CopiesMissingAndNewerFiles_SkipsIdenticalAndDestinationNewer()
        {
            string source = Path.Combine(_root, "source");
            string destination = Path.Combine(_root, "destination");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);
            Directory.CreateDirectory(Path.Combine(source, "nested"));
            Directory.CreateDirectory(Path.Combine(destination, "nested"));

            // 1) source only
            WriteFile(source, "only-source.txt", "source-only", DateTime.UtcNow.AddMinutes(-10));

            // 2) identical (same size + same mtime)
            var sameTime = DateTime.UtcNow.AddMinutes(-20);
            WriteFile(source, "same.txt", "same", sameTime);
            WriteFile(destination, "same.txt", "same", sameTime);

            // 3) source newer, same size
            WriteFile(source, "newer.txt", "new!", DateTime.UtcNow.AddMinutes(-1));
            WriteFile(destination, "newer.txt", "old!", DateTime.UtcNow.AddHours(-2));

            // 4) destination newer -> skip
            WriteFile(source, "dest-newer.txt", "old!", DateTime.UtcNow.AddHours(-2));
            WriteFile(destination, "dest-newer.txt", "new!", DateTime.UtcNow.AddMinutes(-1));

            // 5) nested relative paths must be preserved
            WriteFile(source, Path.Combine("nested", "child.txt"), "child", DateTime.UtcNow);

            var service = new FolderSyncService(new FileSystemRouter());
            var plan = await service.BuildPlanAsync(source, destination);

            Assert.AreEqual(5, plan.TotalSourceFiles);
            Assert.AreEqual(1, plan.IdenticalCount);
            Assert.AreEqual(1, plan.DestinationNewerCount);
            Assert.AreEqual(0, plan.Errors.Count);

            var relative = plan.FilesToCopy.Select(f => f.RelativePath).ToList();
            CollectionAssert.Contains(relative, "only-source.txt");
            CollectionAssert.Contains(relative, "newer.txt");
            CollectionAssert.Contains(relative, "nested/child.txt");
            CollectionAssert.DoesNotContain(relative, "same.txt");
            CollectionAssert.DoesNotContain(relative, "dest-newer.txt");

            var nested = plan.FilesToCopy.Single(f => f.RelativePath == "nested/child.txt");
            Assert.AreEqual(
                Path.Combine(destination, "nested", "child.txt"),
                nested.DestinationPath);
            Assert.IsTrue(plan.TotalBytes > 0);
        }

        [TestMethod]
        public async Task BuildPlan_SameSizeDifferentTime_CopiesWhenSourceNewer()
        {
            string source = Path.Combine(_root, "s");
            string destination = Path.Combine(_root, "d");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);

            WriteFile(source, "a.txt", "abcd", DateTime.UtcNow);
            WriteFile(destination, "a.txt", "wxyz", DateTime.UtcNow.AddMinutes(-5));

            var service = new FolderSyncService(new FileSystemRouter());
            var plan = await service.BuildPlanAsync(source, destination);

            Assert.AreEqual(1, plan.FilesToCopy.Count);
            Assert.AreEqual(0, plan.IdenticalCount);
        }

        [TestMethod]
        public async Task BuildPlan_DestinationInsideSource_Throws()
        {
            string source = Path.Combine(_root, "src");
            string destination = Path.Combine(source, "sub");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);

            var service = new FolderSyncService(new FileSystemRouter());

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => service.BuildPlanAsync(source, destination));
        }

        [TestMethod]
        public async Task BuildPlan_TwoWay_CopiesNewerInBothDirections()
        {
            string source = Path.Combine(_root, "two-src");
            string destination = Path.Combine(_root, "two-dst");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);

            // source newer → destination
            WriteFile(source, "forward.txt", "new", DateTime.UtcNow);
            WriteFile(destination, "forward.txt", "old", DateTime.UtcNow.AddHours(-1));

            // destination newer → source
            WriteFile(source, "reverse.txt", "old", DateTime.UtcNow.AddHours(-1));
            WriteFile(destination, "reverse.txt", "new", DateTime.UtcNow);

            // only source
            WriteFile(source, "only-src.txt", "s", DateTime.UtcNow);
            // only destination
            WriteFile(destination, "only-dst.txt", "d", DateTime.UtcNow);

            var sameTime = DateTime.UtcNow.AddMinutes(-30);
            WriteFile(source, "same.txt", "same", sameTime);
            WriteFile(destination, "same.txt", "same", sameTime);

            var service = new FolderSyncService(new FileSystemRouter());
            var plan = await service.BuildPlanAsync(source, destination, default, twoWay: true);

            Assert.IsTrue(plan.TwoWay);
            Assert.AreEqual(4, plan.FilesToCopy.Count);
            Assert.AreEqual(1, plan.IdenticalCount);

            var forward = plan.FilesToCopy.Single(f => f.RelativePath == "forward.txt");
            Assert.IsFalse(forward.IsReverse);
            Assert.AreEqual(
                Path.Combine(destination, "forward.txt"), forward.DestinationPath);

            var reverse = plan.FilesToCopy.Single(f => f.RelativePath == "reverse.txt");
            Assert.IsTrue(reverse.IsReverse);
            Assert.AreEqual(Path.Combine(source, "reverse.txt"), reverse.DestinationPath);

            Assert.IsTrue(plan.FilesToCopy.Single(f => f.RelativePath == "only-dst.txt").IsReverse);
            Assert.IsFalse(plan.FilesToCopy.Single(f => f.RelativePath == "only-src.txt").IsReverse);
        }

        [TestMethod]
        public async Task BuildPlan_CollectDeletions_ListsDestinationOnlyFiles()
        {
            string source = Path.Combine(_root, "mirror-src");
            string destination = Path.Combine(_root, "mirror-dst");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);

            WriteFile(source, "keep.txt", "k", DateTime.UtcNow);
            WriteFile(destination, "keep.txt", "k", DateTime.UtcNow);
            WriteFile(destination, "extra.txt", "x", DateTime.UtcNow);

            var service = new FolderSyncService(new FileSystemRouter());
            var plan = await service.BuildPlanAsync(
                source, destination, default, collectDeletions: true);

            Assert.AreEqual(0, plan.FilesToCopy.Count);
            CollectionAssert.Contains(
                plan.FilesToDelete.Select(f => f.RelativePath).ToList(), "extra.txt");
            Assert.AreEqual(Path.Combine(destination, "extra.txt"), plan.FilesToDelete[0].Path);
        }

        [TestMethod]
        public async Task BuildPlan_EmptyDestination_CopiesEverything()
        {
            string source = Path.Combine(_root, "src2");
            string destination = Path.Combine(_root, "dst2");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);

            WriteFile(source, "one.txt", "1", DateTime.UtcNow);
            WriteFile(source, "two.txt", "22", DateTime.UtcNow);

            var service = new FolderSyncService(new FileSystemRouter());
            var plan = await service.BuildPlanAsync(source, destination);

            Assert.AreEqual(2, plan.FilesToCopy.Count);
            Assert.AreEqual(0, plan.IdenticalCount);
            Assert.AreEqual(0, plan.DestinationNewerCount);
            Assert.AreEqual(3, plan.TotalBytes);
        }

        private static void WriteFile(string root, string relative, string content, DateTime mtimeUtc)
        {
            string path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, mtimeUtc);
        }
    }
}
