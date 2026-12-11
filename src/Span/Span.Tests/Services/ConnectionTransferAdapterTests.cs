using System.Text;
using Span.Models;
using Span.Services.ConnectionTransfer;
using Span.Services.ConnectionTransfer.Adapters;

namespace Span.Tests.Services;

[TestClass]
public class ConnectionTransferAdapterTests
{
    private string _dir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "span-transfer-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static TransferConnection Sample(
        string name = "Web",
        RemoteProtocol protocol = RemoteProtocol.SFTP,
        string host = "example.com",
        int port = 22)
    {
        return new TransferConnection
        {
            Connection = new ConnectionInfo
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = name,
                Protocol = protocol,
                Host = host,
                Port = port,
                Username = "alice",
                RemotePath = "/home/alice",
                DefaultLocalPath = @"C:\Temp",
                DefaultRemotePath = "/home/alice"
            },
            Password = "secret",
            GroupPath = "Production/Web"
        };
    }

    [TestMethod]
    public void SmartTextReader_DecodesGbkChinese_WhenSystemIsWestern()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding(936).GetBytes("[SessionInfo]\nName=服务器\n");
        var text = SmartTextReader.DecodeBytes(bytes, 1252);
        StringAssert.Contains(text, "服务器");
    }

    [TestMethod]
    public async Task Xftp_Import_GbkChineseName_IsPreserved()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var input = Path.Combine(_dir, "zh.xfp");
        var content = """
            [SessionInfo]
            Name=模型转化编译
            [Connection]
            Host=example.com
            Protocol=1
            Port=22
            UserName=alice
            """;
        File.WriteAllBytes(input, Encoding.GetEncoding(936).GetBytes(content));

        var preview = await new XftpAdapter().ImportAsync(input, null);
        Assert.AreEqual(1, preview.Connections.Count);
        Assert.AreEqual("模型转化编译", preview.Connections[0].Connection.DisplayName);
    }

    [TestMethod]
    public async Task Xftp_RoundTrip_ParsesConnectionAndInitialFolder()
    {
        var input = Path.Combine(_dir, "web.xfp");
        var content = """
            [SessionInfo]
            Name=Web
            [Connection]
            Host=example.com
            Protocol=1
            Port=2222
            UserName=alice
            Password=encrypted
            [InitialFolder]
            Local=C:\Temp
            Remote=/home/alice
            """;
        File.WriteAllText(input, content, Encoding.Unicode);

        var adapter = new XftpAdapter();
        var preview = await adapter.ImportAsync(input, null);

        Assert.AreEqual(1, preview.Connections.Count);
        var conn = preview.Connections[0].Connection;
        Assert.AreEqual("example.com", conn.Host);
        Assert.AreEqual(2222, conn.Port);
        Assert.AreEqual(RemoteProtocol.SFTP, conn.Protocol);
        Assert.AreEqual("alice", conn.Username);
        Assert.AreEqual("/home/alice", conn.DefaultRemotePath);
        Assert.IsTrue(preview.Connections[0].Warnings.Count > 0);

        var exported = Path.Combine(_dir, "web.xts");
        await adapter.ExportAsync(exported, new[] { Sample() }, new TransferExportOptions());
        Assert.IsTrue(File.Exists(exported));

        var round = await adapter.ImportAsync(exported, null);
        Assert.AreEqual(1, round.Connections.Count);
        Assert.AreEqual("example.com", round.Connections[0].Connection.Host);
        Assert.IsNull(round.Connections[0].Password);
    }

    [TestMethod]
    public async Task MobaXterm_Import_ReadsSshSessionAndGroup()
    {
        var input = Path.Combine(_dir, "sessions.mxtsessions");
        var content = """
            [Bookmarks]
            SubRep=Production
            Web=#109#0%example.com%22%alice%secret%-1%-1%%%%%0%0%0%%1080%%0%0%1#MobaFont%10%0%0%0%15%236,236,236%30,30,30%180,180,192%0%-1%0%%xterm%-1%-1%_Std_Colors_0_%80%24%0%1%-1%<none>%%0#0# #-1
            """;
        File.WriteAllText(input, content, Encoding.UTF8);

        var adapter = new MobaXtermAdapter();
        var preview = await adapter.ImportAsync(input, null);

        Assert.AreEqual(1, preview.Connections.Count);
        var item = preview.Connections[0];
        Assert.AreEqual("example.com", item.Connection.Host);
        Assert.AreEqual(22, item.Connection.Port);
        Assert.AreEqual("alice", item.Connection.Username);
        Assert.AreEqual("secret", item.Password);
        Assert.AreEqual("Production", item.GroupPath);
    }

    [TestMethod]
    public async Task MobaXterm_RoundTrip_ExportsSessionWithoutPassword()
    {
        var adapter = new MobaXtermAdapter();
        var exported = Path.Combine(_dir, "out.mxtsessions");
        await adapter.ExportAsync(exported, new[] { Sample() }, new TransferExportOptions());

        Assert.IsTrue(File.Exists(exported));
        var preview = await adapter.ImportAsync(exported, null);
        Assert.AreEqual(1, preview.Connections.Count);
        Assert.AreEqual("example.com", preview.Connections[0].Connection.Host);
        Assert.IsNull(preview.Connections[0].Password);
    }

    [TestMethod]
    public async Task FileZilla_RoundTrip_Base64Password()
    {
        var input = Path.Combine(_dir, "filezilla.xml");
        var content = """
            <?xml version="1.0" encoding="UTF-8"?>
            <FileZilla3>
              <Servers>
                <Server>
                  <Host>example.com</Host>
                  <Port>22</Port>
                  <Protocol>1</Protocol>
                  <User>alice</User>
                  <Pass encoding="base64">c2VjcmV0</Pass>
                  <Name>Web</Name>
                  <LocalDir>C:\Temp</LocalDir>
                  <RemoteDir>/home/alice</RemoteDir>
                </Server>
              </Servers>
            </FileZilla3>
            """;
        File.WriteAllText(input, content, Encoding.UTF8);

        var adapter = new FileZillaAdapter();
        var preview = await adapter.ImportAsync(input, null);
        Assert.AreEqual(1, preview.Connections.Count);
        Assert.AreEqual("secret", preview.Connections[0].Password);
        Assert.AreEqual(RemoteProtocol.SFTP, preview.Connections[0].Connection.Protocol);

        var exported = Path.Combine(_dir, "out.xml");
        await adapter.ExportAsync(
            exported,
            new[] { Sample() },
            new TransferExportOptions { IncludePasswords = true });
        var round = await adapter.ImportAsync(exported, null);
        Assert.AreEqual(1, round.Connections.Count);
        Assert.AreEqual("secret", round.Connections[0].Password);
    }

    [TestMethod]
    public async Task WinScp_Import_RoundTrip()
    {
        var input = Path.Combine(_dir, "winscp.ini");
        var content = """
            [Sessions\Production\Web]
            HostName=example.com
            UserName=alice
            PortNumber=2222
            FSProtocol=1
            LocalDirectory=C:\Temp
            RemoteDirectory=/home/alice
            """;
        File.WriteAllText(input, content, Encoding.UTF8);

        var adapter = new WinScpAdapter();
        var preview = await adapter.ImportAsync(input, null);
        Assert.AreEqual(1, preview.Connections.Count);
        Assert.AreEqual("Production", preview.Connections[0].GroupPath);
        Assert.AreEqual(2222, preview.Connections[0].Connection.Port);

        var exported = Path.Combine(_dir, "out.ini");
        await adapter.ExportAsync(exported, new[] { Sample() }, new TransferExportOptions());
        var round = await adapter.ImportAsync(exported, null);
        Assert.AreEqual(1, round.Connections.Count);
        Assert.AreEqual("example.com", round.Connections[0].Connection.Host);
    }

    [TestMethod]
    public async Task Csv_RoundTrip_IncludesOptionalPassword()
    {
        var adapter = new CsvAdapter();
        var exported = Path.Combine(_dir, "out.csv");
        await adapter.ExportAsync(
            exported,
            new[] { Sample() },
            new TransferExportOptions { IncludePasswords = true });

        var preview = await adapter.ImportAsync(exported, null);
        Assert.AreEqual(1, preview.Connections.Count);
        Assert.AreEqual("example.com", preview.Connections[0].Connection.Host);
        Assert.AreEqual("secret", preview.Connections[0].Password);
        Assert.AreEqual("Production/Web", preview.Connections[0].GroupPath);
    }

    [TestMethod]
    public async Task SpanPackage_EncryptedRoundTrip_RequiresPassphrase()
    {
        var adapter = new SpanPackageAdapter();
        var exported = Path.Combine(_dir, "package.spanx");

        await adapter.ExportAsync(
            exported,
            new[] { Sample() },
            new TransferExportOptions
            {
                IncludePasswords = true,
                IncludeBookmarks = true,
                Passphrase = "correct horse"
            });

        await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => adapter.ImportAsync(exported, null));

        var preview = await adapter.ImportAsync(exported, "correct horse");
        Assert.AreEqual(1, preview.Connections.Count);
        Assert.AreEqual("example.com", preview.Connections[0].Connection.Host);
        Assert.AreEqual("secret", preview.Connections[0].Password);
        Assert.AreEqual("Production/Web", preview.Connections[0].GroupPath);
    }

    [TestMethod]
    public async Task PuTTY_ImportAndExport()
    {
        var input = Path.Combine(_dir, "putty.reg");
        var content = """
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\web]
            "HostName"="example.com"
            "UserName"="alice"
            "PortNumber"=dword:00000016
            "Protocol"="ssh"
            """;
        File.WriteAllText(input, content, new UnicodeEncoding(false, true));

        var adapter = new PuTTYAdapter();
        var preview = await adapter.ImportAsync(input, null);
        Assert.AreEqual(1, preview.Connections.Count);
        Assert.AreEqual("example.com", preview.Connections[0].Connection.Host);

        var exported = Path.Combine(_dir, "out.reg");
        await adapter.ExportAsync(exported, new[] { Sample() }, new TransferExportOptions());
        var round = await adapter.ImportAsync(exported, null);
        Assert.AreEqual(1, round.Connections.Count);
        Assert.AreEqual("example.com", round.Connections[0].Connection.Host);
    }
}
