namespace MFTLib.Index;

internal readonly record struct WatchHandoff(WatchInstance? Retired, Task Drained)
{
    /// <summary>Called after publication, with only the root's lifecycle gate held.</summary>
    public Task DrainAsync()
    {
        Retired?.RequestStop();
        return Drained;
    }
}
