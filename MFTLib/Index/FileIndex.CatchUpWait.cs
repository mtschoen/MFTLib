namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>
    ///     Follows the root's catch-up task directly, settles its result when the task ends or when
    ///     a token cancels it, and completes asynchronously. The completion source is created with
    ///     <see cref="TaskCreationOptions.RunContinuationsAsynchronously" />, and the caller's token
    ///     and the disposal token reach it through registrations, never through
    ///     <see cref="Task.WaitAsync(CancellationToken)" />, so settling from a pump's
    ///     fault or a handler's cancellation never runs the awaiter's code on that stack.
    /// </summary>
    sealed class CatchUpWait
    {
        readonly RootKey _root;
        readonly CancellationToken _callerToken;
        readonly CancellationToken _disposalToken;
        readonly TaskCompletionSource<RootOperationResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _settled;

        public CatchUpWait(RootKey root, Task? wait, CancellationToken callerToken,
            CancellationToken disposalToken)
        {
            _root = root;
            _callerToken = callerToken;
            _disposalToken = disposalToken;
            Follow(wait);
            if (_completion.Task.IsCompleted)
            {
                return;
            }

            var callerRegistration = callerToken.Register(Cancel);
            var disposalRegistration = disposalToken.Register(Cancel);
            _ = _completion.Task.ContinueWith(_ =>
            {
                callerRegistration.Dispose();
                disposalRegistration.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public Task<RootOperationResult> Completion => _completion.Task;

        void Follow(Task? wait)
        {
            if (wait is null)
            {
                Settle(RootOperationOutcome.NotApplicable, null);
                return;
            }

            _ = wait.ContinueWith(antecedent =>
            {
                if (antecedent.Exception is { } faulted)
                {
                    Settle(RootOperationOutcome.Failed, faulted.InnerExceptions[0]);
                }
                else if (antecedent.IsCanceled)
                {
                    Settle(RootOperationOutcome.Failed, new TaskCanceledException(antecedent));
                }
                else
                {
                    Settle(RootOperationOutcome.Succeeded, null);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>Runs only once a token is cancelled, so the first settle always takes the canceled branch.</summary>
        void Cancel()
        {
            if (Interlocked.Exchange(ref _settled, 1) == 0)
            {
                _ = TryCompleteCanceled();
            }
        }

        void Settle(RootOperationOutcome outcome, Exception? failure)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0)
            {
                return;
            }

            if (!TryCompleteCanceled())
            {
                _completion.TrySetResult(new RootOperationResult(_root, outcome, failure));
            }
        }

        bool TryCompleteCanceled()
        {
            if (_callerToken.IsCancellationRequested)
            {
                _completion.TrySetCanceled(_callerToken);
                return true;
            }

            if (_disposalToken.IsCancellationRequested)
            {
                _completion.TrySetCanceled(_disposalToken);
                return true;
            }

            return false;
        }
    }
}
