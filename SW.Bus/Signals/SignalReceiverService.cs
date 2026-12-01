using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace SW.Bus;

/// <summary>
/// Gives this node a queue of its own on the signal exchange and runs the receivers for what arrives.
/// </summary>
/// <remarks>
/// The queue is exclusive and auto-deleted, declared on the consumer connection, so the broker removes it
/// when the node goes away and the client re-declares it, with its bindings and consumer, when the
/// connection recovers. Signals sent while the node was disconnected are lost; <see
/// cref="SignalReceiverOptions.OnSignalsMissed"/> is called after a recovery so the application can resync.
/// Every signal is acknowledged once its receivers have run, whatever they did: there is no retry.
/// </remarks>
internal sealed class SignalReceiverService : IHostedService
{
    /// <summary>How long a stop waits for the signals being handled.</summary>
    private static readonly TimeSpan StopDrain = TimeSpan.FromSeconds(5);

    private readonly IServiceProvider serviceProvider;
    private readonly BusOptions busOptions;
    private readonly SignalReceiverOptions options;
    private readonly SignalReceiverRegistry registry;
    private readonly BusConnection busConnection;
    private readonly BusMetrics metrics;
    private readonly ILogger<SignalReceiverService> logger;
    private readonly ThrottledLog failureLog;
    private readonly CancellationTokenSource stopping = new();
    private readonly InFlightMessages inFlight = new();

    private Task startTask = Task.CompletedTask;
    private IChannel channel;
    private bool recoveryHooked;

    public SignalReceiverService(IServiceProvider serviceProvider, BusOptions busOptions, SignalReceiverOptions options,
        SignalReceiverRegistry registry, BusConnection busConnection, BusMetrics metrics,
        ILogger<SignalReceiverService> logger)
    {
        this.serviceProvider = serviceProvider;
        this.busOptions = busOptions;
        this.options = options;
        this.registry = registry;
        this.busConnection = busConnection;
        this.metrics = metrics;
        this.logger = logger;
        failureLog = new ThrottledLog(logger, TimeSpan.FromSeconds(30));
    }

    /// <summary><c>v3.{env}.signals[.{app}]:{nodeId}</c>, lowercased.</summary>
    internal string QueueName =>
        $"{busOptions.SignalExchange}{(string.IsNullOrWhiteSpace(busOptions.ApplicationName) ? "" : $".{busOptions.ApplicationName}")}:{busOptions.NodeId}"
            .ToLower();

    private string ConsumerTag => $"signals:{busOptions.NodeId}";

