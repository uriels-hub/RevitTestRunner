using Autodesk.Revit.UI;
using System.Collections.Concurrent;

namespace RevitTestFramework.Common;

/// <summary>
/// Thread-safe, reusable wrapper for executing tasks via Revit's ExternalEvent system.
/// ExternalEvent is created once in the constructor on Revit's main thread.
/// </summary>
public class RevitTask : IDisposable
{
    private readonly ExternalEvent _externalEvent;
    private readonly InternalHandler _handler;

    public RevitTask()
    {
        _handler = new InternalHandler();
        _externalEvent = ExternalEvent.Create(_handler);
    }

    /// <summary>
    /// Runs a function on the Revit UI thread and returns its result asynchronously.
    /// </summary>
    public Task<TResult> Run<TResult>(Func<UIApplication, TResult> func)
    {
        if (func == null)
            throw new ArgumentNullException(nameof(func));

        // The code that awaits the task must not go on inside the external event, on the Revit UI thread:
        // its continuation runs asynchronously, whether or not that thread has a synchronization context.
        var tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        _handler.Enqueue(app =>
        {
            try
            {
                tcs.TrySetResult(func(app));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        _externalEvent.Raise();

        return tcs.Task;
    }

    /// <summary>
    /// Runs an action on the Revit UI thread asynchronously.
    /// </summary>
    public Task Run(Action<UIApplication> act)
    {
        if (act == null)
            throw new ArgumentNullException(nameof(act));

        return Run<object?>(app =>
        {
            act(app);
            return null;
        });
    }

    /// <summary>
    /// Releases resources.
    /// </summary>
    public void Dispose()
    {
        _externalEvent?.Dispose();
    }

    /// <summary>
    /// Internal handler bridges ExternalEvent and TaskCompletionSource.
    /// </summary>
    private class InternalHandler : IExternalEventHandler
    {
        private readonly ConcurrentQueue<Action<UIApplication>> _requests = new();

        public void Enqueue(Action<UIApplication> request)
        {
            _requests.Enqueue(request);
        }

        public void Execute(UIApplication app)
        {
            // A request leaves the queue before it runs, so nothing is cleared after it has completed: a request
            // that arrives while this one runs stays in the queue. Revit runs a raised event once, however many
            // times it was raised, so one execution runs all the requests that wait.
            while (_requests.TryDequeue(out var request))
            {
                request(app);
            }
        }

        public string GetName() => "RevitTask.InternalHandler";
    }
}
