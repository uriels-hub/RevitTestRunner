namespace RevitTestFramework.Common;

/// <summary>
/// Writes to the pipe that carries the test results and the log messages from Revit to the test adapter.
/// </summary>
public static class PipeWriterExtensions
{
    /// <summary>
    /// Writes whole lines to the pipe and flushes it, as one operation.
    /// </summary>
    /// <remarks>
    /// The test runner and the loggers write to the same pipe from several threads, and the adapter reads it line
    /// by line: a line that another write cuts in two is lost. The lock is the writer itself, because it is the one
    /// object that all the writing code shares: this assembly can be loaded in more than one assembly load context,
    /// and a static lock would then exist once in each of them.
    /// </remarks>
    public static void WriteLinesToPipe(this StreamWriter writer, params string[] lines)
    {
        lock (writer)
        {
            foreach (var line in lines)
            {
                writer.WriteLine(line);
            }

            writer.Flush();
        }
    }
}
