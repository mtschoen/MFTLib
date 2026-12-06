using MFTLib;
using MFTLib.Index;

namespace VolumeAccuracy;

// The accuracy check reads an MFT in this process, with no broker and no watch: the live volume of an elevated run.
// It never caches, so every run scans.
partial class SampleHost
{
    TextWriter _output;
    readonly Func<FileIndexOptions, FileIndexOptions> _prepareOptions;

    internal SampleHost(TextWriter output, TextReader input, string outputDirectory, TimeProvider? timeProvider = null,
        Func<FileIndexOptions, FileIndexOptions>? prepareOptions = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(input);
        _output = TextWriter.Synchronized(output);
        _input = input;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _prepareOptions = prepareOptions ?? (options => options);
        OutputLogPath = Path.Combine(Path.GetFullPath(outputDirectory), "output.log");
    }

    internal string OutputLogPath { get; }

    internal int Run(string[] arguments)
    {
        if (!VolumeAccuracyArguments.TryParse(arguments, out var parsed, out var error))
        {
            _output.WriteLine(error);
            _output.WriteLine(VolumeAccuracyArguments.Usage);
            return 2;
        }

        var need = OperatingSystem.IsWindows() ? ElevationNeed.SelfElevate : ElevationNeed.None;
        return RunWithElevation(arguments, need, () => RunCheck(parsed));
    }

    // The console entry point has no synchronization context, so blocking here cannot deadlock.
    int RunCheck(VolumeAccuracyArguments parsed)
    {
        try
        {
            var source = MftIndexSources.FromLocalVolumes(new MftScanOptions { IncludeFreed = parsed.IncludeFreed });
            // aislop-ignore-next-line csharp-sync-over-async -- the console entry point has no synchronization context, so blocking cannot deadlock
            return RunSourceAsync(parsed, source, new VolumeKey(parsed.Drive[0]), CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            WriteFailure("Error: ", exception);
            return 1;
        }
    }

    // The check compares MFT rows with a directory walk, so it asks for MftOnly and never walks inside the index.
    async Task<FileIndex> OpenIndexAsync(MftIndexSource source, RootKey root, CancellationToken cancellationToken)
    {
        await _output.WriteLineAsync($"Indexing {root}.").ConfigureAwait(false);
        var options = _prepareOptions(new FileIndexOptions
        {
            MftSource = source,
            ScanProgress = new PhaseReporter(_output),
            Root = root,
            Producer = ProducerSelection.MftOnly,
            CacheMode = CacheMode.Disabled
        });

        var index = await FileIndex.OpenAsync(options, cancellationToken).ConfigureAwait(false);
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
