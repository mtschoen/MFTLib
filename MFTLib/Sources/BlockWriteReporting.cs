namespace MFTLib;

readonly record struct BlockWriteReporting(
    IProgress<BlockWriteProgress>? Progress, ISourceOperationReporter? Operation);