    private Dictionary<string, object> QueueArguments => new()
    {
        ["x-message-ttl"] = (int)options.MessageTtl.TotalMilliseconds,
        ["x-max-length"] = options.MaxQueueLength,
        ["x-overflow"] = "drop-head",
    };

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // In the background, like the consumers: the host starts whether or not the broker is up.
        startTask = Task.Run(() => AttachAsync(stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AttachAsync(CancellationToken cancellationToken)
    {
        try
        {
            await busConnection.WaitForExchangesAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var connection = await busConnection.GetConsumerConnectionAsync(cancellationToken);
                if (!recoveryHooked)
                {
                    connection.RecoverySucceededAsync += (_, _) => SignalsMissed();
                    recoveryHooked = true;
                }

                var created = await connection.CreateChannelAsync(new CreateChannelOptions(false, false,
                    consumerDispatchConcurrency: options.Concurrency), cancellationToken);
                try
                {
                    await created.ExchangeDeclareAsync(busOptions.SignalExchange, ExchangeType.Topic, durable: true,
                        cancellationToken: cancellationToken);
                    await created.QueueDeclareAsync(QueueName, durable: false, exclusive: true, autoDelete: true,
                        arguments: QueueArguments, cancellationToken: cancellationToken);
                    foreach (var pattern in options.Patterns)
                        await created.QueueBindAsync(QueueName, busOptions.SignalExchange, pattern,
                            cancellationToken: cancellationToken);
                    await created.BasicQosAsync(0, options.Prefetch, false, cancellationToken);

                    var consumer = new AsyncEventingBasicConsumer(created);
                    consumer.ReceivedAsync += (_, delivery) => HandleAsync(created, delivery);
                    // A tag of our own, so it stays the same when the client recovers the consumer.
                    await created.BasicConsumeAsync(QueueName, false, ConsumerTag, consumer, cancellationToken);
                }
                catch
                {
                    await created.DisposeAsync();
                    throw;
                }

                channel = created;
                logger.LogInformation("Receiving signals on {Queue} for {Patterns}.", QueueName,
                    string.Join(", ", options.Patterns));
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                attempt++;
                var delay = Math.Min(attempt * 2, 30);
                logger.LogError(ex, "Failed to start receiving signals. Retrying in {Delay}s.", delay);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task HandleAsync(IChannel deliveryChannel, BasicDeliverEventArgs delivery)
    {
        // Stopping: leave it unacknowledged; the queue goes with the channel anyway.
        if (!inFlight.TryEnter()) return;
        try
        {
            metrics.SignalsReceived.Add(1);
            var typeName = OperationalEventEnvelope.HeaderAsString(delivery.BasicProperties?.Headers, SignalNames.TypeHeader);
            if (typeName == null || !registry.ByTypeName.TryGetValue(typeName, out var receivers))
            {
                metrics.SignalsUnhandled.Add(1);
                return;
            }

            var topic = delivery.RoutingKey;
            using var activity = BusDiagnostics.ActivitySource.StartActivity($"bus.signal.receive {typeName}",
                ActivityKind.Consumer, OperationalEventEnvelope.ExtractParentContext(delivery.BasicProperties));
            var messages = new Dictionary<Type, object>();
            foreach (var receiver in receivers)
            {
                try
                {
                    if (!messages.TryGetValue(receiver.MessageType, out var message))
                        messages[receiver.MessageType] = message =
                            JsonSerializer.Deserialize(delivery.Body.Span, receiver.MessageType);

                    await using var scope = serviceProvider.CreateAsyncScope();
                    var service = scope.ServiceProvider.GetRequiredService(receiver.ServiceType);
                    await receiver.Invoke(service, topic, message);
                }
                catch (Exception ex)
                {
                    metrics.SignalsFailed.Add(1);
                    failureLog.Warning(ex, "{Receiver} failed on a '{Type}' signal for '{Topic}'; the signal is dropped.",
                        receiver.ServiceType.Name, typeName, topic);
                }
            }
        }
        finally
        {
            try
            {
                await deliveryChannel.BasicAckAsync(delivery.DeliveryTag, false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not acknowledge a signal; it goes with its channel.");
            }
            inFlight.Exit();
        }
    }

    private Task SignalsMissed()
    {
        logger.LogInformation("The broker connection recovered; signals sent while it was down were missed.");
        var callback = options.OnSignalsMissed;
        if (callback == null || stopping.IsCancellationRequested) return Task.CompletedTask;

        _ = Task.Run(async () =>
        {
            try
            {
                await callback(serviceProvider, stopping.Token);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{Callback} threw.", nameof(SignalReceiverOptions.OnSignalsMissed));
            }
        });
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await stopping.CancelAsync();
        try
        {
            await startTask;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Signal receiver start ended with an error during stop.");
        }

        inFlight.Close();
        var open = channel;
        channel = null;
        if (open == null) return;

        try
        {
            if (open.IsOpen) await open.BasicCancelAsync(ConsumerTag, false, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to cancel the signal consumer.");
        }

        using var drain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        drain.CancelAfter(StopDrain < busOptions.DrainTimeout ? StopDrain : busOptions.DrainTimeout);
        try
        {
            await inFlight.WhenIdle().WaitAsync(drain.Token);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Stopped with {Count} signal(s) still being handled.", inFlight.Count);
        }

        await BasicPublisher.CloseBoundedAsync(open);
    }
}
