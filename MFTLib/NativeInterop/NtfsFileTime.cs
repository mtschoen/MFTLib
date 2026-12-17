namespace MFTLib.NativeInterop;

static class NtfsFileTime
{
    static readonly long EpochTicks = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    internal static DateTime ToUtcOrMinValue(long fileTime) =>
        fileTime > 0 && fileTime <= DateTime.MaxValue.Ticks - EpochTicks
            ? new DateTime(fileTime + EpochTicks, DateTimeKind.Utc)
            : DateTime.MinValue;
}
