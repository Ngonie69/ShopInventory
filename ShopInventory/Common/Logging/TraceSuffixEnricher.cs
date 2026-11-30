using Serilog.Core;
using Serilog.Events;

namespace ShopInventory.Common.Logging;

/// <summary>
/// Puts the request's trace ID at the end of each log line written while serving a request.
/// </summary>
/// <remarks>
/// <para>
/// Every error response tells the caller to "use the traceId when reviewing server logs"
/// (<c>ProblemDetailsDefaults</c> sends <c>Activity.Current.Id</c>), and until now no line in the log
/// carried one. The 32-hex trace ID in that value is what this writes, so searching the log for it finds the
/// request.
/// </para>
/// <para>
/// A suffix on the message line rather than a new column, because the scripts that read these logs match the
/// timestamp in the first 23 characters and <c>[WRN]</c>/<c>[ERR]</c> after it. Lines written outside a
/// request (the jobs) carry no trace and end exactly as before.
/// </para>
/// </remarks>
public sealed class TraceSuffixEnricher : ILogEventEnricher
{
    public const string PropertyName = "TraceSuffix";

    /// <summary>The file layout: Serilog's default for files, with the suffix after the message.</summary>
    public const string OutputTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{" + PropertyName + ":l}{NewLine}{Exception}";

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (logEvent.TraceId is { } traceId)
        {
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty(PropertyName, $" [trace {traceId.ToHexString()}]"));
        }
    }
}
