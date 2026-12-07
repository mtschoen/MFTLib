using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;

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
        options ??= new BrokerTestHarnessOptions { TimeProvider = new FakeTimeProvider() };
        _resources = ScriptedBrokerResources.Create(options.TimeProvider);
        Handle = BrokerTestHarness.Start(host, _resources, options, wrapClientStream, wrapConnector);
    }

    public InProcessBrokerHandle Handle { get; }

    public BrokerProcess Process => Handle.Process;

    public TestBlockSections Sections => _resources.Sections;

    public async ValueTask DisposeAsync() =>
        await Handle.DisposeAsync().AsTask().WaitAsync(TestTimeouts.HangGuard);
}
