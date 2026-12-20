using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Pragma.Accounts.Infrastructure.Helpers;

/// <summary>Options of the structured JSON console formatter.</summary>
public sealed class PragmaJsonFormatterOptions : ConsoleFormatterOptions
{
    /// <summary>Service name written on every line.</summary>
    public string ServiceName { get; set; } = "pragma-accounts";
}

/// <summary>
/// One JSON object per line with timestamp (UTC, ISO 8601), level, service, category, message,
/// correlation id, trace id and exception. Everything written passes through <see cref="SensitiveScrubber"/>.
/// </summary>
public sealed class PragmaJsonConsoleFormatter(IOptionsMonitor<PragmaJsonFormatterOptions> options, TimeProvider clock) : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "pragma-json";

    private const string DefaultTimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        ArgumentNullException.ThrowIfNull(textWriter);
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null && logEntry.Exception is null)
        {
            return;
        }

        var settings = options.CurrentValue;
        var timestampFormat = string.IsNullOrWhiteSpace(settings.TimestampFormat) ? DefaultTimestampFormat : settings.TimestampFormat.Trim();
        var correlationId = FindCorrelationId(scopeProvider);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("timestamp", clock.GetUtcNow().ToString(timestampFormat, System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteString("level", logEntry.LogLevel.ToString());
            writer.WriteString("service", settings.ServiceName);
            writer.WriteString("category", logEntry.Category);
            writer.WriteNumber("eventId", logEntry.EventId.Id);
            writer.WriteString("message", SensitiveScrubber.Scrub(message));
            if (correlationId is not null)
            {
                writer.WriteString("correlationId", SensitiveScrubber.Scrub(correlationId));
            }

            if (Activity.Current is { } activity)
            {
                writer.WriteString("traceId", activity.TraceId.ToString());
                writer.WriteString("spanId", activity.SpanId.ToString());
            }

            if (logEntry.Exception is { } exception)
            {
                writer.WriteString("exceptionType", exception.GetType().FullName);
                writer.WriteString("exception", SensitiveScrubber.Scrub(exception.ToString()));
            }

            writer.WriteEndObject();
        }

        textWriter.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
    }

    private static string? FindCorrelationId(IExternalScopeProvider? scopeProvider)
    {
        string? found = null;
        scopeProvider?.ForEachScope(
            (scope, _) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object>> pairs)
                {
                    foreach (var pair in pairs)
                    {
                        if (pair.Key == CorrelationIdMiddleware.BaggageKey)
                        {
                            found = pair.Value?.ToString();
                        }
                    }
                }
            },
            0);
        return found;
    }
}

public static class LoggingExtensions
{
    /// <summary>
    /// Registers the "pragma-json" console formatter. Select it with Logging:Console:FormatterName so each
    /// environment can choose (JSON in staging and production, readable text in local development).
    /// </summary>
    public static ILoggingBuilder AddPragmaJsonFormatter(this ILoggingBuilder logging, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(logging);
        logging.AddConsoleFormatter<PragmaJsonConsoleFormatter, PragmaJsonFormatterOptions>(o => o.ServiceName = serviceName);
        return logging;
    }
}
