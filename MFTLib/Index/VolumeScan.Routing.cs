using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
    internal void DeliverChanges(IReadOnlyList<ScanBlock.RoutedChanges> routes, WatchInstance? instance)
    {
        List<Exception>? failures = null;
        foreach (var route in routes)
        {
            try
            {
                route.View.RaiseChanged(route.Changes);
            }
            catch (Exception exception)
            {
                if (instance is not null)
                {
                    AnnounceSubscriberFault(instance, route.View, exception);
                }
                else
                {
                    (failures ??= []).Add(exception);
                }
            }
        }
        if (failures is { Count: 1 })
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
        if (failures is not null)
        {
            throw new AggregateException(failures);
        }
    }
}
