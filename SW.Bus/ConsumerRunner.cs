using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using SW.Bus.RabbitMqExtensions;
using SW.HttpExtensions;
using SW.PrimitiveTypes;

namespace SW.Bus
{
    internal class ConsumerRunner
    {
        private readonly IServiceProvider sp;
        private readonly BusOptions busOptions;
        private readonly IOperationalEventPublisher operationalEventPublisher;
        private readonly BusMetrics metrics;

        private readonly ILogger<ConsumerRunner> logger;
        private readonly BusConnection busConnection;

        // Dead-letter copies go out on a confirmed channel of the publisher connection, so a failed
        // message is acknowledged only once the broker has its copy.
        private readonly SemaphoreSlim deadLetterChannelLock = new(1, 1);
        private IChannel deadLetterChannel;

        public ConsumerRunner(
            IServiceProvider sp,
            BusOptions busOptions,
            IOperationalEventPublisher operationalEventPublisher,
            BusMetrics metrics,
            ILogger<ConsumerRunner> logger,
            BusConnection busConnection)
        {
            this.sp = sp;
            this.busOptions = busOptions;
            this.operationalEventPublisher = operationalEventPublisher;
            this.metrics = metrics;
            this.logger = logger;
            this.busConnection = busConnection;
        }

        /// <summary>
        /// How many of <paramref name="configured"/> retries a delivery has left, from the
        /// <c>x-death</c> header the broker adds each time it dead-letters the message to wait.
        /// </summary>
        /// <remarks>
        /// Never throws and never goes below zero. This is read before a delivery's own error
        /// handling starts, and a publisher can write the header too: one whose first entry had no
        /// count, or a count no retry could have reached, threw here, so the delivery was neither
        /// acknowledged nor rejected and held a place in the queue's prefetch for good. A header that
        /// can't be read, or that counts more deaths than retries are configured, leaves none, so a
        /// failure sends the message to the dead-letter queue rather than round again.
        /// </remarks>
        internal static int RetriesLeft(IDictionary<string, object> headers, int configured)
        {
            if (headers == null || !headers.TryGetValue("x-death", out var header) || header is not List<object> deaths)
                return configured;

            if (deaths.Count == 0 || deaths[0] is not IDictionary<string, object> latest ||
                !latest.TryGetValue("count", out var counted))
                return 0;

            long count;
            switch (counted)
            {
                case long l: count = l; break;
                case int i: count = i; break;
                case short s: count = s; break;
                case byte b: count = b; break;
                default: return 0;
            }

            if (count < 0 || count >= configured) return 0;
            return configured - (int)count;
        }

