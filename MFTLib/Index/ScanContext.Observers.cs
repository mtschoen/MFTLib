using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

internal sealed partial class ScanContext : IProgress<IndexScanProgress>
{
    internal Action<string> Diagnostics { get; }

    static Action<string> CreateDiagnosticsSink(ScanContext context)
    {
        // A retained entry reaches BlockFile.Diagnostics. Its callback must not retain the scan's context,
        // other views or later mappings after this block retires.
        var owner = new WeakReference<ScanContext>(context);
        return message =>
        {
            if (owner.TryGetTarget(out var current))
            {
                current.DeliverDiagnostics(message);
            }
        };
    }

    void DeliverDiagnostics(string message)
    {
        var delivered = new HashSet<Action<string>>();
        foreach (var view in ViewsSnapshot())
        {
            if (view.Options.Diagnostics is { } sink && delivered.Add(sink))
            {
                DiagnosticsReport.Send(sink, message);
            }
        }
    }

    readonly ScanProgressOrder _scanProgressOrder = new();

    void IProgress<IndexScanProgress>.Report(IndexScanProgress value)
    {
        if (!_scanProgressOrder.Admit(value))
        {
            return;
        }

        List<Exception>? failures = null;
        foreach (var view in ViewsSnapshot())
        {
            try
            {
                view.Options.ScanProgress?.Report(value with { Root = view.Root });
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }
        if (failures is not null)
        {
            if (failures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }
            throw new AggregateException(failures);
        }
    }
}
