using System.IO.Pipes;
using System.Text;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>The pipe-name helpers keep Linux live-pipe fixtures inside the Unix socket path budget under nested isolated temp roots.</summary>
[TestClass]
public sealed class PipeNamesTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public async Task UniqueLocal_UnderAnEightyByteTempRoot_ServesARealConnection()
    {
        await WithTempRootAsync(80, async root =>
        {
            var pipeName = PipeNames.UniqueLocal("mftlib-pipe-names-test", root);
            await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var accepted = server.WaitForConnectionAsync(TestContext.CancellationToken);
            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(TestContext.CancellationToken);
            await accepted;

            Assert.IsTrue(client.IsConnected);
        });
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OverBudgetTempRoot_FailsInSetupWithTheLimitNamed(bool local)
    {
        await WithTempRootAsync(120, root =>
        {
            var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
                _ = local ? PipeNames.UniqueLocal("mftlib-pipe-names-test", root) : PipeNames.Unique("mftlib-pipe-names-test", root));
            Assert.Contains($"limit is {PipeNames.UnixSocketPathBudget}", failure.Message);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public void BrokerFrameName_OverBudgetTempRoot_ThrowsWithTheMeasuredBudget()
    {
        var root = "/" + new string('x', 83);
        var failure = Assert.ThrowsExactly<InvalidOperationException>(
            () => PipeNames.RequireBrokerFrameWithinBudget(root));
        Assert.Contains("is 108 bytes against the 107-byte budget", failure.Message);
        Assert.Contains("temp root is 84 bytes and may be at most 83", failure.Message);
        Assert.Contains("Shorten TMPDIR.", failure.Message);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [TestCategory("OsSpecific")]
    public void BrokerFrameName_TempRootAtTheLimit_PassesBudgetCheck()
    {
        var root = "/" + new string('x', 82);
        PipeNames.RequireBrokerFrameWithinBudget(root);
    }

    [TestMethod]
    public void UniqueBrokerFrame_ProducesValidBrokerFramePipeName()
    {
        var name = PipeNames.UniqueBrokerFrame(OperatingSystem.IsLinux() ? "/tmp" : null);
        Assert.AreEqual(name, new OpenChannelFrame(1, 'C', name).RequirePipeName());
    }

    static async Task WithTempRootAsync(int length, Func<string, Task> body)
    {
        var outer = Path.Combine(Path.GetTempPath(), "pn" + Convert.ToHexStringLower(Guid.NewGuid().ToByteArray(), 0, 4));
        var outerBytes = Encoding.UTF8.GetByteCount(outer);
        if (length - outerBytes < 2)
        {
            Assert.Inconclusive($"The ambient temp root is already {outerBytes} bytes; a {length}-byte root cannot nest under it.");
        }

        var root = outer;
        var rootBytes = outerBytes;
        while (length - rootBytes > 14)
        {
            root = Path.Combine(root, new string('x', 12));
            rootBytes = Encoding.UTF8.GetByteCount(root);
        }

        root = Path.Combine(root, new string('x', length - rootBytes - 1));
        Assert.AreEqual(length, Encoding.UTF8.GetByteCount(root));

        Directory.CreateDirectory(root);
        try
        {
            await body(root);
        }
        finally
        {
            Directory.Delete(outer, true);
        }
    }
}
