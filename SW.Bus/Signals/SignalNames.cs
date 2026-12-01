using System;
using System.Text;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace SW.Bus;

internal static class SignalNames
{
    /// <summary>The header naming the signal's type: its contract when it declares one, else its short class name.</summary>
    internal const string TypeHeader = "signal-type";

    private const int MaxRoutingKeyBytes = 255;

    internal static string TypeName(Type type) => BasicPublisher.ContractOf(type) ?? type.Name;

    internal static void ValidateTopic(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
            throw new ArgumentException("A signal needs a topic.", nameof(topic));
        if (Encoding.UTF8.GetByteCount(topic) > MaxRoutingKeyBytes)
            throw new ArgumentException($"A topic is at most {MaxRoutingKeyBytes} bytes.", nameof(topic));
        if (topic.IndexOfAny(['*', '#']) >= 0)
            throw new ArgumentException($"'{topic}': '*' and '#' are for subscribing, not for sending.", nameof(topic));
    }

    internal static void ValidatePattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            throw new ArgumentException("A topic pattern can't be empty.", nameof(pattern));
        if (Encoding.UTF8.GetByteCount(pattern) > MaxRoutingKeyBytes)
            throw new ArgumentException($"A topic pattern is at most {MaxRoutingKeyBytes} bytes.", nameof(pattern));
    }
}

/// <summary>
/// Logs a warning at most once per interval and counts the ones it skipped, so a broker outage or a failing
/// receiver writes one line every so often instead of one per signal.
/// </summary>
internal sealed class ThrottledLog(ILogger logger, TimeSpan every)
{
    private long last;
    private int skipped;

    public void Warning(Exception exception, string message, params object[] args)
    {
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref last);
        if ((previous != 0 && now - previous < every.TotalMilliseconds) ||
            Interlocked.CompareExchange(ref last, now, previous) != previous)
        {
            Interlocked.Increment(ref skipped);
            return;
        }

        var count = Interlocked.Exchange(ref skipped, 0);
        logger.LogWarning(exception, count == 0 ? message : $"{message} ({count} more since the last report.)", args);
    }
}
