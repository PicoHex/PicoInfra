namespace PicoLog;

public sealed class ConsoleFormatter : ILogFormatter
{
    /// <summary>
    /// Thread-local <see cref="StringBuilder"/> cache for formatting hot paths.
    /// <para><b>ASYNC WARNING:</b> <see cref="ThreadStaticAttribute"/> does <b>not</b> flow across <c>await</c> boundaries.
    /// After an asynchronous continuation resumes on a different thread, <c>_cachedBuilder</c> will be <c>null</c> on the
    /// new thread, and the old instance becomes orphaned. This is safe by design — the worst case is a missed cache hit
    /// (allocating a fresh builder) — but callers in async paths should not rely on builder reuse.</para>
    /// </summary>
    [ThreadStatic]
    private static StringBuilder? _cachedBuilder;

    public string Format(LogEntry entry)
    {
        var sb = AcquireBuilder(Math.Max(128, (entry.Message?.Length ?? 0) + 64));

        try
        {
            sb.Append('[')
                .Append(
                    entry.Timestamp.ToString(
                        TimestampFormat,
                        System.Globalization.CultureInfo.InvariantCulture
                    )
                )
                .Append("] ")
                .Append(GetLevelText(entry.Level))
                .Append(' ');

            if (entry.EventId.Id != 0)
                sb.Append("[E").Append(entry.EventId.Id).Append("] ");

            sb.Append('[').Append(entry.Category).Append("] ");

            if (entry.MessageArgs?.Count > 0 && entry.MessageTemplate is not null)
                sb.AppendFormat(
                    System.Globalization.CultureInfo.CurrentCulture,
                    entry.MessageTemplate,
                    (object?[])entry.MessageArgs
                );
            else
                sb.Append(entry.Message);

            AppendProperties(sb, entry.Properties);

            if (entry.Exception is not null)
                sb.AppendLine().Append("EXCEPTION: ").Append(entry.Exception);

            if (entry.Scopes?.Count > 0)
            {
                sb.AppendLine().Append("SCOPES: [");
                AppendScopes(sb, entry.Scopes);
                sb.Append(']');
            }

            if (entry.ScopeProperties?.Count > 0)
            {
                sb.AppendLine().Append("SCOPE_PROPS:");
                AppendProperties(sb, entry.ScopeProperties);
            }

            return sb.ToString();
        }
        finally
        {
            ReleaseBuilder(sb);
        }
    }

    private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff";

    private static string GetLevelText(LogLevel level) =>
        level switch
        {
            LogLevel.Trace => "TRACE    ",
            LogLevel.Debug => "DEBUG    ",
            LogLevel.Info => "INFO     ",
            LogLevel.Notice => "NOTICE   ",
            LogLevel.Warning => "WARNING  ",
            LogLevel.Error => "ERROR    ",
            LogLevel.Critical => "CRITICAL ",
            LogLevel.Alert => "ALERT    ",
            LogLevel.Emergency => "EMERGENCY",
            _ => "NONE     ",
        };

    private static void AppendScopes(StringBuilder builder, IReadOnlyList<object> scopes)
    {
        for (var index = 0; index < scopes.Count; index++)
        {
            if (index > 0)
                builder.Append(" => ");

            builder.Append(scopes[index]);
        }
    }

    private static void AppendProperties(
        StringBuilder builder,
        IReadOnlyList<KeyValuePair<string, object?>>? properties
    )
    {
        if (properties is not { Count: > 0 })
            return;

        builder.Append(" {");

        for (var index = 0; index < properties.Count; index++)
        {
            if (index > 0)
                builder.Append(", ");

            var property = properties[index];
            builder.Append(property.Key).Append('=');
            AppendPropertyValue(builder, property.Value);
        }

        builder.Append('}');
    }

    private static void AppendPropertyValue(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append("null");
                return;
            case string text:
                builder.Append('"');
                AppendEscapedString(builder, text);
                builder.Append('"');
                return;
            case char character:
                builder.Append('"');
                AppendEscapedCharacter(builder, character);
                builder.Append('"');
                return;
            case IFormattable formattable:
                builder.Append(
                    formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture)
                );
                return;
            default:
                builder.Append(value);
                break;
        }
    }

    private static void AppendEscapedString(StringBuilder builder, string value)
    {
        foreach (var character in value)
            AppendEscapedCharacter(builder, character);
    }

    private static void AppendEscapedCharacter(StringBuilder builder, char character)
    {
        switch (character)
        {
            case '\\':
                builder.Append("\\\\");
                break;
            case '"':
                builder.Append("\\\"");
                break;
            case '\r':
                builder.Append("\\r");
                break;
            case '\n':
                builder.Append("\\n");
                break;
            case '\t':
                builder.Append("\\t");
                break;
            default:
                builder.Append(character);
                break;
        }
    }

    private static StringBuilder AcquireBuilder(int capacity)
    {
        var sb = _cachedBuilder;
        if (sb is not null)
        {
            _cachedBuilder = null;
            sb.Clear();
            if (sb.Capacity < capacity)
                sb.Capacity = capacity;
            return sb;
        }

        return new StringBuilder(capacity);
    }

    private static void ReleaseBuilder(StringBuilder sb)
    {
        _cachedBuilder = sb;
    }
}
