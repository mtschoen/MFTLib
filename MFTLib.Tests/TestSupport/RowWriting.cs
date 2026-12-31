using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>Drives the streaming row writer from materialized record batches, as a script or benchmark does.</summary>
static class RowWriting
{
    /// <summary>A representable last-write FILETIME, for records whose rows should not read as last-write-unknown.</summary>
    internal static readonly long KnownFileTime =
        new DateTime(2026, 9, 3, 12, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();

    /// <summary>The batches as a slice source, as a script supplies them to a section writer.</summary>
    internal static IMftSliceSource Source(IEnumerable<IReadOnlyList<MftRecord>> batches) =>
        new MftRecordSliceSource(_ => batches);

    /// <summary>Writes <paramref name="batches" /> through <see cref="MftBlockRowWriter.Write" /> with no row validation.</summary>
    internal static BlockWriteResult WriteBatches(BlockWriter writer, IEnumerable<IReadOnlyList<MftRecord>> batches,
        MftScanOptions scanOptions, CancellationToken cancellationToken) =>
        WriteBatches(writer, batches, scanOptions, MftRowValidation.None, null, cancellationToken);

    /// <summary>Writes <paramref name="batches" /> with the given validation and operation reporter.</summary>
    internal static BlockWriteResult WriteBatches(BlockWriter writer, IEnumerable<IReadOnlyList<MftRecord>> batches,
        MftScanOptions scanOptions, MftRowValidation validation, ISourceOperationReporter? operation,
        CancellationToken cancellationToken)
    {
        using var source = new MftRecordSliceSource(_ => batches, validation);
        return MftBlockRowWriter.Write(writer, source, scanOptions, new BlockWriteReporting(null, operation),
            cancellationToken);
    }
}
