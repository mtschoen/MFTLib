using MFTLib.NativeInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// Argument and edge outcomes of the small adapters between the native parse, the broker and the index.
[TestClass]
public sealed class SmallWrapperTests
{
    sealed class RecordingOperation : ISourceOperationReporter
    {
        public List<string> Steps { get; } = [];

        public void WaitingOnVolume() => Steps.Add("waiting");

        public void Processing(string stepName) => Steps.Add(stepName);
    }

    sealed class RecordingProgress : IProgress<BlockWriteProgress>
    {
        public List<BlockWriteProgress> Reports { get; } = [];

        public void Report(BlockWriteProgress value) => Reports.Add(value);
    }

    [TestMethod]
    public void DirectProgress_RefusesANullHandlerAndDeliversEachReportInOrderOnTheCallingThread()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new DirectProgress<int>(null!));
        var seen = new List<(int Value, int Thread)>();
        var progress = new DirectProgress<int>(value => seen.Add((value, Environment.CurrentManagedThreadId)));

        progress.Report(1);
        progress.Report(2);

        Assert.AreSequenceEqual(new[] { 1, 2 }, seen.Select(item => item.Value));
        Assert.IsTrue(seen.All(item => item.Thread == Environment.CurrentManagedThreadId));
    }

    [TestMethod]
    public void NativeMessageText_StopsAtTheFirstNullAndReadsAFullBufferWhole()
    {
        var terminated = new ushort[NativeMessageText.UnitCount];
        "boom".Select(character => (ushort)character).ToArray().CopyTo(terminated, 0);
        terminated[10] = 'x';
        var full = Enumerable.Repeat((ushort)'z', NativeMessageText.UnitCount).ToArray();

        Assert.AreEqual("boom", NativeMessageText.Read(terminated));
        Assert.AreEqual(new string('z', NativeMessageText.UnitCount), NativeMessageText.Read(full));
        Assert.AreEqual(string.Empty, NativeMessageText.Read(new ushort[NativeMessageText.UnitCount]));
    }

    [TestMethod]
    public void BrokerIndexWatchSource_RefusesANullConnection()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new BrokerIndexWatchSource(null!));
    }

    [TestMethod]
    public void CreateParse_WithNeitherDestinationNorOperation_ReportsNothingAtAll()
    {
        Assert.IsNull(MftBlockProgressAdapter.CreateParse(null, null));
    }

    [TestMethod]
    public void CreateParse_ReportsToWhicheverOfTheDestinationAndOperationExists()
    {
        var sample = new MftScanProgress(7, 20, TimeSpan.FromSeconds(1));
        var destination = new RecordingProgress();
        var operation = new RecordingOperation();

        MftBlockProgressAdapter.CreateParse(destination, null)!.Report(sample);
        MftBlockProgressAdapter.CreateParse(null, operation)!.Report(sample);
        MftBlockProgressAdapter.CreateParse(destination, operation)!.Report(sample);

        Assert.AreSequenceEqual(new[] { BlockWriteProgress.Scanning(7, 20), BlockWriteProgress.Scanning(7, 20) },
            destination.Reports);
        Assert.AreSequenceEqual(new[] { "MFT parse", "MFT parse" }, operation.Steps);
    }
}
