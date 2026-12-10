namespace MFTLib.Tests.TestSupport;

/// <summary>Records every step a source reports through <see cref="ISourceOperationReporter" />; safe for concurrent reports.</summary>
sealed class RecordingOperationReporter : ISourceOperationReporter
{
    readonly Lock _gate = new();
    readonly List<string> _steps = [];

    /// <summary>The steps reported so far, in order, as of this read.</summary>
    public IReadOnlyList<string> Steps
    {
        get
        {
            lock (_gate)
            {
                return [.. _steps];
            }
        }
    }

    public void WaitingOnVolume()
    {
    }

    public void Processing(string stepName)
    {
        lock (_gate)
        {
            _steps.Add(stepName);
        }
    }

    public int Count(string stepName) => Steps.Count(step => step == stepName);
}
