using Span.Services;

namespace Span.Tests.Services;

[TestClass]
public class MillerRootHelperTests
{
    [TestMethod]
    public void LocalContainment_Works()
    {
        Assert.IsTrue(MillerRootHelper.IsLocalPathWithin(@"D:\Projects\app", @"D:\Projects"));
        Assert.IsTrue(MillerRootHelper.IsLocalPathWithin(@"D:\Projects", @"D:\Projects"));
        Assert.IsTrue(MillerRootHelper.IsLocalPathWithin(@"d:\projects\APP", @"D:\Projects"));
        Assert.IsFalse(MillerRootHelper.IsLocalPathWithin(@"D:\Other", @"D:\Projects"));
        Assert.IsFalse(MillerRootHelper.IsLocalPathWithin(@"D:\Projects2", @"D:\Projects"));
    }

    [TestMethod]
    public void RemoteContainment_Works()
    {
        const string root = "sftp://alice@example.com:22/home/alice";
        Assert.IsTrue(MillerRootHelper.IsRemotePathWithin(
            "sftp://alice@example.com:22/home/alice/app", root));
        Assert.IsTrue(MillerRootHelper.IsRemotePathWithin(root, root));
        Assert.IsTrue(MillerRootHelper.IsRemotePathWithin(
            "sftp://alice@example.com:22/home/alice2", root) == false);
        Assert.IsFalse(MillerRootHelper.IsRemotePathWithin(
            "sftp://bob@example.com:22/home/alice/app", root));
    }

    [TestMethod]
    public void RemoteParentAndNormalization()
    {
        Assert.AreEqual("/", MillerRootHelper.NormalizeRemoteDir(""));
        Assert.AreEqual("/home/alice", MillerRootHelper.NormalizeRemoteDir("/home/alice/"));
        Assert.AreEqual("sftp://alice@example.com:22/home",
            MillerRootHelper.GetParentPath("sftp://alice@example.com:22/home/alice"));
        Assert.IsNull(MillerRootHelper.GetParentPath("sftp://alice@example.com:22/"));
    }

    [TestMethod]
    public void LocalParent_Works()
    {
        Assert.AreEqual(@"D:\", MillerRootHelper.GetParentPath(@"D:\Projects"));
        Assert.IsNull(MillerRootHelper.GetParentPath(@"D:\"));
    }

    [TestMethod]
    public void PathsEqual_HandlesLocalAndRemote()
    {
        Assert.IsTrue(MillerRootHelper.PathsEqual(@"D:\Projects\", @"d:\projects"));
        Assert.IsTrue(MillerRootHelper.PathsEqual(
            "sftp://alice@example.com:22/home/alice/",
            "sftp://alice@example.com:22/home/alice"));
        Assert.IsFalse(MillerRootHelper.PathsEqual(
            "sftp://alice@example.com:22/Home/alice",
            "sftp://alice@example.com:22/home/alice"));
    }
}