        internal async Task Run(BasicDeliverEventArgs ea, ConsumerDefinition consumerDefinition, IChannel model)
        {
            var remainingRetryCount = RetriesLeft(ea.BasicProperties?.Headers, consumerDefinition.RetryCount);

            var message = "";
            var payloadSizeBytes = (long)ea.Body.Length;
            var currentRetryCount = Math.Max(consumerDefinition.RetryCount - remainingRetryCount, 0);
            var parentContext = OperationalEventEnvelope.ExtractParentContext(ea.BasicProperties);
            using var activity = BusDiagnostics.ActivitySource.StartActivity(
                $"bus.consume {consumerDefinition.MessageTypeName}",
                ActivityKind.Consumer,
                parentContext);
            var stopwatch = Stopwatch.StartNew();

            var commonMessageId = OperationalEventEnvelope.GetMessageId(ea.BasicProperties);
            var commonCorrelationId = OperationalEventEnvelope.GetCorrelationId(ea.BasicProperties);
            var commonCausationId = OperationalEventEnvelope.GetCausationId(ea.BasicProperties);
            var traceId = activity?.TraceId.ToString() ?? OperationalEventEnvelope.GetTraceId(ea.BasicProperties);
            var spanId = activity?.SpanId.ToString() ?? OperationalEventEnvelope.GetSpanId(ea.BasicProperties);

            metrics.ProcessingStarted.Add(1);
            FireAndForget(new MessageProcessingStarted(
                DateTime.UtcNow,
                busOptions.OperationalEventsSchemaVersion,
                Environment.MachineName,
                busOptions.EnvironmentName,
                busOptions.ApplicationName ?? string.Empty,
                busOptions.ProcessExchange,
                consumerDefinition.QueueName,
                consumerDefinition.ServiceType?.Name ?? string.Empty,
                consumerDefinition.MessageTypeName,
                commonMessageId,
                commonCorrelationId,
                commonCausationId,
                traceId,
                spanId,
                ea.DeliveryTag,
                currentRetryCount,
                payloadSizeBytes));

            try
            {
                await using var scope = sp.CreateAsyncScope();
                TryBuildBusRequestContext(scope.ServiceProvider,consumerDefinition.MessageTypeName, ea.BasicProperties, remainingRetryCount);

                var body = ea.Body;
                message = Encoding.UTF8.GetString(body.ToArray());
                var svc = scope.ServiceProvider.GetRequiredService(consumerDefinition.ServiceType);
                if (consumerDefinition.MessageType == null)
                    await ((IConsume)svc).Process(consumerDefinition.MessageTypeName, message);

                else
                {
                    var messageObject = JsonSerializer.Deserialize(message, consumerDefinition.MessageType);
                    await (Task)consumerDefinition.Method.Invoke(svc, new[] { messageObject });
                }

                await model.BasicAckAsync(ea.DeliveryTag, false);
                stopwatch.Stop();
                metrics.ProcessingCompleted.Add(1);
                metrics.ProcessingLatencyMs.Record(stopwatch.Elapsed.TotalMilliseconds);
                FireAndForget(new MessageProcessingCompleted(
                    DateTime.UtcNow,
                    busOptions.OperationalEventsSchemaVersion,
                    Environment.MachineName,
                    busOptions.EnvironmentName,
                    busOptions.ApplicationName ?? string.Empty,
                    busOptions.ProcessExchange,
                    consumerDefinition.QueueName,
                    consumerDefinition.ServiceType?.Name ?? string.Empty,
                    consumerDefinition.MessageTypeName,
                    commonMessageId,
                    commonCorrelationId,
                    commonCausationId,
                    traceId,
                    spanId,
                    ea.DeliveryTag,
                    stopwatch.Elapsed.TotalMilliseconds,
                    currentRetryCount,
                    payloadSizeBytes));
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                metrics.ProcessingFailed.Add(1);
                FireAndForget(new MessageProcessingFailed(
                    DateTime.UtcNow,
                    busOptions.OperationalEventsSchemaVersion,
                    Environment.MachineName,
                    busOptions.EnvironmentName,
                    busOptions.ApplicationName ?? string.Empty,
                    busOptions.ProcessExchange,
                    consumerDefinition.QueueName,
                    consumerDefinition.ServiceType?.Name ?? string.Empty,
                    consumerDefinition.MessageTypeName,
                    commonMessageId,
                    commonCorrelationId,
                    commonCausationId,
                    traceId,
                    spanId,
                    ea.DeliveryTag,
                    stopwatch.Elapsed.TotalMilliseconds,
                    currentRetryCount,
                    ex.GetType().FullName ?? ex.GetType().Name,
                    ex.Message,
                    ex.StackTrace,
                    payloadSizeBytes));

                if (remainingRetryCount > 0 && ex is not InvalidUserTokenException)
                {
                    // reject the message, will be sent to wait queue
                    await model.BasicRejectAsync(ea.DeliveryTag, false);
                    metrics.RetryScheduled.Add(1);
                    FireAndForget(new MessageRetryScheduled(
                        DateTime.UtcNow,
                        busOptions.OperationalEventsSchemaVersion,
                        Environment.MachineName,
                        busOptions.EnvironmentName,
                        busOptions.ApplicationName ?? string.Empty,
                        busOptions.ProcessExchange,
                        consumerDefinition.QueueName,
                        consumerDefinition.ServiceType?.Name ?? string.Empty,
                        consumerDefinition.MessageTypeName,
                        commonMessageId,
                        commonCorrelationId,
                        commonCausationId,
                        traceId,
                        spanId,
                        ea.DeliveryTag,
                        currentRetryCount,
                        remainingRetryCount,
                        consumerDefinition.RetryAfter));
                    logger.LogWarning(ex,
                        @$"Failed to process message '{consumerDefinition.MessageTypeName}', in '{consumerDefinition.ServiceType.Name}'. Number of retries remaining {remainingRetryCount}.
                            Total retries configured {consumerDefinition.RetryCount}.
                            Message {message}");
                }
                else
                {
                    logger.LogError(ex,
                        @$"Failed to process message '{consumerDefinition.MessageTypeName}', in '{consumerDefinition.ServiceType.Name}'. Message {message}, Total retries {consumerDefinition.RetryCount}");

                    if (!await TryPublishBad(model, ea, busOptions.DeadLetterExchange, consumerDefinition.BadRoutingKey, ex))
                        return;
                    await model.BasicAckAsync(ea.DeliveryTag, false);
                    metrics.DeadLetterMoved.Add(1);
                    FireAndForget(new MessageMovedToDeadLetter(
                        DateTime.UtcNow,
                        busOptions.OperationalEventsSchemaVersion,
                        Environment.MachineName,
                        busOptions.EnvironmentName,
                        busOptions.ApplicationName ?? string.Empty,
                        busOptions.ProcessExchange,
                        consumerDefinition.QueueName,
                        consumerDefinition.ServiceType?.Name ?? string.Empty,
                        consumerDefinition.MessageTypeName,
                        commonMessageId,
                        commonCorrelationId,
                        commonCausationId,
                        traceId,
                        spanId,
                        ea.DeliveryTag,
                        busOptions.DeadLetterExchange,
                        consumerDefinition.BadRoutingKey));
                }
            }
        }
        internal async Task RunNodeMessage(BasicDeliverEventArgs ea, IChannel model,
            ICollection<ListenerDefinition> listeners, Func<Task> refreshConsumers)
        {
            var remainingRetryCount = RetriesLeft(ea.BasicProperties?.Headers, busOptions.ListenRetryCount);

            var message = "";
            var payloadSizeBytes = (long)ea.Body.Length;
            var currentRetryCount = Math.Max(busOptions.ListenRetryCount - remainingRetryCount, 0);
            var parentContext = OperationalEventEnvelope.ExtractParentContext(ea.BasicProperties);
            using var activity = BusDiagnostics.ActivitySource.StartActivity("bus.listen node", ActivityKind.Consumer, parentContext);
            var stopwatch = Stopwatch.StartNew();
            var commonMessageId = OperationalEventEnvelope.GetMessageId(ea.BasicProperties);
            var commonCorrelationId = OperationalEventEnvelope.GetCorrelationId(ea.BasicProperties);
            var commonCausationId = OperationalEventEnvelope.GetCausationId(ea.BasicProperties);
            var traceId = activity?.TraceId.ToString() ?? OperationalEventEnvelope.GetTraceId(ea.BasicProperties);
            var spanId = activity?.SpanId.ToString() ?? OperationalEventEnvelope.GetSpanId(ea.BasicProperties);

            MethodInfo processMethod = null;
            MethodInfo failMethod = null;
            ListenerDefinition listenerDefinition = null;
            BroadcastMessage consumerMessage = null;
            object svc = null;
            try
            {
                await using var scope = sp.CreateAsyncScope();

                var body = ea.Body;
                message = Encoding.UTF8.GetString(body.ToArray());
                if (message == Broadcaster.RefreshConsumersMessageBody)
                {
                    await refreshConsumers();
                }
                else
                {
                    consumerMessage = JsonSerializer.Deserialize<BroadcastMessage>(message);
                    listenerDefinition = listeners.SingleOrDefault(d =>
                        d.MessageType == Type.GetType(consumerMessage.MessageTypeName));
                    
                    if (listenerDefinition != null)
                    {
                        TryBuildBusRequestContext(scope.ServiceProvider, listenerDefinition.MessageTypeName, ea.BasicProperties, remainingRetryCount);
                        svc = scope.ServiceProvider.GetRequiredService(listenerDefinition.ServiceType);
                        processMethod = listenerDefinition.Method;
                        failMethod = listenerDefinition.FailMethod;
                        var messageObject =
                            JsonSerializer.Deserialize(consumerMessage.Message, listenerDefinition.MessageType);
                        await (Task)processMethod.Invoke(svc, new[] { messageObject });
                    }
                }

                await model.BasicAckAsync(ea.DeliveryTag, false);
                stopwatch.Stop();
                metrics.ProcessingCompleted.Add(1);
                metrics.ProcessingLatencyMs.Record(stopwatch.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                metrics.ProcessingFailed.Add(1);
                if (remainingRetryCount > 0 && ex is not InvalidUserTokenException)
                {
                    // reject the message, will be sent to wait queue
                    await model.BasicRejectAsync(ea.DeliveryTag, false);
                    metrics.RetryScheduled.Add(1);
                    await RunOnFail(svc, failMethod, ex, message);
                    logger.LogWarning(ex,
                        @$"Failed to process message '{listenerDefinition?.MessageTypeName ?? message}', 
                        in '{listenerDefinition?.ServiceType.Name ?? "reloading"}'. 
                        Number of retries remaining {remainingRetryCount}.
                        Total retries configured {busOptions.ListenRetryCount}.
                        Message {message}");
                }
                else
                {
                    logger.LogError(ex,
                        @$"Failed to process message '{listenerDefinition?.MessageTypeName} ?? ?? message', in 
                        '{listenerDefinition?.ServiceType.Name ?? "reloading"}'. 
                           Message {message}, Total retries {busOptions.ListenRetryCount}");

                    if (await TryPublishBad(model, ea, busOptions.NodeDeadLetterExchange, busOptions.NodeBadRoutingKey, ex))
                    {
                        await model.BasicAckAsync(ea.DeliveryTag, false);
                        metrics.DeadLetterMoved.Add(1);
                        await RunOnFail(svc, failMethod, ex, message);
                    }
                }

                FireAndForget(new MessageProcessingFailed(
                    DateTime.UtcNow,
                    busOptions.OperationalEventsSchemaVersion,
                    Environment.MachineName,
                    busOptions.EnvironmentName,
                    busOptions.ApplicationName ?? string.Empty,
                    busOptions.NodeExchange,
                    busOptions.NodeQueueName,
                    listenerDefinition?.ServiceType?.Name ?? "node-listener",
                    listenerDefinition?.MessageTypeName ?? "node-control",
                    commonMessageId,
                    commonCorrelationId,
                    commonCausationId,
                    traceId,
                    spanId,
                    ea.DeliveryTag,
                    stopwatch.Elapsed.TotalMilliseconds,
                    currentRetryCount,
                    ex.GetType().FullName ?? ex.GetType().Name,
                    ex.Message,
                    ex.StackTrace,
                    payloadSizeBytes));
            }
        }

        private async Task RunOnFail(object svc, MethodInfo failMethod, Exception ex, string message)
        {
            if (svc == null || failMethod == null)
                return;
            try
            {
                await (Task)failMethod.Invoke(svc, new Object[] { ex });
            }
            catch (Exception)
            {
                logger.LogError(ex, $"Failed to run OnFail message, Message {message}");
            }
        }
        
        void TryBuildBusRequestContext(IServiceProvider serviceProvider,string messageName, IReadOnlyBasicProperties basicProperties,
            int remainingRetries)
        {
            var remainingRetriesValue = new RequestValue("RemainingRetries", remainingRetries.ToString(),
                RequestValueType.ServiceBusValue);
            var messageTypeValue = new RequestValue("MessageTypeName", messageName,
                RequestValueType.ServiceBusValue);
            
            RequestValue sourceNodeIdValue = null;
            if (basicProperties.Headers != null &&
                basicProperties.Headers.TryGetValue(BusOptions.SourceNodeIdHeaderName, out var sourceNodeIdBytes))
            {
                var sourceNodeId = Encoding.UTF8.GetString((byte[])sourceNodeIdBytes);
                sourceNodeIdValue = new("SourceNodeId", sourceNodeId, RequestValueType.ServiceBusValue);
            }
            
            var requestContext = serviceProvider.GetService<RequestContext>();
            var publishedValues = ReadPublishedValues(basicProperties,
                remainingRetriesValue, messageTypeValue, sourceNodeIdValue);

            if (requestContext == null || !busOptions.Token.IsValid || basicProperties.Headers == null ||
                !basicProperties.Headers.TryGetValue(RequestContext.UserHeaderName, out var userHeaderBytes))
            {
                requestContext?.AddValue(remainingRetriesValue);
                requestContext?.AddValue(messageTypeValue);
                if (sourceNodeIdValue != null) requestContext?.AddValue(sourceNodeIdValue);
                foreach (var value in publishedValues) requestContext?.AddValue(value);
                return;
            };

            var userHeader = Encoding.UTF8.GetString((byte[])userHeaderBytes);
            System.Security.Claims.ClaimsPrincipal user;
            try
            {
                user = UserTokens.Read(busOptions, userHeader);
            }
            catch (Exception ex)
            {
                if (busOptions.OnInvalidUserToken is not (InvalidUserTokenBehavior.ContinueAnonymous
                    or InvalidUserTokenBehavior.ContinueAnonymousSilently))
                    throw new InvalidUserTokenException(messageName, ex);

                if (busOptions.OnInvalidUserToken == InvalidUserTokenBehavior.ContinueAnonymous)
                    logger.LogWarning(ex,
                        "The user token of a '{MessageName}' message could not be validated; it is processed without a user.",
                        messageName);
                requestContext.AddValue(remainingRetriesValue);
                requestContext.AddValue(messageTypeValue);
                if (sourceNodeIdValue != null) requestContext.AddValue(sourceNodeIdValue);
                foreach (var value in publishedValues) requestContext.AddValue(value);
                return;
            }

            string correlationHeader = null;
            if (basicProperties.Headers.TryGetValue(RequestContext.CorrelationIdHeaderName,
                    out var correlationIdHeaderBytes))
            {
                correlationHeader = Encoding.UTF8.GetString((byte[])correlationIdHeaderBytes);
            }

            var requestValues = new List<RequestValue> { remainingRetriesValue, messageTypeValue };
            
            if (sourceNodeIdValue !=null)
                requestValues.Add(sourceNodeIdValue);

            requestValues.AddRange(publishedValues);
            
            requestContext.Set(user, requestValues, correlationHeader);
        }

        /// <summary>
        /// The values the publisher sent beside the body (<see cref="IPublishWithValues"/>), as request values.
        /// </summary>
        /// <remarks>
        /// A name the bus already sets is skipped rather than added twice, so a reader asking for
        /// <c>RemainingRetries</c> still gets the bus's answer. A header that cannot be read — another
        /// publisher's, null or not text — gives none: the message itself is still good, and failing
        /// it would only send it to retry.
        /// </remarks>
        List<RequestValue> ReadPublishedValues(IReadOnlyBasicProperties basicProperties, params RequestValue[] reserved)
        {
            var values = new List<RequestValue>();
            if (basicProperties.Headers == null ||
                !basicProperties.Headers.TryGetValue(RequestContext.ValuesHeaderName, out var header) ||
                header is not byte[] valuesBytes)
                return values;

            try
            {
                var published = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    Encoding.UTF8.GetString(valuesBytes));
                foreach (var (name, value) in published ?? new Dictionary<string, string>())
                {
                    if (value == null || reserved.Any(r =>
                            r != null && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    values.Add(new RequestValue(name, value, RequestValueType.ServiceBusValue));
                }
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "The published values of a message could not be read; it is processed without them.");
            }

            return values;
        }

        
        /// <summary>
        /// Publishes the dead-letter copy and reports whether the broker confirmed it. When it did not, the
        /// original is rejected instead of acknowledged: it goes to the retry queue and comes back after
        /// RetryAfter to be dead-lettered again, rather than being lost.
        /// </summary>
        private async Task<bool> TryPublishBad(IChannel model, BasicDeliverEventArgs ea, string exchange,
            string routingKey, Exception ex)
        {
            try
            {
                await PublishBad(ea.Body, ea.BasicProperties, exchange, routingKey, ex);
                return true;
            }
            catch (Exception badEx)
            {
                logger.LogError(badEx,
                    "Could not move a failed message to {RoutingKey}; it goes back to its retry queue instead.", routingKey);
                await model.BasicRejectAsync(ea.DeliveryTag, false);
                return false;
            }
        }

        private async Task<IChannel> DeadLetterChannelAsync(CancellationToken cancellationToken)
        {
            var current = deadLetterChannel;
            if (current is { IsClosed: false }) return current;

            await deadLetterChannelLock.WaitAsync(cancellationToken);
            try
            {
                if (deadLetterChannel is { IsClosed: false }) return deadLetterChannel;
                if (deadLetterChannel != null)
                {
                    try { await deadLetterChannel.DisposeAsync(); }
                    catch (Exception e) { logger.LogDebug(e, "Failed to dispose a closed dead-letter channel."); }
                }

                var connection = await busConnection.GetPublisherConnectionAsync(cancellationToken);
                deadLetterChannel = await connection.CreateChannelAsync(new CreateChannelOptions(
                    publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), cancellationToken);
                return deadLetterChannel;
            }
            finally
            {
                deadLetterChannelLock.Release();
            }
        }

        private async Task PublishBad(ReadOnlyMemory<byte> body, IReadOnlyBasicProperties messageProps,
            string exchange, string routingKey, Exception ex)
        {
            const string exception = "exception";

            var props = new BasicProperties();
            props.Headers = new Dictionary<string, object>();

            // x-dotnet-pub-seq-no is the client's own confirm tracking header, not the publisher's.
            foreach (var (key, value) in messageProps.Headers?.Where(
                         h => h.Key != "x-death" && h.Key != Constants.PublishSequenceNumberHeader) ?? new Dictionary<string, object>())
                props.Headers.Add(key, value);

            // total bad is used in case the message was moved from bad to process (using shovel) and failed again. so we keep history of failures
            var totalBad = props.Headers.Count(c => c.Key.StartsWith(exception)) + 1;

            props.Headers.Add($"{exception}{totalBad}", SerializeException(ex));

            props.DeliveryMode = DeliveryModes.Persistent;

            using var timeout = busOptions.PublishTimeout > TimeSpan.Zero
                ? new CancellationTokenSource(busOptions.PublishTimeout)
                : null;
            var cancellationToken = timeout?.Token ?? CancellationToken.None;
            IChannel channel = null;
            try
            {
                channel = await DeadLetterChannelAsync(cancellationToken);
                await channel.BasicPublishAsync(exchange, routingKey, false, props, body, cancellationToken);
            }
            catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true)
            {
                // The channel may owe a confirm or hold a half-sent message: the next dead letter opens a fresh one.
                if (channel != null && ReferenceEquals(Interlocked.CompareExchange(ref deadLetterChannel, null, channel), channel))
                    await BasicPublisher.CloseBoundedAsync(channel);
                throw new BusException(
                    $"The broker did not take the dead-letter copy for '{routingKey}' within {busOptions.PublishTimeout.TotalSeconds:0.#} s.");
            }
        }

        // some exceptions (thrown ones carry a TargetSite) are not serializable; the message is already
        // acked by now, so a throw here would lose it instead of dead-lettering it
        private static string SerializeException(Exception ex)
        {
            try
            {
                return JsonSerializer.Serialize(ex, ex.GetType());
            }
            catch (Exception)
            {
                return JsonSerializer.Serialize(new { Type = ex.GetType().FullName, ex.Message, ex.StackTrace });
            }
        }

        private void FireAndForget(IOperationalEvent evt)
        {
            operationalEventPublisher.Publish(evt)
                .ContinueWith(t => logger.LogWarning(t.Exception,
                        "Unobserved exception publishing operational event {EventType}.",
                        evt.GetType().Name),
                    TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}