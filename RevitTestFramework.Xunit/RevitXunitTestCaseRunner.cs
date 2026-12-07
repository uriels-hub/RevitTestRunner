using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Xunit.Abstractions;
using Xunit.Sdk;
using RevitTestFramework.Common;

namespace RevitTestFramework.Xunit;

public class RevitXunitTestCaseRunner(IXunitTestCase testCase, string displayName, string skipReason,
    object[] constructorArguments, IMessageBus messageBus,
    ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource,
    RevitTestConfiguration configuration) : XunitTestCaseRunner(testCase, displayName, skipReason, constructorArguments, 
           CreateTestMethodArguments(testCase.TestMethod.Method.ToRuntimeMethod()),
           messageBus, aggregator, cancellationTokenSource)
{
    private readonly ExceptionAggregator _aggregator = aggregator;
    private readonly RevitTestConfiguration _configuration = configuration;
    private readonly string _skipReason = skipReason;
    private static ILogger _logger = FileLogger.ForContext(typeof(RevitXunitTestCaseRunner));
    private static readonly object _loggerLock = new object();

    private Document? _document;
    private TransactionGroup? _transactionGroup;

    // The token that the test receives, canceled when the run is canceled or when the timeout of the test expires,
    // and the token of the timeout alone. The runner itself keeps the cancellation source of the run: a timeout
    // ends one test, not the run.
    private CancellationToken? _testCancellation;
    private CancellationToken _timeoutCancellation;

    /// <summary>
    /// Sets a pipe-aware logger for test execution
    /// </summary>
    /// <param name="pipeWriter">The pipe writer to use for forwarding logs</param>
    public static void SetPipeAwareLogger(StreamWriter? pipeWriter)
    {
        lock (_loggerLock)
        {
            if (pipeWriter != null)
            {
                _logger = PipeAwareLogger.ForContext(typeof(RevitXunitTestCaseRunner), pipeWriter);
                _logger.LogDebug("RevitXunitTestCaseRunner: Pipe-aware logger has been configured");
            }
            else
            {
                _logger = FileLogger.ForContext(typeof(RevitXunitTestCaseRunner));
                _logger.LogDebug("RevitXunitTestCaseRunner: Reset to file-only logging");
            }
        }
    }

    /// <summary>
    /// Gets the current logger (thread-safe)
    /// </summary>
    private static ILogger Logger
    {
        get
        {
            lock (_loggerLock)
            {
                return _logger;
            }
        }
    }

    /// <summary>
    /// Creates test method arguments with the correct values for the base constructor.
    /// This handles parameter injection for supported types.
    /// </summary>
    private static object?[] CreateTestMethodArguments(MethodInfo testMethod)
    {
        var parameters = testMethod.GetParameters();
        var args = new object?[parameters.Length];
        
        for (int i = 0; i < parameters.Length; i++)
        {
            var paramType = parameters[i].ParameterType;
            var isNullable = paramType.IsGenericType && paramType.GetGenericTypeDefinition() == typeof(Nullable<>) ||
                            !paramType.IsValueType;
            
            if (paramType == typeof(UIApplication))
            {
                // Note:UIApplication will be injected later when infrastructure is available
                args[i] = null; // Placeholder - will be replaced in CreateTestRunner
            }
            else if (paramType == typeof(Document) || 
                    (paramType.IsGenericType && paramType.GetGenericTypeDefinition() == typeof(Nullable<>) && 
                     Nullable.GetUnderlyingType(paramType) == typeof(Document)) ||
                    (paramType == typeof(Document) && isNullable))
            {
                // Note: Document will be injected later when available
                args[i] = null; // Placeholder - will be replaced in CreateTestRunner
            }
            else if (paramType == typeof(CancellationToken))
            {
                // Use default CancellationToken for now - will be replaced in CreateTestRunner
                args[i] = CancellationToken.None;
            }
            else if (paramType == typeof(CancellationToken?) || 
                    (paramType.IsGenericType && paramType.GetGenericTypeDefinition() == typeof(Nullable<>) && 
                     Nullable.GetUnderlyingType(paramType) == typeof(CancellationToken)))
            {
                // Use null for nullable CancellationToken - will be replaced in CreateTestRunner
                args[i] = null;
            }
            else if (isNullable)
            {
                // For other nullable parameters, use null
                args[i] = null;
            }
            else
            {
                // For non-nullable parameters we don't support, we need to provide a default value
                // This will be caught later in CreateTestRunner with a better error message
                try
                {
                    args[i] = paramType.IsValueType ? Activator.CreateInstance(paramType) : null;
                }
                catch
                {
                    args[i] = null;
                }
            }
        }
        
        return args;
    }

    /// <summary>
    /// Checks if the test method requires a Document parameter (Document or Document?)
    /// </summary>
    /// <param name="testMethod">The test method to analyze</param>
    /// <returns>True if the method has a Document or Document? parameter, false otherwise</returns>
    private static bool DoesTestMethodRequireDocument(MethodInfo testMethod)
    {
        var parameters = testMethod.GetParameters();
        
        foreach (var parameter in parameters)
        {
            var paramType = parameter.ParameterType;
            
            // Check for Document parameter
            if (paramType == typeof(Document))
            {
                Logger.LogDebug($"Found Document parameter '{parameter.Name}' in test method '{testMethod.Name}'");
                return true;
            }
            
            // Check for nullable Document parameter (Document?)
            if (paramType.IsGenericType && 
                paramType.GetGenericTypeDefinition() == typeof(Nullable<>) && 
                Nullable.GetUnderlyingType(paramType) == typeof(Document))
            {
                Logger.LogDebug($"Found nullable Document parameter '{parameter.Name}' in test method '{testMethod.Name}'");
                return true;
            }
        }
        
        Logger.LogDebug($"No Document parameters found in test method '{testMethod.Name}' - parameters: [{string.Join(", ", parameters.Select(p => $"{p.ParameterType.Name} {p.Name}"))}]");
        return false;
    }

    protected override async Task<RunSummary> RunTestAsync()
    {
        if (!string.IsNullOrEmpty(_skipReason))
        {
            Logger.LogInformation($"Skipping test '{TestCase.TestMethod.Method.Name}': {_skipReason}");
            return await base.RunTestAsync();
        }

        // Setup timeout if specified
        CancellationTokenSource? timeoutCts = null;
        CancellationTokenSource? combinedCts = null;
        
        if (_configuration.Timeout > 0)
        {
            timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(_configuration.Timeout));
            combinedCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationTokenSource.Token, timeoutCts.Token);
            Logger.LogDebug($"Test timeout configured: {_configuration.Timeout}ms");
        }

        try
        {
            // Use the combined cancellation token source if timeout is configured
            var effectiveCts = combinedCts ?? CancellationTokenSource;
            _testCancellation = effectiveCts.Token;
            _timeoutCancellation = timeoutCts?.Token ?? CancellationToken.None;
            
            // Run the test on a background thread to avoid blocking Revit UI
            return await Task.Run(async () =>
            {
                var methodName = TestCase.TestMethod.Method.Name;
                var className = TestCase.TestMethod.TestClass.Class.Name;
                
                // Check if we're in debug mode - if debugger is attached, add a breakpoint opportunity
                if (Debugger.IsAttached)
                {
                    // Only break if this is explicitly a debug test or if environment variable is set
                    var forceBreak = Environment.GetEnvironmentVariable("REVIT_TEST_BREAK_ON_ALL") == "true";
                    var isDebugTest = methodName.Contains("Debug", StringComparison.OrdinalIgnoreCase) || 
                                     className.Contains("Debug", StringComparison.OrdinalIgnoreCase);
                    
                    if (forceBreak || isDebugTest)
                    {
                        Logger.LogDebug($"Breaking for test '{methodName}' (ForceBreak={forceBreak}, IsDebugTest={isDebugTest})");
                        // This line serves as a potential breakpoint location for debugging test setup
                        Debugger.Break(); // This will pause execution if a debugger is attached
                    }
                    else
                    {
                        Logger.LogDebug($"Skipping break for test '{methodName}' (set REVIT_TEST_BREAK_ON_ALL=true to break on all tests)");
                    }
                }

                // Check if the test method actually requires a Document parameter
                var testMethod = TestCase.TestMethod.Method.ToRuntimeMethod();
                var requiresDocument = DoesTestMethodRequireDocument(testMethod);
                
                Logger.LogDebug($"Test '{methodName}' requires document: {requiresDocument}");
                        
                try
                {
                    // Check for cancellation before expensive operations
                    effectiveCts.Token.ThrowIfCancellationRequested();
                    
                    // Only attempt to open model if the test method requires a Document parameter
                    if (requiresDocument)
                    {
                        // Request model setup on UI thread and wait for completion
                        try
                        {
                            // Get the test assembly directory for relative path resolution
                            var testAssemblyDirectory = Path.GetDirectoryName(RevitTestInfrastructure.ActiveCommand.TestAssembly);

                            _document = await RevitTestInfrastructure.RevitTask.Run(app =>
                            {
                                // Check for cancellation during model opening
                                effectiveCts.Token.ThrowIfCancellationRequested();
                                return RevitTestModelHelper.OpenModel(app, _configuration, testAssemblyDirectory);
                            });
                        
                            // If no document was opened and all parameters are null, 
                            // this might be a test that doesn't need a document
                            if (_document == null && string.IsNullOrEmpty(_configuration.LocalPath) && 
                                string.IsNullOrEmpty(_configuration.ProjectGuid) && string.IsNullOrEmpty(_configuration.ModelGuid))
                            {
                                Logger.LogDebug($"Test '{methodName}' will run without a specific document (no active document available)");
                            }
                        }
                        catch (Exception ex)
                        {
                            var unwrappedException = UnwrapException(ex);
                            throw new InvalidOperationException($"Model setup failed for test '{methodName}': {unwrappedException.Message}", unwrappedException);
                        }
                    }
                    else
                    {
                        Logger.LogDebug($"Skipping model opening for test '{methodName}' - no Document parameter required");
                    }

                    // Check for cancellation before transaction setup
                    effectiveCts.Token.ThrowIfCancellationRequested();

                    // Only create transaction group if we have a document
                    if (_document != null)
                    {
                        try
                        {
                            _transactionGroup = await RevitTestInfrastructure.RevitTask.Run(app =>
                            {
                                // Check for cancellation during transaction setup
                                effectiveCts.Token.ThrowIfCancellationRequested();
                                // Start a transaction group for the test
                                var tg = new TransactionGroup(_document, $"Test: {methodName}");
                                tg.Start();
                                return tg;
                            });
                        }
                        catch (Exception ex)
                        {
                            var unwrappedException = UnwrapException(ex);
                            throw new InvalidOperationException($"Transaction group creation failed for test '{methodName}': {unwrappedException.Message}", unwrappedException);
                        }
                    }

                    // Now run the test with the prepared document, using our custom runner creation
                    // that includes the effective cancellation token
                    return await base.RunTestAsync();
                }
                catch (Exception ex)
                {
                    // Handle any exceptions that occur during test setup or execution
                    var unwrappedException = UnwrapException(ex);
                    Logger.LogError(unwrappedException, $"Error running test {methodName}");
                    
                    // Add the unwrapped exception to the aggregator for proper reporting
                    _aggregator.Add(unwrappedException);
                    
                    // Let the base class handle the exception reporting
                    return await base.RunTestAsync();
                }
                finally
                {
                    // Store reference to document for potential closing before cleaning up _document field
                    var documentToClose = _document;
                    
                    // Clean up on UI thread
                    _document = null;
                    await RevitTestInfrastructure.RevitTask.Run(app =>
                    {
                        if (_transactionGroup != null)
                        {
                            try
                            {
                                // Rollback the transaction group
                                _transactionGroup.RollBack();
                            }
                            catch (Exception ex)
                            {
                                var unwrappedException = UnwrapException(ex);
                                Logger.LogError(unwrappedException, "Error rolling back transaction group");
                            }
                            finally
                            {
                                _transactionGroup.Dispose();
                            }
                        }
                        
                        // Close the model if CloseModel flag is set
                        if (_configuration.CloseModel && documentToClose != null)
                        {
                            try
                            {
                                Logger.LogInformation($"Closing model '{documentToClose.Title}' as requested by CloseModel flag");
                                documentToClose.Close(false); // Close without saving
                            }
                            catch (Exception ex)
                            {
                                var unwrappedException = UnwrapException(ex);
                                Logger.LogError(unwrappedException, "Error closing model");
                                // Don't throw here - this is cleanup, and we don't want to mask test results
                            }
                        }
                    });
                    
                    if (Debugger.IsAttached)
                    {
                        Logger.LogDebug($"Completed test '{methodName}' cleanup");
                    }
                }
            }, effectiveCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts?.Token.IsCancellationRequested == true)
        {
            // This was a timeout cancellation
            var timeoutException = new TimeoutException($"Test '{TestCase.TestMethod.Method.Name}' timed out after {_configuration.Timeout}ms");
            _aggregator.Add(timeoutException);
            Logger.LogError($"Test '{TestCase.TestMethod.Method.Name}' timed out after {_configuration.Timeout}ms");
            return new RunSummary { Failed = 1, Total = 1 };
        }
        finally
        {
            timeoutCts?.Dispose();
            combinedCts?.Dispose();
        }
    }

    /// <summary>
    /// Unwraps TargetInvocationException and other wrapper exceptions to get the actual exception
    /// </summary>
    private static Exception UnwrapException(Exception ex)
    {
        // Unwrap TargetInvocationException
        if (ex is TargetInvocationException tie && tie.InnerException != null)
        {
            return UnwrapException(tie.InnerException);
        }
        
        // Unwrap AggregateException (single inner exception)
        if (ex is AggregateException ae && ae.InnerExceptions.Count == 1)
        {
            return UnwrapException(ae.InnerExceptions[0]);
        }
        
        // Return the original exception if no unwrapping is needed
        return ex;
    }

    protected override XunitTestRunner CreateTestRunner(
        ITest test,
        IMessageBus messageBus,
        Type testClass,
        object[] constructorArguments,
        MethodInfo testMethod,
        object?[] testMethodArguments,
        string skipReason,
        IReadOnlyList<BeforeAfterTestAttribute> beforeAfterAttributes,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
    {
        var parameters = testMethod.GetParameters();
        var testCancellation = _testCancellation ?? cancellationTokenSource.Token;
        
        // Replace placeholder values with actual injected values
        for (int i = 0; i < parameters.Length; i++)
        {
            var paramType = parameters[i].ParameterType;
            var isNullable = paramType.IsGenericType && paramType.GetGenericTypeDefinition() == typeof(Nullable<>) ||
                            !paramType.IsValueType;
            
            if (paramType == typeof(UIApplication))
            {
                // Inject UIApplication from static infrastructure
                testMethodArguments[i] = RevitTestInfrastructure.UIApplication;
            }
            else if (paramType == typeof(Document) || 
                    (paramType.IsGenericType && paramType.GetGenericTypeDefinition() == typeof(Nullable<>) && 
                     Nullable.GetUnderlyingType(paramType) == typeof(Document)) ||
                    (paramType == typeof(Document) && isNullable))
            {
                // Inject document if available, or null for nullable Document parameters
                testMethodArguments[i] = _document;
            }
            else if (paramType == typeof(CancellationToken))
            {
                // Inject the current effective CancellationToken (could be timeout-combined)
                testMethodArguments[i] = testCancellation;
            }
            else if (paramType == typeof(CancellationToken?) || 
                    (paramType.IsGenericType && paramType.GetGenericTypeDefinition() == typeof(Nullable<>) && 
                     Nullable.GetUnderlyingType(paramType) == typeof(CancellationToken)))
            {
                // Inject the current effective CancellationToken (could be timeout-combined)
                testMethodArguments[i] = testCancellation;
            }
            else if (!isNullable && testMethodArguments[i] == null)
            {
                // For non-nullable parameters we don't support, throw an exception
                throw new InvalidOperationException(
                    $"Test method '{testMethod.Name}' has unsupported parameter type '{paramType.Name}' at position {i}. " +
                    "Supported types are: UIApplication, Document, Document?, CancellationToken, CancellationToken?");
            }
            // For nullable parameters that we don't explicitly handle, leave them as null (already set)
        }

        return new RevitUITestRunner(test, messageBus, testClass, constructorArguments,
            testMethod, testMethodArguments, skipReason, beforeAfterAttributes, aggregator, cancellationTokenSource,
            testCancellation, _timeoutCancellation, _configuration.Timeout);
    }
}

