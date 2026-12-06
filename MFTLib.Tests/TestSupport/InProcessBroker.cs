using MFTLibTestExtensions;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A <see cref="BrokerProcess" /> connected to an in-process <see cref="JournalBrokerHost" />
///     through <see cref="BrokerTestHarness" />, with the client's block sections recorded so a
///     test can see which were released. The host's section writer writes into the section the
///     client created for the scan.
/// </summary>
sealed class InProcessBroker : IAsyncDisposable
{
    readonly ScriptedBrokerResources _resources;

    public InProcessBroker(JournalBrokerHost host, BrokerTestHarnessOptions? options = null,
        Func<string, Stream, Stream>? wrapClientStream = null,
        Func<BrokerChannelConnector, BrokerChannelConnector>? wrapConnector = null)
    {
        _resources = ScriptedBrokerResources.Create();
        Handle = BrokerTestHarness.Start(host, _resources,
            options ?? new BrokerTestHarnessOptions(), wrapClientStream, wrapConnector);
    }

    public InProcessBrokerHandle Handle { get; }

    public BrokerProcess Process => Handle.Process;

    public TestBlockSections Sections => _resources.Sections;

    public async ValueTask DisposeAsync() =>
        await Handle.DisposeAsync().AsTask().WaitAsync(TestTimeouts.HangGuard);
}
