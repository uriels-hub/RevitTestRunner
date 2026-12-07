using System.Diagnostics;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Threading;
using RevitTestFramework.Contracts;

namespace RevitAdapterCommon;

/// <summary>
/// Simple logging interface to avoid direct dependency on test platform types
/// </summary>
public interface ILogger
{
    void LogInformation(string message);
    void LogError(string message);
}

/// <summary>
/// Wrapper for IFrameworkHandle to implement ILogger
/// </summary>
public class FrameworkHandleLogger : ILogger
{
    private readonly object _frameworkHandle;
    private readonly object _informationalLevel;
    private readonly object _errorLevel;

    public FrameworkHandleLogger(object frameworkHandle)
    {
        _frameworkHandle = frameworkHandle ?? throw new ArgumentNullException(nameof(frameworkHandle));

        try
        {
            // Look for TestMessageLevel in multiple possible locations
            Type? testMessageLevelType = null;

            // First try the framework handle's assembly
            var handleAssembly = frameworkHandle.GetType().Assembly;
            testMessageLevelType = handleAssembly.GetType("Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging.TestMessageLevel");

            // If not found, try loaded assemblies
            if (testMessageLevelType == null)
            {
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    testMessageLevelType = assembly.GetType("Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging.TestMessageLevel");
                    if (testMessageLevelType != null) break;
                }
            }

            // If still not found, try a more generic approach
            if (testMessageLevelType == null)
            {
                // Look for any type named TestMessageLevel in any namespace
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        var types = assembly.GetTypes();
                        testMessageLevelType = types.FirstOrDefault(t => t.Name == "TestMessageLevel");
                        if (testMessageLevelType != null) break;
                    }
                    catch
                    {
                        // Ignore exceptions when accessing assembly types
                        continue;
                    }
                }
            }

            if (testMessageLevelType == null)
            {
                throw new InvalidOperationException("Could not find TestMessageLevel type in any loaded assembly");
            }

            _informationalLevel = Enum.Parse(testMessageLevelType, "Informational");
            _errorLevel = Enum.Parse(testMessageLevelType, "Error");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to initialize FrameworkHandleLogger: {ex.Message}", ex);
        }
    }

    public void LogInformation(string message)
    {
        SendMessage(_informationalLevel, message);
    }

    public void LogError(string message)
    {
        SendMessage(_errorLevel, message);
    }

    private void SendMessage(object level, string message)
    {
        try
        {
            var method = _frameworkHandle.GetType().GetMethod("SendMessage");
            method?.Invoke(_frameworkHandle, new[] { level, message });
        }
        catch (Exception ex)
        {
            // Fallback: just output to debug if SendMessage fails
            Debug.WriteLine($"Failed to send message '{message}': {ex.Message}");
        }
    }
}

/// <summary>
/// Extension methods for creating loggers from framework handles
/// </summary>
public static class LoggerExtensions
{
    /// <summary>
    /// Creates a logger from a framework handle object
    /// </summary>
    /// <param name="frameworkHandle">The framework handle object</param>
    /// <returns>An ILogger instance</returns>
    public static ILogger ToLogger(this object frameworkHandle)
    {
        return new FrameworkHandleLogger(frameworkHandle);
    }
}

public static class PipeClientHelper
{
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_MINIMIZE = 6;
    private const int SW_HIDE = 0;

    /// <summary>
    /// Tracks launched Revit processes to ensure they are cleaned up after test execution
    /// </summary>
    private static readonly HashSet<int> _launchedRevitProcessIds = new();
    private static readonly object _processTrackingLock = new();

    /// <summary>
    /// Tracks processes that need debugger detachment during shutdown
    /// </summary>
    private static readonly HashSet<int> _processesNeedingDetachment = new();
    private static readonly object _detachmentTrackingLock = new();

    static PipeClientHelper()
    {
        // Register for process exit to clean up any remaining Revit processes
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
    }

    /// <summary>
    /// Cleanup handler for when the current process is exiting
    /// </summary>
    private static void OnProcessExit(object? sender, EventArgs e)
    {
        // First, detach debugger from any processes that need it
        DetachDebuggersOnShutdown();

        // Then clean up launched Revit processes
        CleanupLaunchedRevitProcesses(null);
    }

    /// <summary>
    /// Cleanup handler for when the current AppDomain is unloading
    /// </summary>
    private static void OnDomainUnload(object? sender, EventArgs e)
    {
        // First, detach debugger from any processes that need it
        DetachDebuggersOnShutdown();

        // Then clean up launched Revit processes
        CleanupLaunchedRevitProcesses(null);
    }

    /// <summary>
    /// Tracks a process that needs debugger detachment during shutdown
    /// </summary>
    /// <param name="processId">The process ID that needs detachment</param>
    private static void TrackProcessForDetachment(int processId)
    {
        lock (_detachmentTrackingLock)
        {
            _processesNeedingDetachment.Add(processId);
        }
    }

    /// <summary>
    /// Stops tracking a process for detachment (called when detachment is manually performed)
    /// </summary>
    /// <param name="processId">The process ID to stop tracking</param>
    private static void UntrackProcessForDetachment(int processId)
    {
        lock (_detachmentTrackingLock)
        {
            _processesNeedingDetachment.Remove(processId);
        }
    }

