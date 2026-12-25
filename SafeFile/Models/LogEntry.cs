using System;
using Serilog.Events;

namespace SafeFile.Models;

public sealed record LogEntry(
    DateTimeOffset Timestamp,
    LogEventLevel Level,
    string Message,
    string? Exception)
{
    public string TimestampText => Timestamp.ToLocalTime()
        .ToString("yyyy-MM-dd HH:mm:ss.fff");

    public string LevelText => Level switch
    {
        LogEventLevel.Verbose => "VRB",
        LogEventLevel.Debug => "DBG",
        LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN",
        LogEventLevel.Error => "ERR",
        LogEventLevel.Fatal => "FTL",
        _ => Level.ToString().ToUpperInvariant()
    };

    public bool IsInformation => Level == LogEventLevel.Information;
    public bool IsWarning => Level == LogEventLevel.Warning;
    public bool IsError => Level is LogEventLevel.Error or LogEventLevel.Fatal;

    public string FullMessage => string.IsNullOrWhiteSpace(Exception)
        ? Message
        : $"{Message}{Environment.NewLine}{Exception}";
}
