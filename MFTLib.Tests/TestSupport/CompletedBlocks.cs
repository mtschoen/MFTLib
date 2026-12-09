using MFTLib.Tests.Index;

namespace MFTLib.Tests.TestSupport;

static class CompletedBlocks
{
    public static SyntheticBlockBuilder Create(DateTime scanMoment, char driveLetter = 'T', bool onDisk = false)
    {
        var builder = new SyntheticBlockBuilder(driveLetter, onDisk: onDisk);
        try
        {
            builder.AddRoot();
            builder.Complete(scanMoment);
            return builder;
        }
        catch
        {
            builder.Dispose();
            throw;
        }
    }
}
