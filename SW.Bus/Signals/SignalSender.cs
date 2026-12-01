using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using SW.Bus.RabbitMqExtensions;

namespace SW.Bus;

/// <summary>
/// Sends signals on one channel of the publisher connection, without confirms and as transient messages,
/// one send at a time. Never waits on the broker longer than <see cref="SignalOptions.SendTimeout"/> and never
/// throws because of it: a signal that can't go now is dropped and counted.
/// </summary>
internal sealed class SignalSender : ISignal, IAsyncDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { ReferenceHandler = ReferenceHandler.IgnoreCycles };

    private readonly BusConnection busConnection;
    private readonly BusOptions busOptions;
    private readonly SignalOptions options;
    private readonly BusMetrics metrics;
    private readonly ThrottledLog dropLog;
    private readonly SemaphoreSlim gate = new(1, 1);
    private IChannel channel;

    public SignalSender(BusConnection busConnection, BusOptions busOptions, SignalOptions options, BusMetrics metrics,
        ILogger<SignalSender> logger)
    {
        this.busConnection = busConnection;
        this.busOptions = busOptions;
        this.options = options;
        this.metrics = metrics;
        dropLog = new ThrottledLog(logger, TimeSpan.FromSeconds(30));
    }

    public async ValueTask<bool> Send<TMessage>(string topic, TMessage message) where TMessage : class
    {
        SignalNames.ValidateTopic(topic);
        ArgumentNullException.ThrowIfNull(message);
        var type = message.GetType();
        var body = JsonSerializer.SerializeToUtf8Bytes(message, type, SerializerOptions);
        if (body.Length > options.MaxMessageBytes)
            throw new ArgumentException(
                $"The signal serializes to {body.Length} bytes; at most {options.MaxMessageBytes} can be sent.", nameof(message));

        if (!busConnection.IsConnected) return Drop("not_connected", topic);
        if (busConnection.PublisherBlocked) return Drop("blocked", topic);

        var typeName = SignalNames.TypeName(type);
        using var activity = BusDiagnostics.ActivitySource.StartActivity($"bus.signal {typeName}", ActivityKind.Producer);
        using var timeout = new CancellationTokenSource(options.SendTimeout);
        var entered = false;
        try
        {
            await gate.WaitAsync(timeout.Token);
            entered = true;
            var sendChannel = await GetChannelAsync(timeout.Token);

            var props = new BasicProperties
            {
                DeliveryMode = DeliveryModes.Transient,
                MessageId = Guid.NewGuid().ToString("N"),
                Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                Headers = new Dictionary<string, object>
                {
                    [SignalNames.TypeHeader] = typeName,
                    [BusOptions.SourceNodeIdHeaderName] = busOptions.NodeId,
                }
            };
            if (activity != null)
            {
                props.Headers[OperationalEventEnvelope.TraceParentHeader] = activity.Id;
                if (!string.IsNullOrWhiteSpace(activity.TraceStateString))
                    props.Headers[OperationalEventEnvelope.TraceStateHeader] = activity.TraceStateString;
            }

            await sendChannel.BasicPublishAsync(busOptions.SignalExchange, topic, false, props, body, timeout.Token);
            metrics.SignalsSent.Add(1);
            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // A channel that timed out mid-send may hold half a frame: the next send opens a fresh one.
            if (entered) ResetChannel();
            return Drop("timeout", topic);
        }
        catch (Exception ex)
        {
            if (entered) ResetChannel();
            return Drop("error", topic, ex);
        }
        finally
        {
            if (entered) gate.Release();
        }
    }

    /// <summary>The send channel, opened (and the exchange declared) on first use. Called with the gate held.</summary>
    private async Task<IChannel> GetChannelAsync(CancellationToken cancellationToken)
    {
        if (channel is { IsClosed: false }) return channel;
        ResetChannel();

        var connection = await busConnection.GetPublisherConnectionAsync(cancellationToken);
        var created = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: false, publisherConfirmationTrackingEnabled: false), cancellationToken);
        try
        {
            await created.ExchangeDeclareAsync(busOptions.SignalExchange, ExchangeType.Topic, durable: true,
                cancellationToken: cancellationToken);
        }
        catch
        {
            _ = BasicPublisher.CloseBoundedAsync(created);
            throw;
        }

        channel = created;
        return created;
    }

    /// <summary>Drops the send channel, closing it in the background. Called with the gate held.</summary>
    private void ResetChannel()
    {
        var old = channel;
        channel = null;
        if (old != null) _ = BasicPublisher.CloseBoundedAsync(old);
    }

    private bool Drop(string reason, string topic, Exception exception = null)
    {
        metrics.SignalsDropped.Add(1, new KeyValuePair<string, object>("reason", reason));
        dropLog.Warning(exception, "A signal for '{Topic}' was dropped: {Reason}.", topic, reason);
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        var old = channel;
        channel = null;
        if (old != null) await BasicPublisher.CloseBoundedAsync(old);
        gate.Dispose();
    }
}