    /// <summary>
    /// Detaches debugger from all tracked processes during shutdown
    /// </summary>
    private static void DetachDebuggersOnShutdown()
    {
        List<int> processesToDetach;
        lock (_detachmentTrackingLock)
        {
            processesToDetach = new List<int>(_processesNeedingDetachment);
            _processesNeedingDetachment.Clear();
        }

        if (processesToDetach.Count > 0)
        {
            // Use synchronous detachment during shutdown for better reliability
            foreach (var processId in processesToDetach)
            {
                try
                {
                    // Perform synchronous detachment with shorter timeout during shutdown
                    PerformSynchronousDetachment(processId, 2000); // 2 second timeout during shutdown
                }
                catch (Exception ex)
                {
                    // Log to debug during shutdown (can't use logger here)
                    Debug.WriteLine($"PipeClientHelper: Error detaching from process {processId} during shutdown: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Performs synchronous debugger detachment (used during shutdown)
    /// </summary>
    /// <param name="processId">The process ID to detach from</param>
    /// <param name="timeoutMs">Timeout in milliseconds</param>
    private static void PerformSynchronousDetachment(int processId, int timeoutMs)
    {
        var helperPath = FindDebuggerHelper(null);
        if (string.IsNullOrEmpty(helperPath))
        {
            return;
        }

        try
        {
            // Don't try to find VS process during shutdown - too risky
            var arguments = $"--detach {processId}";

            var psi = new ProcessStartInfo
            {
                FileName = helperPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process != null)
            {
                // Wait for completion with timeout
                bool completed = process.WaitForExit(timeoutMs);
                if (!completed)
                {
                    try
                    {
                        process.Kill();
                    }
                    catch
                    {
                        // Ignore kill errors during shutdown
                    }
                }
            }
        }
        catch
        {
            // Ignore all errors during shutdown
        }
    }

    /// <summary>
    /// Tracks a launched Revit process for cleanup
    /// </summary>
    /// <param name="processId">The process ID to track</param>
    /// <param name="logger">Optional logger for sending informational messages</param>
    private static void TrackLaunchedRevitProcess(int processId, ILogger? logger)
    {
        lock (_processTrackingLock)
        {
            _launchedRevitProcessIds.Add(processId);
            logger?.LogInformation($"PipeClientHelper: Tracking launched Revit process {processId} for cleanup");
        }
    }

    /// <summary>
    /// Stops tracking a Revit process (called when the process is manually killed or exits)
    /// </summary>
    /// <param name="processId">The process ID to stop tracking</param>
    private static void UntrackRevitProcess(int processId)
    {
        lock (_processTrackingLock)
        {
            _launchedRevitProcessIds.Remove(processId);
        }
    }

    /// <summary>
    /// Cleans up all launched Revit processes
    /// </summary>
    /// <param name="logger">Optional logger for informational messages</param>
    public static void CleanupLaunchedRevitProcesses(ILogger? logger)
    {
        List<int> processesToKill;
        lock (_processTrackingLock)
        {
            processesToKill = new List<int>(_launchedRevitProcessIds);
            _launchedRevitProcessIds.Clear();
        }

        if (processesToKill.Count > 0)
        {
            logger?.LogInformation($"PipeClientHelper: Cleaning up {processesToKill.Count} launched Revit process(es)");

            foreach (var processId in processesToKill)
            {
                try
                {
                    var process = Process.GetProcessById(processId);
                    if (!process.HasExited)
                    {
                        logger?.LogInformation($"PipeClientHelper: Killing launched Revit process {processId}");
                        process.Kill();
                        process.WaitForExit(5000); // Wait up to 5 seconds for graceful exit
                    }
                    else
                    {
                        logger?.LogInformation($"PipeClientHelper: Launched Revit process {processId} already exited");
                    }
                }
                catch (ArgumentException)
                {
                    // Process not found, already cleaned up
                    logger?.LogInformation($"PipeClientHelper: Launched Revit process {processId} not found (already cleaned up)");
                }
                catch (Exception ex)
                {
                    logger?.LogError($"PipeClientHelper: Failed to kill launched Revit process {processId}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Result type for connection that includes both the client stream and the connected process ID
    /// </summary>
    public record RevitConnectionResult(NamedPipeClientStream Client, int ProcessId);

    /// <summary>
    /// Gets the Revit executable path for a given version, first consulting the Windows registry
    /// and falling back to the conventional default install location.
    /// Registry layout: HKLM\SOFTWARE\Autodesk\Revit\{year}\REVIT-XX:LLLL → InstallationLocation
    /// </summary>
    /// <param name="revitVersion">The Revit version (e.g., "2025")</param>
    /// <returns>The path to Revit.exe</returns>
    private static string GetRevitExecutablePath(string revitVersion)
    {
        // Try registry: HKLM\SOFTWARE\Autodesk\Revit\{version}
        // Subkeys named REVIT-XX:LLLL (product + language code) carry InstallationLocation.
        string[] registryRoots =
        [
            $@"SOFTWARE\Autodesk\Revit\{revitVersion}",
            $@"SOFTWARE\WOW6432Node\Autodesk\Revit\{revitVersion}"
        ];

        foreach (var registryPath in registryRoots)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(registryPath);
                if (key == null) continue;

                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    // Match subkeys like "REVIT-05:0409" (product code : language code)
                    if (!System.Text.RegularExpressions.Regex.IsMatch(subKeyName, @"^REVIT-\w+:\w+$"))
                        continue;

                    using var subKey = key.OpenSubKey(subKeyName);
                    var installLocation = subKey?.GetValue("InstallationLocation") as string;
                    if (string.IsNullOrEmpty(installLocation)) continue;

                    var candidate = Path.Combine(installLocation, "Revit.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
            catch (Exception)
            {
                // Registry access failure — try next root or fall back to default
            }
        }

        // Fall back to the conventional default location
        return $@"C:\Program Files\Autodesk\Revit {revitVersion}\Revit.exe";
    }

    /// <summary>
    /// Launches a hidden Revit instance and returns the process
    /// </summary>
    /// <param name="revitVersion">The Revit version to launch</param>
    /// <param name="logger">Optional logger for sending informational messages</param>
    /// <returns>The launched Revit process</returns>
    private static Process LaunchHiddenRevit(string revitVersion, ILogger? logger)
    {
        return LaunchHiddenRevit(revitVersion, logger, null);
    }

    /// <summary>
    /// Launches a hidden Revit instance and returns the process
    /// </summary>
    /// <param name="revitVersion">The Revit version to launch</param>
    /// <param name="logger">Optional logger for sending informational messages</param>
    /// <param name="customExecutablePath">Optional custom path to Revit.exe. If null, uses default path.</param>
    /// <returns>The launched Revit process</returns>
    private static Process LaunchHiddenRevit(string revitVersion, ILogger? logger, string? customExecutablePath)
    {
        var revitExePath = customExecutablePath ?? GetRevitExecutablePath(revitVersion);

        if (!File.Exists(revitExePath))
        {
            throw new FileNotFoundException($"Revit executable not found at: {revitExePath}");
        }

        logger?.LogInformation($"PipeClientHelper: Launching hidden Revit {revitVersion} from: {revitExePath}");

        var psi = new ProcessStartInfo
        {
            FileName = revitExePath,
            Arguments = "/nosplash",
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var revitProc = Process.Start(psi);
        if (revitProc == null)
        {
            throw new InvalidOperationException($"Failed to start Revit process from: {revitExePath}");
        }

        logger?.LogInformation($"PipeClientHelper: Revit process started with ID: {revitProc.Id}");

        // Track this process for cleanup
        TrackLaunchedRevitProcess(revitProc.Id, logger);

        // Wait for main window to initialize
        logger?.LogInformation("PipeClientHelper: Waiting for Revit main window to initialize...");
        int waitTimeMs = 0;
        const int maxWaitTimeMs = 300000; // 5 minutes
        const int pollIntervalMs = 500;

        while (revitProc.MainWindowHandle == IntPtr.Zero && waitTimeMs < maxWaitTimeMs)
        {
            if (revitProc.HasExited)
            {
                UntrackRevitProcess(revitProc.Id);
                throw new InvalidOperationException("Revit process exited unexpectedly during startup");
            }

            Thread.Sleep(pollIntervalMs);
            waitTimeMs += pollIntervalMs;
            revitProc.Refresh();
        }

        if (revitProc.MainWindowHandle != IntPtr.Zero)
        {
            logger?.LogInformation($"PipeClientHelper: Revit window handle found: {revitProc.MainWindowHandle}");
            logger?.LogInformation("PipeClientHelper: Minimizing Revit window to reduce visual disruption");
            ShowWindow(revitProc.MainWindowHandle, SW_MINIMIZE);
        }
        else
        {
            logger?.LogError($"PipeClientHelper: Revit window handle not found after {maxWaitTimeMs}ms. Process may still be initializing.");
        }

        return revitProc;
    }

    /// <summary>
    /// Waits for the Revit process to initialize its test infrastructure and become available for pipe connections
    /// </summary>
    /// <param name="revitProcess">The Revit process to wait for</param>
    /// <param name="normalizedAddinVersion">Normalized version string derived from the addin DLL filename</param>
    /// <param name="logger">Optional logger for sending informational messages</param>
    /// <param name="maxWaitTimeMs">Maximum time to wait in milliseconds</param>
    /// <returns>True if the pipe becomes available, false if timeout occurs</returns>
    private static bool WaitForRevitPipeAvailability(Process revitProcess, string normalizedAddinVersion, ILogger? logger, int maxWaitTimeMs = 60000)
    {
        logger?.LogInformation("PipeClientHelper: Waiting for Revit test infrastructure to initialize...");

        int waitTimeMs = 0;
        const int pollIntervalMs = 1000;

        while (waitTimeMs < maxWaitTimeMs)
        {
            if (revitProcess.HasExited)
            {
                logger?.LogError("PipeClientHelper: Revit process exited while waiting for pipe availability");
                return false;
            }

            try
            {
                // Use the addin's normalized version (from its filename) for the pipe name
                var pipeName = PipeNaming.GetPipeName(normalizedAddinVersion, revitProcess.Id);

                logger?.LogInformation($"PipeClientHelper: Checking for pipe availability: '{pipeName}'");

                using var testClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
                testClient.Connect(100); // Quick connection test

                logger?.LogInformation("PipeClientHelper: Revit test infrastructure is ready!");
                return true;
            }
            catch
            {
                // Pipe not ready yet, continue waiting
            }

            Thread.Sleep(pollIntervalMs);
            waitTimeMs += pollIntervalMs;

            if (waitTimeMs % 5000 == 0) // Log progress every 5 seconds
            {
                logger?.LogInformation($"PipeClientHelper: Still waiting for Revit test infrastructure... ({waitTimeMs / 1000}s elapsed)");
            }
        }

        logger?.LogError($"PipeClientHelper: Timeout waiting for Revit test infrastructure after {maxWaitTimeMs / 1000}s");
        return false;
    }

    /// <summary>
    /// Ensures the Revit addin is installed before attempting to connect
    /// </summary>
    /// <param name="revitVersion">The Revit version to install for</param>
    /// <param name="normalizedAddinVersion">Normalized version derived from the addin DLL filename</param>
    /// <param name="addinAssemblyPath">Path to the RevitAddin.Xunit DLL (may be null)</param>
    /// <param name="commonTool">Path to RevitTestFramework.Common.exe (may be null)</param>
    /// <param name="logger">Optional logger for informational messages</param>
    /// <returns>True if addin is installed or was successfully installed, false otherwise</returns>
    private static bool EnsureRevitAddinInstalled(string revitVersion, string normalizedAddinVersion, string? addinAssemblyPath, string? commonTool, ILogger? logger)
    {
        try
        {
            logger?.LogInformation($"PipeClientHelper: Checking if Revit addin is installed for version {revitVersion}");

            // Construct the manifest file path
            var addinDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                      "Autodesk", "Revit", "Addins", revitVersion);
            var manifestFile = Path.Combine(addinDir, $"RevitAddin.Xunit.{normalizedAddinVersion}.addin");

            if (File.Exists(manifestFile))
            {
                logger?.LogInformation($"PipeClientHelper: Revit addin manifest found: {manifestFile}");
                return true;
            }

            logger?.LogInformation($"PipeClientHelper: Revit addin manifest not found at: {manifestFile}");
            logger?.LogInformation("PipeClientHelper: Attempting to install addin automatically...");

            if (string.IsNullOrEmpty(commonTool))
            {
                logger?.LogError("PipeClientHelper: Could not find RevitTestFramework.Common.exe tool for automatic addin installation");
                return false;
            }

            // Run the tool to generate the addin manifest
            var arguments = string.IsNullOrEmpty(addinAssemblyPath)
                ? $"generate-manifest --output \"{addinDir}\""
                : $"generate-manifest --output \"{addinDir}\" --assembly \"{addinAssemblyPath}\"";
            logger?.LogInformation($"PipeClientHelper: Running addin installation: {commonTool} {arguments}");

            var psi = new ProcessStartInfo
            {
                FileName = commonTool,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process != null)
            {
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();

                process.WaitForExit();

                if (process.ExitCode == 0)
                {
                    logger?.LogInformation("PipeClientHelper: Addin installation completed successfully");
                    if (!string.IsNullOrEmpty(output))
                    {
                        logger?.LogInformation($"PipeClientHelper: Installation output: {output}");
                    }
                    return true;
                }
                else
                {
                    logger?.LogError($"PipeClientHelper: Addin installation failed with exit code {process.ExitCode}");
                    if (!string.IsNullOrEmpty(error))
                    {
                        logger?.LogError($"PipeClientHelper: Installation error: {error}");
                    }
                    return false;
                }
            }
            else
            {
                logger?.LogError("PipeClientHelper: Failed to start addin installation process");
                return false;
            }
        }
        catch (Exception ex)
        {
            logger?.LogError($"PipeClientHelper: Error during addin installation: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Finds the RevitTestFramework.Common.exe tool for automatic addin installation
    /// </summary>
    /// <param name="logger">Optional logger for informational messages</param>
    /// <returns>Path to the tool, or null if not found</returns>
    private static string? FindRevitTestFrameworkCommonTool(ILogger? logger)
    {
        var assembly = System.Reflection.Assembly.GetExecutingAssembly();
        string assemblyDirectory = Path.GetDirectoryName(assembly.Location) ?? throw new InvalidOperationException("Could not determine assembly location");
        // Use the raw informational version (lowercased, build-metadata stripped) for the NuGet cache
        // path. The NuGet cache folder uses the original package version string without the +<sha>
        // build metadata suffix (e.g. "2027.1.1-pullrequest0020.12").
        var rawInformationalVersion = PipeNaming.GetAssemblyInformationalVersion(assembly)
            .ToLowerInvariant()
            .Split('+')[0];
        var nugetCachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                          ".nuget", "packages", "revitxunit.testadapter", rawInformationalVersion, "content", "RevitAddin");

        // Try to find RevitTestFramework.Common.exe in various locations
        var searchLocations = new[]
        {
            // Same directory as current assembly — works when RevitTestFramework.Common.exe is
            // included in build/{tfm}/ of the NuGet package and copied to output via props.
            assemblyDirectory,
#if DEBUG
            // Relative path for project-reference (non-NuGet) builds in debug mode
            Path.Combine(assemblyDirectory, "..", "..", "..", "..", "RevitAddin.Xunit", "bin", "Debug", "net10.0-windows7.0"),
#endif
            // NuGet package cache fallback
            nugetCachePath
        };

        foreach (var location in searchLocations.Where(l => !string.IsNullOrEmpty(l)))
        {
            try
            {
                if (Directory.Exists(location))
                {
                    var toolFiles = Directory.GetFiles(location, "RevitTestFramework.Common*.exe");
                    if (toolFiles.Length > 0)
                    {
                        logger?.LogInformation($"PipeClientHelper: Found RevitTestFramework.Common tool at: {toolFiles[0]}");
                        return toolFiles[0];
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.LogError($"PipeClientHelper: Error searching for tool in {location}: {ex.Message}");
            }
        }

        logger?.LogError("PipeClientHelper: RevitTestFramework.Common.exe not found in any search location");
        return null;
    }

    /// <summary>
    /// Finds the RevitAddin.Xunit assembly for use with generate-manifest --assembly
    /// </summary>
    private static string? FindRevitAddinXunitAssembly(string revitVersion, string? commonToolPath, ILogger? logger)
    {
        var assembly = System.Reflection.Assembly.GetExecutingAssembly();
        string assemblyDirectory = Path.GetDirectoryName(assembly.Location) ?? "";

        var searchLocations = new List<string> { assemblyDirectory };

        // If we know where the common tool is AND it's in a NuGet cache build/{tfm} folder,
        // derive content/RevitAddin from the package version directory.
        // Tool path: .nuget/packages/revitxunit.testadapter/{version}/build/{tfm}/RevitTestFramework.Common.exe
        // Content path: .nuget/packages/revitxunit.testadapter/{version}/content/RevitAddin/
        if (!string.IsNullOrEmpty(commonToolPath))
        {
            var toolDir = Path.GetDirectoryName(commonToolPath); // .../build/{tfm} or output dir
            if (toolDir != null)
            {
                // Check two levels up (build/{tfm}) to see if it's a NuGet package structure
                var buildDir = Path.GetDirectoryName(toolDir);
                if (buildDir != null && Path.GetFileName(buildDir).Equals("build", StringComparison.OrdinalIgnoreCase))
                {
                    var packageVersionDir = Path.GetDirectoryName(buildDir);
                    if (packageVersionDir != null)
                    {
                        searchLocations.Add(Path.Combine(packageVersionDir, "content", "RevitAddin"));
                    }
                }
            }
        }

        // Also search NuGet package cache using the raw informational version
        var rawInformationalVersion = PipeNaming.GetAssemblyInformationalVersion(assembly)
            .ToLowerInvariant()
            .Split('+')[0];
        if (rawInformationalVersion.StartsWith(revitVersion + ".", StringComparison.OrdinalIgnoreCase))
        {
            var nugetContentPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".nuget", "packages", "revitxunit.testadapter", rawInformationalVersion, "content", "RevitAddin");
            searchLocations.Add(nugetContentPath);
        }

        // Also try scanning all versions of the package in NuGet cache
        // Prefer versions matching the requested Revit year.
        var revitYearPrefix = revitVersion + ".";
        var nugetPackagePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".nuget", "packages", "revitxunit.testadapter");
        if (Directory.Exists(nugetPackagePath))
        {
            // Put matching Revit-year versions first
            var versionDirs = Directory.GetDirectories(nugetPackagePath)
                .OrderByDescending(d => Path.GetFileName(d).StartsWith(revitYearPrefix, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(d => d);
            foreach (var versionDir in versionDirs)
            {
                searchLocations.Add(Path.Combine(versionDir, "content", "RevitAddin"));
            }
        }

        foreach (var location in searchLocations.Where(l => !string.IsNullOrEmpty(l)))
        {
            try
            {
                if (!Directory.Exists(location)) continue;
                var matches = Directory.GetFiles(location, "RevitAddin.Xunit*.dll");
                if (matches.Length > 0)
                {
                    logger?.LogInformation($"PipeClientHelper: Found RevitAddin.Xunit assembly at: {matches[0]}");
                    return matches[0];
                }
            }
            catch { }
        }
        logger?.LogInformation("PipeClientHelper: RevitAddin.Xunit assembly not found; tool will auto-detect");
        return null;
    }

    /// <summary>
    /// Finds the RevitDebuggerHelper.exe for debugger operations
    /// </summary>
    /// <param name="logger">Optional logger for informational messages</param>
    /// <returns>Path to the debugger helper, or null if not found</returns>
    private static string? FindDebuggerHelper(ILogger? logger)
    {
        var configuration = AppDomain.CurrentDomain.BaseDirectory.Contains("Debug", StringComparison.OrdinalIgnoreCase)
             ? "Debug"
             : "Release";

        // Look for the helper executable in common locations
        var helperPaths = new[]
        {
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RevitDebuggerHelper.exe"),
            // Navigate from test assembly location to workspace root, then to helper
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "RevitDebuggerHelper", "bin", configuration, "net48", "RevitDebuggerHelper.exe"),
            "RevitDebuggerHelper.exe", // Try PATH
        };

        foreach (var path in helperPaths)
        {
            if (File.Exists(path))
            {
                logger?.LogInformation($"PipeClientHelper: Found helper at: {path}");
                return path;
            }
        }

        return null;
    }

    /// <summary>
    /// Connects to an existing Revit instance or launches a new one
    /// </summary>
    /// <param name="revitVersion">The Revit version to connect to</param>
    /// <param name="logger">Optional logger for informational messages</param>
    /// <returns>Connection result with client stream and process ID</returns>
    public static RevitConnectionResult ConnectOrLaunchRevit(string revitVersion, ILogger? logger)
    {
        logger?.LogInformation($"PipeClientHelper: Attempting to connect to Revit {revitVersion}");

        // Discover the addin DLL and derive the normalized version from its filename.
        // Both the client (here) and the server (IsolatedPipeServerHandler) use the filename
        // to get a Revit-year-prefixed version (e.g. 2027.1.1.2012), which ensures that
        // versions are globally unique across Revit years and supports PR builds.
        var commonTool = FindRevitTestFrameworkCommonTool(logger);
        var addinDllPath = FindRevitAddinXunitAssembly(revitVersion, commonTool, logger);
        var normalizedAddinVersion = GetNormalizedVersionFromAddinPath(addinDllPath, logger);
        logger?.LogInformation($"PipeClientHelper: Using addin version: {normalizedAddinVersion}");

        // Ensure the addin is installed
        if (!EnsureRevitAddinInstalled(revitVersion, normalizedAddinVersion, addinDllPath, commonTool, logger))
        {
            throw new InvalidOperationException($"Failed to ensure Revit addin is installed for version {revitVersion}");
        }

        // Try to connect to existing Revit instances first
        var existingConnection = ConnectToExistingRevitInstance(normalizedAddinVersion, logger);
        if (existingConnection != null)
        {
            return existingConnection;
        }

        // No existing instance found, launch a new one
        logger?.LogInformation("PipeClientHelper: No existing Revit instance found, launching new instance");
        var revitProcess = LaunchHiddenRevit(revitVersion, logger);

        // Wait for the test infrastructure to be available
        if (!WaitForRevitPipeAvailability(revitProcess, normalizedAddinVersion, logger))
        {
            // Clean up the launched process if pipe isn't available
            try
            {
                revitProcess.Kill();
                UntrackRevitProcess(revitProcess.Id);
            }
            catch (Exception ex)
            {
                logger?.LogError($"PipeClientHelper: Error cleaning up failed Revit process: {ex.Message}");
            }

            throw new InvalidOperationException("Revit test infrastructure failed to initialize");
        }

        // Connect to the newly launched instance
        var newConnection = ConnectToSpecificRevitProcess(revitProcess.Id, normalizedAddinVersion, logger);
        if (newConnection == null)
        {
            throw new InvalidOperationException($"Failed to connect to newly launched Revit process {revitProcess.Id}");
        }

        return newConnection;
    }

    /// <summary>
    /// Returns the normalized version string derived from the addin DLL's filename.
    /// Falls back to the Contracts assembly version when no addin DLL is available.
    /// </summary>
    private static string GetNormalizedVersionFromAddinPath(string? addinDllPath, ILogger? logger)
    {
        if (!string.IsNullOrEmpty(addinDllPath) && File.Exists(addinDllPath))
        {
            var rawVersion = PipeNaming.GetVersionFromAssemblyFile(addinDllPath);
            return VersionNormalizationUtils.NormalizeVersion(rawVersion);
        }
        logger?.LogInformation("PipeClientHelper: Addin DLL not found; falling back to Contracts assembly version");
        return GetCurrentAssemblyVersion();
    }

    /// <summary>
    /// Attempts to connect to an existing Revit instance using the given addin version.
    /// </summary>
    /// <param name="normalizedAddinVersion">Normalized version derived from the addin DLL filename</param>
    /// <param name="logger">Optional logger for informational messages</param>
    /// <returns>Connection result if successful, null if no suitable instance found</returns>
    private static RevitConnectionResult? ConnectToExistingRevitInstance(string normalizedAddinVersion, ILogger? logger)
    {
        try
        {
            var revitProcesses = Process.GetProcessesByName("Revit");
            logger?.LogInformation($"PipeClientHelper: Found {revitProcesses.Length} running Revit processes");

            foreach (var process in revitProcesses)
            {
                try
                {
                    var connection = ConnectToSpecificRevitProcess(process.Id, normalizedAddinVersion, logger);
                    if (connection != null)
                    {
                        logger?.LogInformation($"PipeClientHelper: Successfully connected to existing Revit process {process.Id}");
                        return connection;
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogError($"PipeClientHelper: Failed to connect to Revit process {process.Id}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogError($"PipeClientHelper: Error finding existing Revit instances: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Attempts to connect to a specific Revit process using the given addin version.
    /// </summary>
    /// <param name="processId">The process ID to connect to</param>
    /// <param name="normalizedAddinVersion">Normalized version derived from the addin DLL filename</param>
    /// <param name="logger">Optional logger for informational messages</param>
    /// <returns>Connection result if successful, null if connection failed</returns>
    private static RevitConnectionResult? ConnectToSpecificRevitProcess(int processId, string normalizedAddinVersion, ILogger? logger)
    {
        try
        {
            var pipeName = PipeNaming.GetPipeName(normalizedAddinVersion, processId);

            logger?.LogInformation($"PipeClientHelper: Attempting to connect to pipe: {pipeName}");

            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);

            // Try to connect with a reasonable timeout
            client.Connect(5000); // 5 second timeout

            logger?.LogInformation($"PipeClientHelper: Successfully connected to Revit process {processId}");
            return new RevitConnectionResult(client, processId);
        }
        catch (Exception ex)
        {
            logger?.LogError($"PipeClientHelper: Failed to connect to Revit process {processId}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Sends a streaming command using the new connection method with Revit version
    /// </summary>
    /// <param name="command">The pipe command to send</param>
    /// <param name="handleLine">Action to handle each line of response</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <param name="revitVersion">The Revit version to connect to</param>
    /// <param name="logger">Optional logger for sending informational messages to test console</param>
    public static void SendCommandStreaming(PipeCommand command, Action<string> handleLine, CancellationToken cancellationToken, string revitVersion, ILogger? logger)
    {
        using var cancelServer = new NamedPipeServerStream(command.CancelPipe, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connectionResult = ConnectOrLaunchRevit(revitVersion, logger);
        using var client = connectionResult.Client;

        // Track if we attached the debugger so we can detach it later
        bool debuggerAttached = false;

        // If debug mode is enabled and debugger is attached, attempt to attach debugger to the specific Revit process
        if (command.Debug && Debugger.IsAttached)
        {
            TryAttachDebuggerToRevit(connectionResult.ProcessId, logger, command);
            debuggerAttached = true;
        }

        var json = JsonSerializer.Serialize(command);

        // Create StreamWriter with improved exception handling for disposal
        StreamWriter? sw = null;
        try
        {
            sw = new StreamWriter(client, leaveOpen: true);
            sw.WriteLine(json);
            sw.Flush();
        }
        catch (ObjectDisposedException)
        {
            // Pipe was already closed, ignore disposal issues
            logger?.LogInformation("PipeClientHelper: Pipe was already closed when trying to write command");
        }
        catch (IOException ex) when (ex.Message.Contains("Pipe is broken") || ex.Message.Contains("pipe has been ended"))
        {
            // Pipe is broken, ignore and continue with cleanup
            logger?.LogInformation("PipeClientHelper: Pipe was broken when trying to write command");
        }
        finally
        {
            if (sw != null)
            {
                try
                {
                    sw.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore disposal exceptions when pipe is already closed
                }
                catch (IOException ex) when (ex.Message.Contains("Pipe is broken") || ex.Message.Contains("pipe has been ended"))
                {
                    // Ignore pipe broken exceptions during disposal
                    logger?.LogInformation("PipeClientHelper: Pipe was broken during StreamWriter disposal - this is expected during cleanup");
                }
                catch (Exception ex)
                {
                    // Log other unexpected exceptions but don't rethrow
                    logger?.LogError($"PipeClientHelper: Unexpected error during StreamWriter disposal: {ex.Message}");
                }
            }
        }

        _ = Task.Run(async () =>
        {
            await cancelServer.WaitForConnectionAsync().ConfigureAwait(false);
            await Task.Run(() =>
            {
                cancellationToken.WaitHandle.WaitOne();
                if (cancelServer.IsConnected)
                {
                    try
                    {
                        using var cw = new StreamWriter(cancelServer);
                        cw.WriteLine("CANCEL");
                        cw.Flush();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Cancel server was already disposed
                    }
                    catch (IOException ex) when (ex.Message.Contains("Pipe is broken") || ex.Message.Contains("pipe has been ended"))
                    {
                        // Cancel pipe is broken, ignore
                    }
                    catch (Exception ex)
                    {
                        logger?.LogError($"PipeClientHelper: Error writing to cancel pipe: {ex.Message}");
                    }
                }
            });
        });

        // Revit ends its answer with the line "END". If the pipe closes before it, the run is not complete.
        var endReceived = false;

        try
        {
            using var sr = new StreamReader(client);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                handleLine(line);
                if (line == "END")
                {
                    endReceived = true;
                    logger?.LogInformation("PipeClientHelper: Test execution completed - END signal received");
                    break;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Reader was already disposed, ignore
            logger?.LogInformation("PipeClientHelper: StreamReader was already disposed");
        }
        catch (IOException ex) when (ex.Message.Contains("Pipe is broken") || ex.Message.Contains("pipe has been ended"))
        {
            // Pipe is broken during reading, this is expected during cleanup
            logger?.LogInformation("PipeClientHelper: Pipe was broken during reading - this is expected during cleanup");
        }
        finally
        {
            // Clean up launched Revit processes after test execution is complete
            logger?.LogInformation("PipeClientHelper: Test execution finished - cleaning up launched Revit processes");
            CleanupLaunchedRevitProcesses(logger);

            // Handle debugger detachment after test execution is completed
            if (debuggerAttached)
            {
                var disableAutoDetach = Environment.GetEnvironmentVariable("REVIT_DEBUG_DISABLE_AUTO_DETACH");
                if (string.IsNullOrEmpty(disableAutoDetach) || disableAutoDetach.ToLower() != "true")
                {
                    logger?.LogInformation("PipeClientHelper: Test execution finished - initiating debugger detachment");

                    // Try immediate detachment first
                    TryDetachDebuggerUsingHelper(connectionResult.ProcessId, logger, command);

                    // Also track for shutdown detachment as backup
                    TrackProcessForDetachment(connectionResult.ProcessId);

                    // Give it a moment to complete, then untrack if successful
                    Task.Delay(1000).ContinueWith(_ =>
                    {
                        // Untrack after delay - if immediate detachment worked, this ensures
                        // we don't try again during shutdown
                        UntrackProcessForDetachment(connectionResult.ProcessId);
                    });
                }
                else
                {
                    logger?.LogInformation("PipeClientHelper: Automatic debugger detachment disabled via REVIT_DEBUG_DISABLE_AUTO_DETACH environment variable");
                }
            }
        }

        // Without this error, a run that Revit did not finish would count only the results received so far,
        // and would pass when none of them is a failure. A canceled run has no end signal either: it is not an error.
        if (!endReceived && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Revit (process {connectionResult.ProcessId}) closed the connection before the end of the test run. " +
                "The results are incomplete: a test without a result did not run or did not finish.");
        }
    }

    /// <summary>
    /// Attempts to attach the current debugger to a specific Revit process
    /// </summary>
    /// <param name="processId">The specific Revit process ID to attach to</param>
    /// <param name="logger">Optional logger for sending informational messages</param>
    /// <param name="command">Optional pipe command containing test assembly and method information for improved VS instance detection</param>
    private static void TryAttachDebuggerToRevit(int processId, ILogger? logger, PipeCommand? command)
    {
        try
        {
            logger?.LogInformation($"PipeClientHelper: Attempting to attach debugger to specific Revit process {processId}...");

            var revitProcess = Process.GetProcessById(processId);
            if (revitProcess == null || revitProcess.HasExited)
            {
                logger?.LogInformation($"PipeClientHelper: Revit process {processId} not found or has exited");
                return;
            }

            logger?.LogInformation($"PipeClientHelper: Found Revit process {processId} ({revitProcess.ProcessName})");

            logger?.LogInformation("PipeClientHelper: Attempting to attach debugger to Revit");
            // Try using the .NET Framework helper application
            TryAttachDebuggerUsingHelper(processId, logger, command);
        }
        catch (ArgumentException)
        {
            logger?.LogError($"PipeClientHelper: Revit process {processId} not found");
        }
        catch (Exception ex)
        {
            logger?.LogError($"PipeClientHelper: Failed to attach debugger to Revit process {processId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Helper result for debugger helper operations
    /// </summary>
    private record DebuggerHelperResult(bool Success, string? Output, string? Error, int ExitCode);

    /// <summary>
    /// Executes the debugger helper with the specified arguments
    /// </summary>
    /// <param name="helperPath">Path to the helper executable</param>
    /// <param name="arguments">Arguments to pass to the helper</param>
    /// <param name="timeoutMs">Timeout in milliseconds</param>
    /// <param name="logger">Optional logger</param>
    /// <returns>Result of the helper execution</returns>
    private static DebuggerHelperResult ExecuteDebuggerHelper(string helperPath, string arguments, int timeoutMs, ILogger? logger)
    {
        var psi = new ProcessStartInfo
        {
            FileName = helperPath,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        if (process == null)
        {
            return new DebuggerHelperResult(false, null, "Failed to start debugger helper process", -1);
        }

        bool completed = process.WaitForExit(timeoutMs);

        if (!completed)
        {
            try
            {
                process.Kill();
            }
            catch (Exception killEx)
            {
                logger?.LogInformation($"PipeClientHelper: Failed to kill timed-out helper: {killEx.Message}");
            }
            return new DebuggerHelperResult(false, null, $"Helper timed out after {timeoutMs}ms", -1);
        }

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();

        return new DebuggerHelperResult(process.ExitCode == 0, output, error, process.ExitCode);
    }

    /// <summary>
    /// Attempts to attach debugger using the .NET Framework helper application
    /// </summary>
    /// <param name="processId">The process ID to attach to</param>
    /// <param name="logger">Optional logger</param>
    /// <param name="command">Optional pipe command containing test assembly and method information for improved VS instance detection</param>
    private static void TryAttachDebuggerUsingHelper(int processId, ILogger? logger, PipeCommand? command)
    {
        try
        {
            logger?.LogInformation($"PipeClientHelper: Attempting to attach debugger using helper application to process {processId}");

            var helperPath = FindDebuggerHelper(logger);
            if (string.IsNullOrEmpty(helperPath))
            {
                logger?.LogInformation("PipeClientHelper: RevitDebuggerHelper.exe not found in expected locations");
                logger?.LogInformation($"PipeClientHelper: To debug Revit tests, manually attach debugger to Revit.exe process ID {processId}");
                return;
            }

            // Try to find the Visual Studio process that initiated the test run
            var vsProcessId = FindVisualStudioProcessForTestRun(logger, command);
            var arguments = vsProcessId.HasValue
                ? $"{processId} --vs-process {vsProcessId.Value}"
                : processId.ToString();

            var result = ExecuteDebuggerHelper(helperPath, arguments, 10000, logger);

            if (result.Success)
            {
                logger?.LogInformation($"PipeClientHelper: Successfully attached debugger to process {processId}");
                if (!string.IsNullOrEmpty(result.Output))
                {
                    logger?.LogInformation($"PipeClientHelper: Helper output: {result.Output.Trim()}");
                }
            }
            else
            {
                logger?.LogError($"PipeClientHelper: Helper failed with exit code {result.ExitCode}");
                if (!string.IsNullOrEmpty(result.Error))
                {
                    logger?.LogError($"PipeClientHelper: Helper error: {result.Error.Trim()}");
                }
                if (!string.IsNullOrEmpty(result.Output))
                {
                    logger?.LogInformation($"PipeClientHelper: Helper output: {result.Output.Trim()}");
                }

                // Fallback to manual attachment message
                logger?.LogInformation($"PipeClientHelper: To debug Revit tests, manually attach debugger to Revit.exe process ID {processId}");
            }
        }
        catch (Exception ex)
        {
            logger?.LogError($"PipeClientHelper: Error using debugger helper: {ex.Message}");
            logger?.LogInformation($"PipeClientHelper: To debug Revit tests, manually attach debugger to Revit.exe process ID {processId}");
        }
    }

    /// <summary>
    /// Attempts to detach debugger using the .NET Framework helper application
    /// </summary>
    /// <param name="processId">The process ID to detach from</param>
    /// <param name="logger">Optional logger</param>
    /// <param name="command">Optional pipe command containing test assembly and method information for improved VS instance detection</param>
    private static void TryDetachDebuggerUsingHelper(int processId, ILogger? logger, PipeCommand? command = null)
    {
        try
        {
            logger?.LogInformation($"PipeClientHelper: Attempting to detach debugger from process {processId} using helper application");

            var helperPath = FindDebuggerHelper(logger);
            if (string.IsNullOrEmpty(helperPath))
            {
                logger?.LogInformation("PipeClientHelper: RevitDebuggerHelper.exe not found - skipping debugger detachment");
                return;
            }

            // Check if we should use synchronous detachment (more reliable but may delay test host exit)
            var useSyncDetach = Environment.GetEnvironmentVariable("REVIT_DEBUG_SYNC_DETACH");
            bool useSynchronousDetachment = !string.IsNullOrEmpty(useSyncDetach) && useSyncDetach.ToLower() == "true";

            if (useSynchronousDetachment)
            {
                // Synchronous detachment - blocks until completion but more reliable
                logger?.LogInformation("PipeClientHelper: Using synchronous debugger detachment (REVIT_DEBUG_SYNC_DETACH=true)");

                try
                {
                    var vsProcessId = FindVisualStudioProcessForTestRun(logger, command);
                    var arguments = vsProcessId.HasValue
                        ? $"--detach {processId} --vs-process {vsProcessId.Value}"
                        : $"--detach {processId}";

                    var result = ExecuteDebuggerHelper(helperPath, arguments, 8000, logger); // Longer timeout for sync

                    if (result.Success)
                    {
                        logger?.LogInformation($"PipeClientHelper: Successfully detached debugger from process {processId} (synchronous)");
                    }
                    else
                    {
                        logger?.LogInformation($"PipeClientHelper: Synchronous detachment completed with exit code {result.ExitCode}");
                    }
                }
                catch (Exception syncEx)
                {
                    logger?.LogInformation($"PipeClientHelper: Error in synchronous debugger detachment: {syncEx.Message}");
                }
            }
            else
            {
                // Asynchronous detachment using independent process (default)
                logger?.LogInformation("PipeClientHelper: Using asynchronous debugger detachment (set REVIT_DEBUG_SYNC_DETACH=true for synchronous)");

                try
                {
                    // Try to find the Visual Studio process that initiated the test run
                    var vsProcessId = FindVisualStudioProcessForTestRun(logger, command);
                    var arguments = vsProcessId.HasValue
                        ? $"--detach {processId} --vs-process {vsProcessId.Value}"
                        : $"--detach {processId}";

                    var psi = new ProcessStartInfo
                    {
                        FileName = helperPath,
                        Arguments = arguments,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = false,
                        RedirectStandardError = false
                    };

                    logger?.LogInformation($"PipeClientHelper: Starting independent detachment process: {helperPath} {arguments}");

                    // Start the process and let it run independently
                    var detachProcess = Process.Start(psi);
                    if (detachProcess != null)
                    {
                        logger?.LogInformation($"PipeClientHelper: Debugger detachment process started independently (PID: {detachProcess.Id})");
                        // Don't wait for it to complete - let it run independently
                    }
                    else
                    {
                        logger?.LogInformation("PipeClientHelper: Failed to start debugger detachment process");
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogInformation($"PipeClientHelper: Error starting independent debugger detachment: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogInformation($"PipeClientHelper: Error starting debugger helper for detachment: {ex.Message}");
        }
    }

    /// <summary>
    /// Attempts to find the Visual Studio process that initiated the current test run
    /// by walking up the process tree and looking for devenv.exe, with enhanced fallback using solution name matching
    /// </summary>
    /// <param name="logger">Optional logger for diagnostic information</param>
    /// <param name="command">Optional pipe command containing test assembly and method information for improved VS instance detection</param>
    /// <returns>Visual Studio process ID if found, null otherwise</returns>
    private static int? FindVisualStudioProcessForTestRun(ILogger? logger, PipeCommand? command = null)
    {
        try
        {
            logger?.LogInformation("PipeClientHelper: Attempting to find Visual Studio process that initiated test run");

            var currentProcess = Process.GetCurrentProcess();
            var currentProcessId = currentProcess.Id;

            logger?.LogInformation($"PipeClientHelper: Starting from current process: {currentProcess.ProcessName} (ID: {currentProcessId})");

            // Walk up the process tree to find devenv.exe
            var checkedProcesses = new HashSet<int>();
            var processToCheck = currentProcess;

            while (processToCheck != null && !checkedProcesses.Contains(processToCheck.Id))
            {
                checkedProcesses.Add(processToCheck.Id);

                try
                {
                    var processName = processToCheck.ProcessName;
                    logger?.LogInformation($"PipeClientHelper: Checking process: {processName} (ID: {processToCheck.Id})");

                    // Check if this is a Visual Studio process
                    if (processName.Equals("devenv", StringComparison.OrdinalIgnoreCase))
                    {
                        logger?.LogInformation($"PipeClientHelper: Found Visual Studio process: {processName} (ID: {processToCheck.Id})");
                        return processToCheck.Id;
                    }

                    // Get parent process
                    var parentPid = GetParentProcessId(processToCheck.Id);
                    if (parentPid == 0 || parentPid == processToCheck.Id)
                    {
                        logger?.LogInformation($"PipeClientHelper: Reached top of process tree or circular reference");
                        break;
                    }

                    processToCheck = Process.GetProcessById(parentPid);
                }
                catch (ArgumentException)
                {
                    logger?.LogInformation($"PipeClientHelper: Parent process not found or exited");
                    break;
                }
                catch (Exception ex)
                {
                    logger?.LogInformation($"PipeClientHelper: Error accessing process: {ex.Message}");
                    break;
                }
            }

            // Enhanced fallback: If we didn't find devenv.exe in the process tree, look for any running devenv.exe processes
            // and try to match based on solution name in MainWindowTitle
            logger?.LogInformation("PipeClientHelper: Visual Studio not found in process tree, checking for any devenv.exe processes");

            var devenvProcesses = Process.GetProcessesByName("devenv");
            if (devenvProcesses.Length > 0)
            {
                logger?.LogInformation($"PipeClientHelper: Found {devenvProcesses.Length} running Visual Studio process(es)");

                // Try to extract solution/project names from the test assembly and test methods
                var candidateSolutionNames = ExtractCandidateSolutionNames(command, logger);

                // Try to find a Visual Studio instance with matching solution name in MainWindowTitle
                var matchedProcess = FindVisualStudioByMainWindowTitle(devenvProcesses, candidateSolutionNames, logger);
                if (matchedProcess != null)
                {
                    return matchedProcess.Id;
                }

                // Fallback to first Visual Studio process if no title match found
                var devenvProcess = devenvProcesses[0];
                logger?.LogInformation($"PipeClientHelper: No MainWindowTitle match found, using first Visual Studio process: devenv.exe (ID: {devenvProcess.Id})");
                return devenvProcess.Id;
            }

            logger?.LogInformation("PipeClientHelper: No Visual Studio process found");
            return null;
        }
        catch (Exception ex)
        {
            logger?.LogInformation($"PipeClientHelper: Error finding Visual Studio process: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Extracts candidate solution names from test assembly path and test method namespaces
    /// </summary>
    /// <param name="command">The pipe command containing test information</param>
    /// <param name="logger">Optional logger for diagnostic information</param>
    /// <returns>List of candidate solution names to match against</returns>
    private static List<string> ExtractCandidateSolutionNames(PipeCommand? command, ILogger? logger)
    {
        var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (command == null)
        {
            logger?.LogInformation("PipeClientHelper: No command provided for solution name extraction");
            return candidateNames.ToList();
        }

        try
        {
            // Extract from test assembly path
            if (!string.IsNullOrEmpty(command.TestAssembly))
            {
                logger?.LogInformation($"PipeClientHelper: Extracting solution names from test assembly: {command.TestAssembly}");

                // Get assembly file name without extension
                var assemblyFileName = Path.GetFileNameWithoutExtension(command.TestAssembly);
                if (!string.IsNullOrEmpty(assemblyFileName))
                {
                    candidateNames.Add(assemblyFileName);
                    logger?.LogInformation($"PipeClientHelper: Added candidate from assembly name: {assemblyFileName}");
                }

                // Extract solution name from path segments (look for .sln in parent directories)
                var directory = Path.GetDirectoryName(command.TestAssembly);
                while (!string.IsNullOrEmpty(directory))
                {
                    var slnFiles = Directory.GetFiles(directory, "*.sln");
                    if (slnFiles.Length > 0)
                    {
                        foreach (var slnFile in slnFiles)
                        {
                            var solutionName = Path.GetFileNameWithoutExtension(slnFile);
                            candidateNames.Add(solutionName);
                            logger?.LogInformation($"PipeClientHelper: Added candidate from solution file: {solutionName}");
                        }
                        break; // Found solution files, stop looking
                    }
                    directory = Path.GetDirectoryName(directory);
                }
            }

            // Extract from test method namespaces
            if (command.TestMethods != null && command.TestMethods.Length > 0)
            {
                logger?.LogInformation($"PipeClientHelper: Extracting solution names from {command.TestMethods.Length} test method(s)");

                foreach (var testMethod in command.TestMethods)
                {
                    if (string.IsNullOrEmpty(testMethod)) continue;

                    // Extract namespace parts from fully qualified test name
                    // Format is typically: Namespace.ClassName.MethodName
                    var parts = testMethod.Split('.');
                    if (parts.Length >= 2)
                    {
                        // Try different combinations of namespace parts
                        var rootNamespace = parts[0];
                        candidateNames.Add(rootNamespace);

                        // Try first two parts combined
                        if (parts.Length >= 2)
                        {
                            var combinedNamespace = $"{parts[0]}.{parts[1]}";
                            candidateNames.Add(combinedNamespace);
                        }

                        logger?.LogInformation($"PipeClientHelper: Added candidates from test method namespace: {rootNamespace}");
                    }
                }
            }

            logger?.LogInformation($"PipeClientHelper: Extracted {candidateNames.Count} candidate solution names: {string.Join(", ", candidateNames)}");
        }
        catch (Exception ex)
        {
            logger?.LogInformation($"PipeClientHelper: Error extracting candidate solution names: {ex.Message}");
        }

        return candidateNames.ToList();
    }

    /// <summary>
    /// Finds Visual Studio process by matching MainWindowTitle against candidate solution names
    /// </summary>
    /// <param name="devenvProcesses">Array of Visual Studio processes to check</param>
    /// <param name="candidateSolutionNames">List of candidate solution names to match</param>
    /// <param name="logger">Optional logger for diagnostic information</param>
    /// <returns>Matching process or null if no match found</returns>
    private static Process? FindVisualStudioByMainWindowTitle(Process[] devenvProcesses, List<string> candidateSolutionNames, ILogger? logger)
    {
        if (candidateSolutionNames.Count == 0)
        {
            logger?.LogInformation("PipeClientHelper: No candidate solution names to match against");
            return null;
        }

        foreach (var process in devenvProcesses)
        {
            try
            {
                process.Refresh(); // Refresh to get current window title
                var mainWindowTitle = process.MainWindowTitle;

                if (string.IsNullOrEmpty(mainWindowTitle))
                {
                    logger?.LogInformation($"PipeClientHelper: Visual Studio process {process.Id} has no main window title");
                    continue;
                }

                logger?.LogInformation($"PipeClientHelper: Checking Visual Studio process {process.Id} with title: '{mainWindowTitle}'");

                // Check if any candidate solution name appears in the window title
                foreach (var candidateName in candidateSolutionNames)
                {
                    if (mainWindowTitle.Contains(candidateName, StringComparison.OrdinalIgnoreCase))
                    {
                        logger?.LogInformation($"PipeClientHelper: Found match! Visual Studio process {process.Id} title contains '{candidateName}'");
                        return process;
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.LogInformation($"PipeClientHelper: Error checking Visual Studio process {process.Id}: {ex.Message}");
                continue;
            }
        }

        logger?.LogInformation("PipeClientHelper: No Visual Studio process found with matching MainWindowTitle");
        return null;
    }

    /// <summary>
    /// Gets the parent process ID for a given process ID using WMI
    /// </summary>
    /// <param name="processId">The process ID</param>
    /// <returns>Parent process ID, or 0 if not found</returns>
    private static int GetParentProcessId(int processId)
    {
        try
        {
            // Use WMI to get parent process ID
            using (var searcher = new System.Management.ManagementObjectSearcher(
                $"SELECT ParentProcessId FROM Win32_Process WHERE ProcessId = {processId}"))
            {
                using (var results = searcher.Get())
                {
                    foreach (System.Management.ManagementObject result in results)
                    {
                        var parentPid = result["ParentProcessId"];
                        if (parentPid != null && uint.TryParse(parentPid.ToString(), out uint pid))
                        {
                            return (int)pid;
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // WMI not available or other error
        }

        return 0;
    }

    /// <summary>
    /// Gets the normalized assembly version for the current executing assembly
    /// Uses the informational version (includes pre-release info) with shared normalization utility for consistency
    /// </summary>
    /// <returns>Normalized assembly version string suitable for pipe names and manifest files</returns>
    private static string GetCurrentAssemblyVersion()
    {
        // Get the full informational version (includes pre-release info like "2025.1.1-pullrequest0020.10")
        var assemblyVersion = PipeNaming.GetCurrentAssemblyInformationalVersion();

        // Use the shared normalization utility to ensure consistency (always 4-part versions)
        return VersionNormalizationUtils.NormalizeVersion(assemblyVersion);
    }
}
