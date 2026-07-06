using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace Socks5Forwarder.Logging;

// Custom minimal console formatter
public class CustomConsoleFormatter : ConsoleFormatter
{
    public const string FormatterName = "Custom";

    public CustomConsoleFormatter() : base(FormatterName) { }

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        string? message = logEntry.Formatter(logEntry.State, logEntry.Exception);

        if (logEntry.Exception == null && message == null)
        {
            return;
        }

        // Only print: timestamp + message content
        textWriter.Write($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} ");

        if (message != null)
        {
            textWriter.WriteLine(message);
        }

        // If there is an exception stack trace, also print it
        if (logEntry.Exception != null)
        {
            textWriter.WriteLine(logEntry.Exception.ToString());
        }
    }
}
