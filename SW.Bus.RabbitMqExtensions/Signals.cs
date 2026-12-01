using System.Threading.Tasks;

namespace SW.Bus.RabbitMqExtensions;

/// <summary>
/// Sends a signal: a small, transient notification that something happened, for live updates (a screen to
/// refresh, a progress bar, who is online). Every node subscribed to a matching topic gets a copy.
/// </summary>
/// <remarks>
/// <para>
/// A signal is not a message. It is not persisted, not confirmed, not retried and not dead-lettered, and it
/// expires on the broker if no one takes it in time. A receiver that was away misses it. Use it only for
/// what can be lost: a hint to refetch, never the data itself, and never work that must happen.
/// </para>
/// <para>
/// Sending never waits on a slow or unreachable broker and never throws because of one: when the bus is
/// not connected, the broker is blocking publishers (a memory or disk alarm) or the send times out, the
/// signal is dropped and <see cref="Send{TMessage}"/> returns false. So it is safe to send from a request
/// or a consumer whose real work is already done.
/// </para>
/// <para>
/// Topics are dot-separated words, for example <c>shipments.changed.42</c>. Receivers subscribe with
/// patterns, where <c>*</c> matches one word and <c>#</c> any number of words.
/// </para>
/// </remarks>
public interface ISignal
{
    /// <summary>
    /// Sends <paramref name="message"/> to every node subscribed to a pattern matching <paramref name="topic"/>.
    /// </summary>
    /// <returns>True when the signal was handed to the broker; false when it was dropped.</returns>
    /// <exception cref="System.ArgumentException">
    /// The topic is empty, longer than 255 bytes or contains a wildcard, or the message serializes to more
    /// than the configured maximum. These are the caller's mistakes, so they throw rather than drop.
    /// </exception>
    ValueTask<bool> Send<TMessage>(string topic, TMessage message) where TMessage : class;
}

/// <summary>Marker for <see cref="IReceiveSignal{TMessage}"/>, used to discover receivers.</summary>
public interface IReceiveSignalBase { }

/// <summary>
/// Receives the signals of one message type on every node where it is registered. Each signal runs in a DI
/// scope of its own and is handled once per node, at most: a failure is logged and the signal is gone.
/// </summary>
/// <remarks>
/// The message type is matched by its contract (<c>SW.PrimitiveTypes.ContractAttribute</c>) when it declares
/// one, otherwise by its short class name, so sender and receiver must agree on that name.
/// </remarks>
public interface IReceiveSignal<TMessage> : IReceiveSignalBase where TMessage : class
{
    /// <param name="topic">The topic the signal was sent with.</param>
    /// <param name="message">The signal.</param>
    Task Process(string topic, TMessage message);
}
