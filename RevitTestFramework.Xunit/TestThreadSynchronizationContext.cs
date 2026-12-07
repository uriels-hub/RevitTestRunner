using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace RevitTestFramework.Xunit;

/// <summary>
/// Runs an asynchronous test to its end on the thread that started it.
/// </summary>
/// <remarks>
/// A test runs on the Revit UI thread, inside an external event, and that thread must wait there until the test has
/// completed. A plain wait blocks the thread: when the thread has a synchronization context, the code after an
/// <c>await</c> is posted to it and never runs. Here the thread waits by running what the test posts: the code after
/// an <c>await</c> runs on the Revit UI thread, where the Revit API can be called.
/// </remarks>
internal sealed class TestThreadSynchronizationContext : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _work = new();
    private readonly int _threadId = Environment.CurrentManagedThreadId;

    // The "async void" methods that have started and not ended, and whether the wait ends with the last of them.
    private int _operations;
    private volatile bool _endsWithOperations;

    private TestThreadSynchronizationContext()
    {
    }

    /// <summary>
    /// Invokes an asynchronous method on the calling thread and runs its continuations there until the method has
    /// ended: until its task has completed, or, for an "async void" method, which returns nothing, until the
    /// asynchronous operations that it started have ended. An exception that an "async void" method throws is thrown
    /// here. The task is returned completed; a cancellation ends the wait with an exception.
    /// </summary>
    public static Task? Run(Func<object?> invoke, CancellationToken cancellationToken)
    {
        var previous = Current;
        var context = new TestThreadSynchronizationContext();
        SetSynchronizationContext(context);

        try
        {
            var task = invoke() as Task;
            if (task != null)
            {
                // The wait ends when the test has completed, on whatever thread that happens.
                task.ContinueWith(_ => context._work.CompleteAdding(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else
            {
                // The method may have ended already, or end on another thread at this very moment.
                context._endsWithOperations = true;
                if (Volatile.Read(ref context._operations) == 0)
                {
                    context._work.CompleteAdding();
                }
            }

            foreach (var (callback, state) in context._work.GetConsumingEnumerable(cancellationToken))
            {
                callback(state);
            }

            return task;
        }
        finally
        {
            // After a cancellation the test may still post work: it then goes to the thread pool.
            context._work.CompleteAdding();
            SetSynchronizationContext(previous);
        }
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        try
        {
            _work.Add((d, state));
        }
        catch (InvalidOperationException)
        {
            // The test has completed and nothing runs the work of this context any more.
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (Environment.CurrentManagedThreadId == _threadId)
        {
            d(state);
            return;
        }

        using var done = new ManualResetEventSlim();
        ExceptionDispatchInfo? failure = null;

        Post(_ =>
        {
            try
            {
                d(state);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                done.Set();
            }
        }, null);

        done.Wait();
        failure?.Throw();
    }

    // An "async void" method tells its synchronization context when it starts and when it ends.
    public override void OperationStarted()
    {
        Interlocked.Increment(ref _operations);
    }

    public override void OperationCompleted()
    {
        if (Interlocked.Decrement(ref _operations) == 0 && _endsWithOperations)
        {
            _work.CompleteAdding();
        }
    }

    public override SynchronizationContext CreateCopy() => this;
}
