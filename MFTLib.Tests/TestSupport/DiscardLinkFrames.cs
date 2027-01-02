namespace MFTLib.Tests.TestSupport;

sealed class DiscardLinkFrames : IBlockScanFrameSink
{
    public void Capacity(uint capacity)
    {
    }

    public void Batch(MftScannedLink[] links, string[] names)
    {
    }
}
