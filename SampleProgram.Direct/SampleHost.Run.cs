using MFTLib;
using MFTLib.Index;

namespace SampleProgram.Direct;

// The Direct sample reads an MFT in this process, with no broker and no watch: the live volume of an elevated run
// or a saved $MFT file. It never caches, so every verb scans.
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
        if (IsExcludeDefender(arguments))
        {
            return RunExcludeDefender(arguments);
        }

        if (!DirectArguments.TryParse(arguments, out var parsed, out var error))
        {
            _output.WriteLine(error);
            _output.WriteLine(DirectArguments.Usage);
            return 2;
        }

        var need = parsed.RequiresElevation && OperatingSystem.IsWindows() ? ElevationNeed.SelfElevate : ElevationNeed.None;
        return RunWithElevation(arguments, need, () => RunVerb(parsed));
    }

    // The console entry point has no synchronization context, so blocking here cannot deadlock.
    int RunVerb(DirectArguments parsed)
    {
        try
        {
            // aislop-ignore-next-line csharp-sync-over-async -- the console entry point has no synchronization context, so blocking cannot deadlock
            return RunVerbAsync(parsed, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            WriteFailure("Error: ", exception);
            return 1;
        }
    }

    /// <summary>The scan options a local source gets: freed records are kept only when the query will show them.</summary>
    internal static MftScanOptions ScanOptions(DirectArguments parsed) => new() { IncludeFreed = parsed.IncludeFreed };

    static MftIndexSource CreateSourceNative(DirectArguments parsed)
    {
        return parsed.Source is SourceKind.Dump
            ? MftIndexSources.FromMftDumpFile(parsed.DumpFile ?? throw new ArgumentException("A dump source needs a dump file."), char.ToUpperInvariant(parsed.Drive[0]))
            : MftIndexSources.FromLocalVolumes(ScanOptions(parsed));
    }

    // The Direct sample demonstrates MFT scans, so it asks for MftOnly and never walks.
    async Task<FileIndex> OpenIndexAsync(MftIndexSource source, RootKey? root, CancellationToken cancellationToken)
    {
        var options = new FileIndexOptions
        {
            MftSource = source,
            ScanProgress = new PhaseReporter(_output)
        };
        if (root is { } rootKey)
        {
            await _output.WriteLineAsync($"Indexing {rootKey}.").ConfigureAwait(false);
            options = options with
            {
                Root = rootKey,
                Producer = ProducerSelection.MftOnly,
                CacheMode = CacheMode.Disabled
            };
        }

        options = _prepareOptions(options);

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