/// <summary>
/// Custom test runner that ensures test method execution happens on UI thread when needed
/// </summary>
/// <param name="testCancellation">The token that the test receives: canceled with the run and at the timeout of the test</param>
/// <param name="timeoutCancellation">The token of the timeout alone</param>
/// <param name="timeout">The timeout of the test in milliseconds, 0 when it has none</param>
public class RevitUITestRunner(ITest test, IMessageBus messageBus, Type testClass, object[] constructorArguments,
    MethodInfo testMethod, object?[] testMethodArguments, string skipReason,
    IReadOnlyList<BeforeAfterTestAttribute> beforeAfterAttributes, ExceptionAggregator aggregator,
    CancellationTokenSource cancellationTokenSource, CancellationToken testCancellation = default,
    CancellationToken timeoutCancellation = default, int timeout = 0) : XunitTestRunner(test, messageBus, testClass, constructorArguments, testMethod, testMethodArguments,
           skipReason, beforeAfterAttributes, aggregator, cancellationTokenSource)
{
    private static ILogger _logger = FileLogger.ForContext(typeof(RevitUITestRunner));
    private static readonly object _loggerLock = new object();

    /// <summary>
    /// Sets a pipe-aware logger for test execution
    /// </summary>
    /// <param name="pipeWriter">The pipe writer to use for forwarding logs</param>
    public static void SetPipeAwareLogger(StreamWriter? pipeWriter)
    {
        lock (_loggerLock)
        {
            if (pipeWriter != null)
            {
                _logger = PipeAwareLogger.ForContext(typeof(RevitUITestRunner), pipeWriter);
                _logger.LogDebug("RevitUITestRunner: Pipe-aware logger has been configured");
            }
            else
            {
                _logger = FileLogger.ForContext(typeof(RevitUITestRunner));
                _logger.LogDebug("RevitUITestRunner: Reset to file-only logging");
            }
        }
    }

    /// <summary>
    /// Gets the current logger (thread-safe)
    /// </summary>
    private static ILogger Logger
    {
        get
        {
            lock (_loggerLock)
            {
                return _logger;
            }
        }
    }

    /// <summary>
    /// Says whether a test method goes on after it has returned: it returns a task, or it is an "async void" method.
    /// </summary>
    private static bool IsAsynchronous(MethodInfo method)
    {
        return typeof(Task).IsAssignableFrom(method.ReturnType) ||
               (method.ReturnType == typeof(void) && method.GetCustomAttribute<AsyncStateMachineAttribute>() != null);
    }

    protected override async Task<decimal> InvokeTestMethodAsync(ExceptionAggregator aggregator)
    {        
        try
        {
            Exception? exception = null;
            long elapsedMilliseconds = 0;

            // Without a timeout, the token of the test is the token of the run.
            var effectiveCancellation = testCancellation == default ? CancellationTokenSource.Token : testCancellation;
            var takesCancellationToken = TestMethod.GetParameters().Any(parameter =>
                parameter.ParameterType == typeof(CancellationToken) || parameter.ParameterType == typeof(CancellationToken?));

            await RevitTestInfrastructure.RevitTask.Run(app =>
            {
                var timer = new Stopwatch();
                timer.Start();

                try
                {
                    // Debug support: Add breakpoint opportunity when debugger is attached
                    if (Debugger.IsAttached)
                    {
                        Logger.LogDebug($"About to invoke test method '{TestMethod.Name}' on UI thread");
                        Logger.LogDebug($"Test class: {TestClass.Name}");
                        Logger.LogDebug($"Arguments count: {TestMethodArguments.Length}");
                        
                        // This serves as a breakpoint location for debugging the actual test method execution
                        if (TestMethod.Name.Contains("Debug", StringComparison.OrdinalIgnoreCase) || 
                            TestClass.Name.Contains("Debug", StringComparison.OrdinalIgnoreCase))
                        {
                            Debugger.Break(); // Break only for tests that seem to be debug-related
                        }
                    }

                    // Check for cancellation before executing test
                    effectiveCancellation.ThrowIfCancellationRequested();

                    // Create test instance
                    var testInstance = Activator.CreateInstance(TestClass, ConstructorArguments);

                    // Invoke the test method directly - no need for runtime argument injection
                    if (IsAsynchronous(TestMethod))
                    {
                        // Handle async test methods: this thread runs what the test awaits until the test has
                        // completed. A plain wait would block the thread that the test may need to go on.
                        // A test that takes the token is told when to stop, so only a canceled run ends the wait.
                        // The wait for any other test also ends at the timeout of the test.
                        var waitCancellation = takesCancellationToken ? CancellationTokenSource.Token : effectiveCancellation;
                        var task = TestThreadSynchronizationContext.Run(
                            () => TestMethod.Invoke(testInstance, TestMethodArguments),
                            waitCancellation);

                        // The task has completed: this only throws what the test threw.
                        task?.Wait(waitCancellation);
                    }
                    else
                    {
                        TestMethod.Invoke(testInstance, TestMethodArguments);
                    }

                    timer.Stop();
                    elapsedMilliseconds = timer.ElapsedMilliseconds;
                }
                catch (Exception ex)
                {
                    timer.Stop();
                    elapsedMilliseconds = timer.ElapsedMilliseconds;
                    // Unwrap TargetInvocationException to get the actual test exception
                    exception = UnwrapException(ex);
                }

                // A test that takes the token is told about its timeout and decides how it ends. Any other test
                // fails when its timeout has expired, whatever its own result: an asynchronous test is no longer
                // waited for, and a synchronous test, which nothing can stop, has run to its end.
                if (!takesCancellationToken && timeoutCancellation.IsCancellationRequested)
                {
                    exception = new TimeoutException($"Test '{TestMethod.Name}' timed out after {timeout}ms", exception);
                }
            });

            // If the test method threw an exception, it will be in the handler
            if (exception != null)
            {
                aggregator.Add(exception);
            }

            // Convert milliseconds to seconds
            return elapsedMilliseconds / 1000m;
        }
        catch (OperationCanceledException)
        {
            aggregator.Add(new TimeoutException($"Test method {TestMethod.Name} timed out"));
            return 0;
        }
    }

    /// <summary>
    /// Unwraps TargetInvocationException and other wrapper exceptions to get the actual exception
    /// </summary>
    private static Exception UnwrapException(Exception ex)
    {
        // Unwrap TargetInvocationException
        if (ex is TargetInvocationException tie && tie.InnerException != null)
        {
            return UnwrapException(tie.InnerException);
        }
        
        // Unwrap AggregateException (single inner exception)
        if (ex is AggregateException ae && ae.InnerExceptions.Count == 1)
        {
            return UnwrapException(ae.InnerExceptions[0]);
        }
        
        // Return the original exception if no unwrapping is needed
        return ex;
    }
}
