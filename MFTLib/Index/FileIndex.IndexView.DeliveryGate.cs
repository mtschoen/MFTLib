namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class IndexView
    {
        // I9 Delivery: admission and closure share the gate's lock. Closure rejects later handlers;
        // the final admitted delivery completes the asynchronous drain before disposal returns.
        readonly ViewBorrows _deliveries = new();

        internal Task CloseDeliveriesAsync() => _deliveries.CloseAndDrainAsync();

        void InDelivery(Action action)
        {
            if (!_deliveries.TryTake())
            {
                return;
            }
            try
            {
                action();
            }
            finally
            {
                _deliveries.Return();
            }
        }
    }
}
