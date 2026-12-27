using System.Diagnostics.CodeAnalysis;

namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        // I7 Watch requests: this map, under StateLock, is the one store of membership. Each value is the request
        // object a start admitted, which that start's cancellation cleanup compares.
        readonly Dictionary<IndexView, WatchRequest> _requests = [];
        bool AnyRequestLocked => _requests.Count != 0;
        bool IsRequestedLocked(IndexView view) => _requests.ContainsKey(view);

        /// <summary>
        ///     The consumer attempt that later starts join, or none. An attempt that reaches readiness is closed in
        ///     the section that decides it. A failed or refused attempt stays joinable while it delivers
        ///     <see cref="WatchState.Faulted" />: a start made then returns Failed with that attempt's exception and
        ///     makes no source call.
        /// </summary>
        ConsumerStart? _consumerStart;

        internal sealed class ConsumerStart
        {
            readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task Task => _completion.Task;
            public void Complete() => _completion.TrySetResult();
            public void Fail(Exception exception) => _completion.TrySetException(exception);
        }

        bool IsCurrentConsumerStartLocked([NotNullWhen(true)] ConsumerStart? start) =>
            AnyRequestLocked && start is not null && ReferenceEquals(_consumerStart, start);

        /// <summary>
        ///     Whether a start still pending on a current request waits for <paramref name="start" />. The caller
        ///     holds <see cref="StateLock" />.
        /// </summary>
        bool IsAwaitedLocked(ConsumerStart start) =>
            _requests.Values.Any(request => request.PendingStarts.Contains(start));

        /// <summary>
        ///     Closes <paramref name="start" /> to later joiners. Called in the state-lock section that decides its
        ///     readiness, because the watch can fault before the attempt returns to its callers, and a start made
        ///     after that fault needs an attempt of its own. The caller holds <see cref="StateLock" />.
        /// </summary>
        void DetachConsumerStartLocked(ConsumerStart? start)
        {
            if (start is not null && ReferenceEquals(_consumerStart, start))
            {
                _consumerStart = null;
            }
        }
    }
}
