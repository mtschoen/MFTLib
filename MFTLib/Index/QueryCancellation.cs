namespace MFTLib.Index;

/// <summary>The one cancellation cadence the scan, query, build and delivery loops share; each counts its own unit.</summary>
static class QueryCancellation
{
    /// <summary>Units of work (rows, name entries, chain links or inline positions) between two observations of a token.</summary>
    internal const int Interval = 4096;
}
