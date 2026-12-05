using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     Builds an index block from an MFT dump file, in process and without a broker. Each attempt
///     opens the file once and takes the attempt's sizing and every record from that open file,
///     so one attempt cannot mix two files. A name-capacity retry opens the path again and may
///     build the final block from a replacement file. The block keeps the open file that produced
///     it for its inline content reads until it is released. It never touches the live volume that
///     shares the dump's drive letter: the
///     block carries a zero journal cursor and the request's volume serial.
///     Dump and local-volume scans share the process's parse-thread allocator; cancellation,
///     failure and completion release each request's registration.
/// </summary>
sealed class MftDumpBlockProducer
{
    readonly string _dumpFilePath;
    readonly TimeProvider _timeProvider;

    /// <summary>Builds a producer for one dump file.</summary>
    /// <param name="dumpFilePath">The full path of the dump, opened anew by each request.</param>
    /// <param name="timeProvider">Supplies the completion time stamped into the block.</param>
    internal MftDumpBlockProducer(string dumpFilePath, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dumpFilePath);
        _dumpFilePath = dumpFilePath;
        _timeProvider = timeProvider;
    }

    /// <summary>
    ///     Produces the block the request names. The parse and the block write run on a thread-pool thread.
    /// </summary>
    /// <exception cref="IOException">The dump could not be opened.</exception>
    /// <exception cref="InvalidDataException">The dump's content was rejected; the message says which check failed.</exception>
    /// <exception cref="OperationCanceledException">The token stopped the scan.</exception>
    internal Task<MftBlockProduceResult> ProduceAsync(MftBlockProduceRequest request,
        CancellationToken cancellationToken) =>
        MftBlockProducerPipeline.RunAsync(request, MftBlockProducerPipeline.SharedAllocator,
            (grown, allowance, token) => Produce(grown, allowance, token), cancellationToken);

    MftBlockProduceResult Produce(MftBlockProduceRequest request, ParseThreadAllowance allowance,
        CancellationToken cancellationToken)
    {
        var input = MftDumpInput.Open(_dumpFilePath);
        var unowned = input;
        try
        {
            // The block is created before the parse starts, so its rows are written while later chunks are parsed; a
            // dump the parser rejects leaves the block as that failed scan's scratch space.
            var blockProgress = MftBlockProgressAdapter.Create(request);
            var progress = MftBlockProgressAdapter.CreateParse(blockProgress, null);
            // A dump has no journal: the zero cursor says nothing can be resumed from this block.
            var plan = new MftBlockProducerPipeline.WritePlan(input.VolumeInformation,
                new BlockStamp(default, _timeProvider), new MftScanOptions());
            var result = MftBlockProducerPipeline.Write(request, plan,
                () => input.OpenSliceStream(progress, allowance, cancellationToken), blockProgress, cancellationToken);
            // The block keeps the file it was parsed from open for its inline content reads and closes it on release.
            result.Block.DumpContentReader = new DumpInlineContentReader(input);
            unowned = null;
            return result;
        }
        finally
        {
            unowned?.Dispose();
        }
    }
}
