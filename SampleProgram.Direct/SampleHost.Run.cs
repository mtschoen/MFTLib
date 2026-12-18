using MFTLib;
using MFTLib.Index;

namespace SampleProgram.Direct;

// The Direct sample reads an MFT in this process, with no broker and no watch: the live volume of an elevated run
// or a saved $MFT file. It never caches, so every verb scans.
partial class SampleHost
{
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
        return RunWithElevation(arguments, need, () => RunSynchronously(cancellationToken => RunVerbAsync(parsed, cancellationToken)));
    }

    /// <summary>The scan options a local source gets: freed records are kept only when the query will show them.</summary>
    internal static MftScanOptions ScanOptions(DirectArguments parsed) => new() { IncludeFreed = parsed.IncludeFreed };

    static MftIndexSource CreateSourceNative(DirectArguments parsed)
    {
        return parsed.Source is SourceKind.Dump
            ? MftIndexSources.FromMftDumpFile(parsed.DumpFile ?? throw new ArgumentException("A dump source needs a dump file."), parsed.Volume)
            : MftIndexSources.FromLocalVolumes(ScanOptions(parsed));
    }

    // A dump source rejects Root and cache options, so only local volumes use the shared MftOnly open.
    Task<FileIndex> OpenIndexAsync(MftIndexSource source, RootKey? root, CancellationToken cancellationToken)
    {
        return root is { } rootKey
            ? OpenIndexAsync(source, rootKey, cancellationToken)
            : OpenReadyIndexAsync(new FileIndexOptions
            {
                MftSource = source,
                ScanProgress = new PhaseReporter(_output)
            }, cancellationToken);
    }
}
