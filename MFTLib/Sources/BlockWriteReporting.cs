namespace MFTLib;

readonly record struct BlockWriteReporting(
    IProgress<BlockWriteProgress>? Progress, ISourceOperationReporter? Operation)
{
    internal ScanWindow? Window { get; init; }

    internal IBlockScanFrameSink? LinkFrames { get; init; }
}
