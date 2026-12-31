using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>Collects the links a scan hands over, with what each file's row held at that moment.</summary>
sealed class RecordingLinkSink : IMftLinkRowSink
{
    internal List<FileName> Links { get; } = [];

    /// <summary>The size of each link's file row when the link arrived.</summary>
    internal List<long> RowSizes { get; } = [];

    /// <summary>What every call answers.</summary>
    internal WriteRefusal Refusal { get; init; } = WriteRefusal.None;

    /// <summary>Runs after each link is recorded.</summary>
    internal Action? Added { get; init; }

    public WriteRefusal TryAddLink(BlockWriter writer, BlockAccessScope access, in MftScannedLink link,
        ReadOnlySpan<char> name)
    {
        Links.Add(new FileName(link.RecordNumber, link.SequenceNumber, link.ParentRecordNumber, name.ToString()));
        RowSizes.Add(writer.Block.Rows[(int)link.RecordNumber].Size);
        Added?.Invoke();
        return Refusal;
    }
}
