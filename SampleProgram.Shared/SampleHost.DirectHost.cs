#if !SAMPLE_WATCH
using MFTLib.Index;

#if VOLUME_ACCURACY
namespace VolumeAccuracy;
#else
namespace SampleProgram.Direct;
#endif

// Shared host plumbing for Direct and VolumeAccuracy (both read an MFT in this process with no broker and redirect
// elevated output to output.log); Watch stays unelevated behind a broker with its own constructor and multi-root open.
partial class SampleHost
{
    TextWriter _output;
    readonly Func<FileIndexOptions, FileIndexOptions> _prepareOptions;

    internal SampleHost(TextWriter output, TextReader input, string outputDirectory, TimeProvider timeProvider,
        Func<FileIndexOptions, FileIndexOptions>? prepareOptions = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(input);
        _output = TextWriter.Synchronized(output);
        _input = input;
        _timeProvider = timeProvider;
        _prepareOptions = prepareOptions ?? (options => options);
        OutputLogPath = Path.Combine(Path.GetFullPath(outputDirectory), "output.log");
    }

    internal string OutputLogPath { get; }

    // The console entry point has no synchronization context, so blocking here cannot deadlock.
    int RunSynchronously(Func<CancellationToken, Task<int>> runAsync)
    {
        try
        {
            // aislop-ignore-next-line csharp-sync-over-async -- the console entry point has no synchronization context, so blocking cannot deadlock
            return runAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            WriteFailure("Error: ", exception);
            return 1;
        }
    }

    // Both Direct and VolumeAccuracy scan local volumes as uncached MftOnly indices and never walk inside the index.
    async Task<FileIndex> OpenIndexAsync(MftIndexSource source, RootKey root, CancellationToken cancellationToken)
    {
        await _output.WriteLineAsync($"Indexing {root}.").ConfigureAwait(false);
        return await OpenReadyIndexAsync(new FileIndexOptions
        {
            MftSource = source,
            ScanProgress = new PhaseReporter(_output),
            Root = root,
            Producer = ProducerSelection.MftOnly,
            CacheMode = CacheMode.Disabled
        }, cancellationToken).ConfigureAwait(false);
    }

    async Task<FileIndex> OpenReadyIndexAsync(FileIndexOptions options, CancellationToken cancellationToken)
    {
        var index = await FileIndex.OpenAsync(_prepareOptions(options), cancellationToken).ConfigureAwait(false);
        try
        {
            _ = RequireReadyBlock(index.Status);
            return index;
        }
        catch
        {
            await index.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
#endif
