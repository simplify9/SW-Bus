using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SW.Bus.RabbitMqExtensions;

namespace SW.Bus;

/// <summary>Options for sending signals (<see cref="ISignal"/>), set through <c>AddBusSignals</c>.</summary>
public sealed class SignalOptions
{
    /// <summary>
    /// How long a send may take, including waiting for another send of the process and opening the channel,
    /// before the signal is dropped. Default: 2 seconds.
    /// </summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The largest serialized signal accepted. A larger one is the caller's mistake and throws. Default: 64 KB.
    /// Signals are meant to be small: what changed and where, not the data.
    /// </summary>
    public int MaxMessageBytes { get; set; } = 64 * 1024;

    internal void Validate()
    {
        if (SendTimeout <= TimeSpan.Zero)
            throw new BusException($"{nameof(SendTimeout)} must be positive.");
        if (MaxMessageBytes <= 0 || MaxMessageBytes > 1024 * 1024)
            throw new BusException($"{nameof(MaxMessageBytes)} must be between 1 and 1048576.");
    }
}

/// <summary>Options for receiving signals (<see cref="IReceiveSignal{TMessage}"/>), set through <c>AddBusSignalReceivers</c>.</summary>
/// <remarks>
/// Each node gets one queue of its own, exclusive to its connection and deleted with it, bound to the
/// signal exchange with every pattern subscribed. Signals waiting longer than <see cref="MessageTtl"/>
/// expire, and past <see cref="MaxQueueLength"/> the oldest are dropped, so a slow or stuck node never
/// makes the broker hold more than that.
/// </remarks>
public sealed class SignalReceiverOptions
{
    private readonly List<string> patterns = new();

    /// <summary>The topic patterns subscribed, in the order given.</summary>
    public IReadOnlyList<string> Patterns => patterns;

    /// <summary>
    /// Subscribes to every topic matching <paramref name="pattern"/>: words separated by dots, where <c>*</c>
    /// matches exactly one word and <c>#</c> zero or more, for example <c>shipments.#</c>.
    /// </summary>
    public SignalReceiverOptions Subscribe(string pattern)
    {
        SignalNames.ValidatePattern(pattern);
        if (!patterns.Contains(pattern)) patterns.Add(pattern);
        return this;
    }

    /// <summary>How long a signal may wait in this node's queue before it expires. Default: 30 seconds.</summary>
    public TimeSpan MessageTtl { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most signals this node's queue holds; past it the oldest are dropped. Default: 10,000.</summary>
    public int MaxQueueLength { get; set; } = 10_000;

    /// <summary>How many signals this node handles at the same time. Default: 4. Receivers must be safe to run in parallel.</summary>
    public ushort Concurrency { get; set; } = 4;

    /// <summary>How many unacknowledged signals the broker sends ahead. Default: 32; never below <see cref="Concurrency"/>.</summary>
    public ushort Prefetch { get; set; } = 32;

    /// <summary>
    /// Called, in the background, after the connection to the broker was lost and recovered: signals sent
    /// meanwhile were missed. Use it to tell clients to refetch. Not called at startup.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, Task> OnSignalsMissed { get; set; }

    internal void Validate()
    {
        if (patterns.Count == 0)
            throw new BusException("Subscribe to at least one topic pattern to receive signals.");
        if (MessageTtl <= TimeSpan.Zero || MessageTtl > TimeSpan.FromDays(1))
            throw new BusException($"{nameof(MessageTtl)} must be positive and at most a day.");
        if (MaxQueueLength <= 0)
            throw new BusException($"{nameof(MaxQueueLength)} must be positive.");
        if (Concurrency == 0)
            throw new BusException($"{nameof(Concurrency)} must be at least 1.");
        if (Prefetch < Concurrency)
            Prefetch = Concurrency;
    }
}
