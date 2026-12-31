# SimplyWorks.Bus

[![Build and Publish NuGet Package](https://github.com/simplify9/SW-Bus/actions/workflows/nuget-publish.yml/badge.svg)](https://github.com/simplify9/SW-Bus/actions/workflows/nuget-publish.yml)
[![NuGet](https://img.shields.io/nuget/v/SimplyWorks.Bus.svg)](https://www.nuget.org/packages/SimplyWorks.Bus)
[![NuGet](https://img.shields.io/nuget/v/SimplyWorks.Bus.RabbitMqExtensions.svg?label=RabbitMqExtensions)](https://www.nuget.org/packages/SimplyWorks.Bus.RabbitMqExtensions)
[![NuGet](https://img.shields.io/nuget/v/SimplyWorks.Bus.RabbitMqViewer.svg?label=RabbitMqViewer)](https://www.nuget.org/packages/SimplyWorks.Bus.RabbitMqViewer)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

A lightweight .NET 10 message bus library built on top of RabbitMQ, designed for event-driven microservice architectures in ASP.NET Core.

The library ships as three complementary NuGet packages:

| Package | Purpose |
|---|---|
| `SimplyWorks.Bus` | Core runtime — publishing, consuming, retries, dead-letter, tracing |
| `SimplyWorks.Bus.RabbitMqExtensions` | Public contracts, consumer interfaces, dashboard data models |
| `SimplyWorks.Bus.RabbitMqViewer` | Built-in HTMX operations dashboard (dark + light mode, zero JS framework) |

---

## Table of Contents

1. [Features](#features)
2. [Installation](#installation)
3. [Quick Start](#quick-start)
4. [Publishing Messages](#publishing-messages)
5. [Consuming Messages](#consuming-messages)
6. [Broadcasting & Listeners](#broadcasting--listeners)
6b. [Signals (10.2)](#signals-102)
7. [Per-Queue Configuration](#per-queue-configuration)
8. [Extended Consumer Options (IConsumeExtended)](#extended-consumer-options-iconsumeextended)
9. [Monitoring — IConsumerReader](#monitoring--iconsumerreader)
10. [Error Queue Inspection — IErrorQueueReader](#error-queue-inspection--ierrorqueuereader)
11. [Operational Events Pipeline](#operational-events-pipeline)
12. [Dashboard Data Service — IBusDashboardDataService](#dashboard-data-service--ibusdashboarddataservice)
13. [Custom Alert Thresholds — IAlertEvaluator](#custom-alert-thresholds--ialertevaluator)
14. [Building a Custom Dashboard](#building-a-custom-dashboard)
15. [Operations Viewer Dashboard](#operations-viewer-dashboard)
16. [Full BusOptions Reference](#full-busoptions-reference)
17. [Architecture](#architecture)
18. [Testing](#testing)
19. [Dependencies](#dependencies)
20. [Concurrency, Publisher Confirms and Shutdown](#concurrency-publisher-confirms-and-shutdown)
21. [Upgrading to 10.2](#upgrading-to-102)
22. [Upgrading to 10.1](#upgrading-to-101)

## Features

- 🚌 **Simple Message Publishing** — typed and string-based `IPublish`
- 📡 **Broadcasting** — fan-out to all application instances via `IBroadcast` / `IListen<T>`
- ⚡ **Signals** — transient, topic-routed notifications for live updates between any applications via `ISignal` / `IReceiveSignal<T>`; never blocks the sender
- 🔄 **Automatic Retries** — configurable per-queue retry counts and delay with dead-letter routing
- 🎯 **Typed Consumers** — `IConsume<T>` with strongly-typed message deserialization
- ⚙️ **Extended Consumer Options** — per-consumer prefetch and priority via `IConsumeExtended`
- 🧵 **Parallel Consumers**: per-queue concurrency, how many messages of a queue run at once on one node (default 1, in order)
- ✅ **Publisher Confirms**: a publish completes when the broker has the message, and throws when it does not
- 🛑 **Graceful Shutdown**: messages being processed finish and are acknowledged before the host stops
- 🔐 **JWT Propagation** — user context forwarded through message headers across services
- 📊 **Queue Monitoring** — live queue depth, rates, and consumer counts via `IConsumerReader`
- 🔍 **Error Queue Inspection** — peek retry and dead-letter queues via `IErrorQueueReader`
- 📈 **Operational Events** — structured lifecycle events with `ActivitySource` tracing and `Meter` metrics
- 🖥️ **Built-in Dashboard** — HTMX admin UI with dark/light mode toggle, form-based login, CSS refresh animations, and critical status tooltips via `SimplyWorks.Bus.RabbitMqViewer`
- 🏗️ **Custom Dashboard API** — all data exposed through `IBusDashboardDataService` in `SimplyWorks.Bus.RabbitMqExtensions` — build your own UI without the viewer package
- 🧪 **Testing Support** — mock publisher for unit testing

---

## Installation

```bash
# Core — always required
dotnet add package SimplyWorks.Bus

# Public contracts + monitoring interfaces (no RabbitMQ.Client dependency)
dotnet add package SimplyWorks.Bus.RabbitMqExtensions

# Optional: built-in operations dashboard
dotnet add package SimplyWorks.Bus.RabbitMqViewer
```

---

## Quick Start

### 1. Connection string

Add RabbitMQ connection string to your `appsettings.json`:

```json
{
  "ConnectionStrings": {
    "RabbitMQ": "amqp://guest:guest@localhost:5672/"
  }
}
```

### 2. Service registration

In your `Startup.cs` or `Program.cs`:

```csharp
services.AddBus(config =>
{
    config.ApplicationName = "MyApp";
    // Optional JWT configuration
    config.Token.Key      = Configuration["Token:Key"];
    config.Token.Issuer   = Configuration["Token:Issuer"];
    config.Token.Audience = Configuration["Token:Audience"];
});

services.AddBusPublish();  // registers IPublish, IPublishWithValues, IBroadcast
services.AddBusConsume();  // registers IHostedService consumer + scans calling assembly
```

---

## Publishing Messages

```csharp
public class OrderController : ControllerBase
{
    private readonly IPublish _publish;
    private readonly IBroadcast _broadcast;

    public OrderController(IPublish publish, IBroadcast broadcast)
    {
        _publish   = publish;
        _broadcast = broadcast;
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateOrderRequest req)
    {
        // Routed to consumers subscribed to OrderCreated
        await _publish.Publish(new OrderCreated { OrderId = Guid.NewGuid() });

        // Fan-out to all connected application instances
        await _broadcast.Broadcast(new OrderNotification { Message = "New order" });

        return Ok();
    }
}
```

String-based publish (useful for dynamic routing):

```csharp
await _publish.Publish("OrderCreated", jsonPayload);
await _publish.Publish("OrderCreated", payloadBytes);
```

Values beside the body, when the body is not yours to change (`IPublishWithValues`):

```csharp
await _publishWithValues.Publish("OrderCreated", jsonPayload,
    new Dictionary<string, string> { ["source"] = "erp" });
```

They travel in one `request-context-values` header and reach the consumer as `ServiceBusValue` request values (see [Accessing request context](#accessing-request-context)). A value named after one the bus sets itself, such as `RemainingRetries`, is not delivered. Together they may come to at most 64 KB as JSON (`IPublishWithValues.MaxValuesBytes`); more throws `ArgumentException` before anything is sent.

> **Never put a secret in a value.** Headers are readable by anything that can read the queue, and a message that fails for good keeps them in its dead-letter queue, which the error-queue API returns.

Headers on every message, such as which deployment published it (`BusOptions.Headers`):

```csharp
services.AddBus(o => o.Headers["deployment"] = configuration["Deployment:Id"]);
```

A header the bus sets itself (`contract`, trace, user, `Id`...) keeps its value when a name clashes, and an empty value is left out. The same caution about secrets applies.

---

## Consuming Messages

### Typed consumer

```csharp
public class OrderCreatedConsumer : IConsume<OrderCreated>
{
    public async Task Process(OrderCreated message)
    {
        // Auto-acked on success, rejected/retried on exception
    }
}
```

### Multi-message string consumer

```csharp
public class GenericConsumer : IConsume
{
    public Task<IEnumerable<string>> GetMessageTypeNames()
        => Task.FromResult<IEnumerable<string>>(new[] { "OrderCreated", "OrderCancelled" });

    public async Task Process(string typeName, string message) { ... }
}
```

### Optional failure handler

```csharp
public class OrderCreatedConsumer : IConsume<OrderCreated>
{
    public async Task Process(OrderCreated message) { ... }

    // Called on every failure (including retries) — optional
    public async Task OnFail(Exception ex) { ... }
}
```

### Accessing request context

```csharp
public class SecureConsumer : IConsume<SecureMessage>
{
    private readonly RequestContext _ctx;
    public SecureConsumer(RequestContext ctx) => _ctx = ctx;

    public async Task Process(SecureMessage msg)
    {
        var user          = _ctx.User;
        var correlationId = _ctx.CorrelationId;
        var remaining     = _ctx.GetValue("RemainingRetries");
        var messageType   = _ctx.GetValue("MessageTypeName"); // the wire name, with or without a user
        var source        = _ctx.GetValueOf("source", RequestValueType.ServiceBusValue); // IPublishWithValues
    }
}
```

### User tokens

A message published by a signed-in user carries that user as a token, signed with `BusOptions.Token` (the `Token` configuration section unless set in code). Consumers and listeners check it with their own `Token`, so services that share a broker need the same key, issuer and audience.

A message whose token cannot be validated is not retried: by default it goes straight to the bad queue. `BusOptions.OnInvalidUserToken`, or `Bus:OnInvalidUserToken` in configuration, can instead process it without a user (`ContinueAnonymous`, `ContinueAnonymousSilently`).

#### Changing the key without losing messages

While services change their key one after another, some sign with the new key and others still with the old one. `BusOptions.AdditionalUserTokenKeys` lists keys a service accepts on messages besides its own. Set it in code or in configuration:

```bash
Bus__AdditionalUserTokenKeys__0=the-other-key
```

Finish each step on **every** service that shares the broker before starting the next:

1. **Accept the new key.** Deploy with the new key as an additional one. The old key still signs. Every service must run a version of the package that has this option.
2. **Sign with the new key.** Deploy with `Token:Key` set to the new key and the old key as the additional one.
3. **Drop the old key.** Remove the additional key once no message signed with the old one is left in the queues, including those waiting in retry queues (by default up to 5 retries, 60 seconds apart). Messages in bad queues that you mean to process again need the old key too; their tokens expire 7 days after they were published.

Details:

- Publishing always signs with `Token:Key`. A service's own key is tried first, then the additional ones in order. Issuer, audience and expiry are checked for all of them, so keep the issuer and audience unchanged during the change.
- It applies only to messages on the bus, broadcasts included. HTTP authentication does not read these keys: people and services calling your API with a token signed with the old key need their own plan.
- `AddBus` throws when an additional key is blank or too short to sign with, or when `Token` has no key, issuer or audience. Listing the current key as an additional one is harmless.
- Keep the keys where you keep `Token:Key`; they are as secret as it is.

#### Keeping a message's token from working anywhere else

By default the token on a message is signed with the same key, issuer and audience as the tokens your HTTP API accepts, and it is good for 7 days. Anyone who can read a queue, a bad queue included, can then call the API as the user who published the message. Three settings, in code on `BusOptions` or in configuration, narrow that:

| Setting | Configuration | What it does |
|---|---|---|
| `UserTokenAudience` | `Bus__UserTokenAudience` | The audience written on message tokens and expected of them. Give the bus a name of its own, different from `Token:Audience`, and a message's token is refused by the API. |
| `AdditionalUserTokenAudiences` | `Bus__AdditionalUserTokenAudiences__0`, `__1`... | Audiences a service also accepts when reading, for the change below. |
| `UserTokenLifetime` | `Bus__UserTokenLifetime` (`01:00:00`) | How long a message's token is good for. It has to outlast the message's retries, and its stay in a bad queue if you process messages from there with their user. |
| `PublishUserToken` | `Bus__PublishUserToken` (`false`) | Send no user at all. For services where no consumer reads the user. |

Changing the audience is done like changing the key. Finish each step on **every** service that shares the broker before starting the next, or services dead-letter each other's messages:

1. **Accept the new audience.** Deploy with it in `AdditionalUserTokenAudiences`. The old audience is still written. Every service must run a version of the package that has these settings.
2. **Write the new audience.** Deploy with `UserTokenAudience` set to it and the old audience (your `Token:Audience`) in `AdditionalUserTokenAudiences`.
3. **Drop the old audience.** Remove it from `AdditionalUserTokenAudiences` once no message carrying it is left in the queues, retry queues included. Until then a token from an old message is still one the API accepts.

Turning `PublishUserToken` off needs no order between services: a message without a token is processed without a user everywhere.

### Consumer registration

```csharp
services.AddBusConsume();                                        // scan calling assembly
services.AddBusConsume(typeof(OrderCreatedConsumer).Assembly);  // specific assembly
```

---

## Broadcasting & Listeners

Broadcasts are fan-out messages delivered to **every running instance** simultaneously.

```csharp
// Send
await _broadcast.Broadcast(new PricingUpdated { Version = 42 });

// Trigger live consumer refresh across all instances
await _broadcast.RefreshConsumers();
```

```csharp
// Receive
public class PricingUpdatedListener : IListen<PricingUpdated>
{
    public async Task Process(PricingUpdated message) { ... }
    public async Task OnFail(Exception ex) { ... }  // optional
}

services.AddBusListen();                                            // scan calling assembly
services.AddBusListen(typeof(PricingUpdatedListener).Assembly);    // specific assembly
```

Broadcasts reach only the instances of the **sending** application (`ApplicationName`), and each one is persisted, confirmed, retried and dead-lettered like a message. For live updates that any service sends and any service's instances receive, use [signals](#signals-102).

---

## Signals (10.2)

A signal is a small, **transient** notification that something happened, for live updates: a screen to refresh, a progress bar, who is online. Any application can send one; every instance of every application subscribed to a matching topic gets a copy.

A signal is **not** a message. It is not persisted, not confirmed, not retried and not dead-lettered, it expires if no one takes it in time, and an instance that was away misses it. Send only what can be lost: a hint to refetch ("order 42 changed"), never the data itself, and never work that must happen.

```csharp
// Send (any application)
services.AddBusSignals();                                  // ISignal, a singleton

public class OrderSaved(ISignal signal)
{
    public async Task After(Order o)
    {
        // after the data is committed; returns false when the signal was dropped
        await signal.Send($"orders.changed.{o.CustomerId}", new OrderChanged { Id = o.Id });
    }
}
```

```csharp
// Receive (the applications that care, e.g. one holding browser connections)
public class OrderChangedReceiver(IHubContext<LiveHub> hub) : IReceiveSignal<OrderChanged>
{
    public Task Process(string topic, OrderChanged message) =>
        hub.Clients.Group($"order:{message.Id}").SendAsync("changed", message);
}

if (!noConsume)
    services.AddBusSignalReceivers(o =>
    {
        o.Subscribe("orders.#");                     // '*' = one word, '#' = any number of words
        o.OnSignalsMissed = (sp, ct) => Task.CompletedTask; // after a broker outage: tell clients to refetch
    }, typeof(OrderChangedReceiver).Assembly);
```

**How it works.** Signals go to one topic exchange per environment, `v3.{env}.signals`, shared by every application. Each receiving instance has a queue of its own, `v3.{env}.signals[.{app}]:{nodeId}`, exclusive and auto-deleted: the broker removes it when the instance goes away, and the client re-declares it, with its bindings and consumer, when the connection recovers. No queue is created per user, topic or receiver, so the broker's load grows with the number of instances, not with what they serve.

**Sending never waits on the broker and never throws because of it.** `Send` returns `false` and counts the drop (`sw_bus_signals_dropped_total`, tagged with the reason) when the bus is not connected yet or any more, when the broker is blocking publishers (a memory or disk alarm, dropped at once), or when the send takes longer than `SendTimeout` (2 s). Signals use a channel of the publisher connection, without confirms, as transient messages. `Send` throws `ArgumentException` only for the caller's mistakes: an empty topic, one over 255 bytes or with a wildcard, or a message larger than `MaxMessageBytes` (64 KB).

**Receiving.** Each signal is handled once per instance, at most, in a DI scope of its own, by every receiver of its type, `Concurrency` (4) at a time, so receivers must be safe to run in parallel. It is acknowledged after its receivers ran, whatever they did; a receiver that throws is logged (at most every 30 s) and counted (`sw_bus_signals_failed_total`). A signal whose type nobody receives is acknowledged and counted (`sw_bus_signals_unhandled_total`). The type is matched by its contract (`[Contract]`) when it has one, otherwise by its short class name.

**Limits on the broker.** A signal waiting longer than `MessageTtl` (30 s) in an instance's queue expires, and past `MaxQueueLength` (10,000) the oldest are dropped, so a slow or stuck instance never makes the broker hold more than that.

| `SignalOptions` | Default | |
|---|---|---|
| `SendTimeout` | 2 s | Longest a send may take before it is dropped |
| `MaxMessageBytes` | 64 KB | Larger signals throw |

| `SignalReceiverOptions` | Default | |
|---|---|---|
| `Subscribe(pattern)` | (required) | Topic patterns this instance receives |
| `MessageTtl` | 30 s | Signals older than this expire in the queue |
| `MaxQueueLength` | 10,000 | Past this, the oldest are dropped |
| `Concurrency` | 4 | Signals handled at the same time |
| `Prefetch` | 32 | Unacknowledged signals sent ahead; at least `Concurrency` |
| `OnSignalsMissed` | none | Called after the broker connection recovered |

Like `AddBusConsume`, gate `AddBusSignalReceivers` behind a setting for local runs: a local process with a shared environment's name would otherwise receive that environment's signals.

---

## Per-Queue Configuration

Fine-tune individual queues via `BusOptions.AddQueueOption`. The key is `"{ConsumerClass}.{MessageType}"` (case-insensitive).

```csharp
services.AddBus(config =>
{
    config.AddQueueOption(
        "OrderCreatedConsumer.OrderCreated",
        prefetch: 10,
        retryCount: 3,
        retryAfterSeconds: 30);

    // Enable priority queue (0–10 range)
    config.AddQueueOption(
        "PaymentConsumer.PaymentProcessed",
        priority: 10);

    // Process up to 8 messages of this queue at once on each node
    config.AddQueueOption(
        "ReportConsumer.ReportRequested",
        prefetch: 16,
        concurrency: 8);
});
```

---

## Extended Consumer Options (`IConsumeExtended`)

For consumers that need per-instance prefetch or priority without touching global config:

```csharp
// Typed consumer with runtime options
public class PriorityOrderConsumer : IConsumeExtended<OrderCreated>
{
    public async Task Process(OrderCreated message) { ... }

    public Task<ConsumerOptions> GetConsumerOptions() =>
        Task.FromResult(new ConsumerOptions { Prefetch = 8, Priority = 5 });
}

// Multi-message consumer with per-type options
public class MultiConsumer : IConsumeExtended
{
    public Task<IEnumerable<string>> GetMessageTypeNames() =>
        Task.FromResult<IEnumerable<string>>(new[] { "TypeA", "TypeB" });

    public Task<IDictionary<string, ConsumerOptions>> GetMessageTypeNamesWithOptions() =>
        Task.FromResult<IDictionary<string, ConsumerOptions>>(
            new Dictionary<string, ConsumerOptions>
            {
                ["TypeA"] = new ConsumerOptions { Prefetch = 4 },
                ["TypeB"] = new ConsumerOptions { Prefetch = 16, Priority = 3, Concurrency = 8 }
            });

    public async Task Process(string typeName, string message) { ... }
}
```

`IConsumeExtended` consumers are **hot-reloadable** — call `IBroadcast.RefreshConsumers()` to apply updated options across all running instances without restart.

A change of `Concurrency` moves the consumer to a new channel, because a channel's dispatch concurrency is fixed when it is created. The old channel finishes the messages it is processing and closes; messages it had prefetched but not started return to the queue and are taken by the new channel. No message is processed twice.

---

## Monitoring — `IConsumerReader`

Registered automatically by `AddBus()`. Returns live queue statistics from the RabbitMQ Management API with configurable caching.

```csharp
// All consumers
var all = await _reader.GetAllConsumersCount();

// Typed consumer + message type
var order = await _reader.GetConsumerCount<OrderConsumer, OrderCreated>();

// Multi-message consumer by message name
var generic = await _reader.GetConsumerCount<GenericConsumer>("OrderCreated");

// All queues for a consumer class
var byClass = await _reader.GetConsumerCount<OrderConsumer>();
```

**`ConsumerCount` fields:**

| Field | Description |
|---|---|
| `Name` | Consumer class name |
| `MessageName` | Message type name |
| `TotalNodes` | Active consumer instances |
| `ProcessingCount` | Messages in-flight (unacknowledged) |
| `QueueCount` | Messages ready in main queue |
| `RetryCount` | Messages in retry queue |
| `FailedCount` | Messages in dead-letter queue |
| `Priority` | Consumer priority level |
| `Prefetch` | QoS prefetch count |
| `IncomingRate` | Publish rate (msg/s) |
| `ProcessingRate` | Deliver rate to consumers (msg/s) |
| `AckRate` | Acknowledge rate (msg/s) |

```csharp
services.AddBus(config =>
{
    config.MonitoringCacheSeconds = 10;   // cache duration 3–60 s, default 5
    config.ManagementUrl      = "http://localhost:15672";  // defaults from AMQP URI
    config.ManagementUsername = "guest";
    config.ManagementPassword = "guest";
    config.VirtualHost        = "/";
});
```

---

## Error Queue Inspection — `IErrorQueueReader`

Peek at messages in retry or dead-letter queues without removing them.

```csharp
// Typed consumer
var failed = await _errorReader.Peek<OrderConsumer, OrderCreated>(ErrorQueueType.Bad, count: 20);

// Multi-message consumer
var retrying = await _errorReader.Peek<GenericConsumer>("OrderCreated", ErrorQueueType.Retry);

// Raw queue name
var raw = await _errorReader.PeekByQueueName("v3.production.orderconsumer.ordercreated.bad");
```

**`ErrorMessage` properties:**

| Property | Description |
|---|---|
| `RawBody` | Original JSON payload |
| `Exchange` | Exchange where message was published |
| `RoutingKey` | Routing key used at publish |
| `Properties` | All AMQP properties |
| `Headers` | Extracted AMQP headers |
| `CorrelationId` | Correlation ID if set |
| `ExceptionHistory` | All recorded exceptions oldest-first |
| `LastException` | Most recent exception string |

---

## Operational Events Pipeline

SW.Bus emits strongly-typed lifecycle events that flow through a lock-free buffered pipeline. The goal is **observability and diagnostics**, not logging.

### Events emitted

| Event | Trigger |
|---|---|
| `PublishStarted` | Message about to be published |
| `PublishCompleted` | Publish succeeded (includes duration ms, payload bytes) |
| `PublishFailed` | Publish threw an exception |
| `MessageProcessingStarted` | Consumer received and started processing |
| `MessageProcessingCompleted` | Processed successfully (includes duration ms) |
| `MessageProcessingFailed` | Consumer threw an exception (type, message, stack trace) |
| `MessageRetryScheduled` | Message rejected back to retry queue |
| `MessageMovedToDeadLetter` | Message exhausted retries |
| `ConsumerConnected` | Consumer channel attached to a queue |
| `ConsumerDisconnected` | Consumer channel shut down |
| `QueueBackpressureDetected` | Queue depth exceeded `QueueBackpressureThreshold` |

Every event carries: `TimestampUtc`, `SchemaVersion`, `EventName`, `MachineName`, `Environment`, `ApplicationName`, `Exchange`, `QueueName`, `ConsumerName`, `MessageType`, `MessageId`, `CorrelationId`, `CausationId`, `TraceId`, `SpanId`, `DeliveryTag`.

### Pipeline architecture

```
Consumer / Publisher hot path
       │  (non-blocking TryWrite)
       ▼
  BoundedChannel<IOperationalEvent>  ← configurable capacity, drop-oldest on full
       │
       ▼  (BackgroundService, configurable flush interval)
  OperationalEventDispatcher
       ├── InMemoryOperationalEventStore  (ring buffer — always present)
       └── [your IOperationalEventBatchSink registrations]
```

### Plugging in a custom external sink

```csharp
using SW.Bus.RabbitMqExtensions;

public class ElasticsearchSink : IOperationalEventBatchSink
{
    public async Task PublishBatch(IReadOnlyList<IOperationalEvent> events,
        CancellationToken cancellationToken = default)
    {
        await _esClient.BulkAsync(events, cancellationToken);
    }
}

// Sinks stack additively — InMemoryStore is always active alongside yours
services.AddSingleton<IOperationalEventBatchSink, ElasticsearchSink>();
```

### OpenTelemetry tracing

```csharp
services.AddOpenTelemetry()
    .WithTracing(b => b
        .AddSource("SimplyWorks.Bus")   // ActivitySource name
        .AddOtlpExporter());
```

### Prometheus / OpenTelemetry metrics (meter name: `"SimplyWorks.Bus"`)

```csharp
services.AddOpenTelemetry()
    .WithMetrics(b => b
        .AddMeter("SimplyWorks.Bus")
        .AddPrometheusExporter());
```

| Instrument | Type | Description |
|---|---|---|
| `sw_bus_publish_started_total` | Counter | Publish attempts |
| `sw_bus_publish_completed_total` | Counter | Successful publishes |
| `sw_bus_publish_failed_total` | Counter | Failed publishes |
| `sw_bus_processing_started_total` | Counter | Messages picked up |
| `sw_bus_processing_completed_total` | Counter | Messages processed successfully |
| `sw_bus_processing_failed_total` | Counter | Messages that threw exceptions |
| `sw_bus_retry_scheduled_total` | Counter | Messages sent to retry queue |
| `sw_bus_dead_letter_total` | Counter | Messages moved to dead-letter |
| `sw_bus_operational_event_dropped_total` | Counter | Events dropped (buffer full) |
| `sw_bus_processing_latency_ms` | Histogram | Consumer processing time |
| `sw_bus_publish_latency_ms` | Histogram | Publish time |

### Pipeline configuration

```csharp
services.AddBus(config =>
{
    config.OperationalEventsEnabled         = true;   // default
    config.OperationalEventsBufferCapacity  = 8192;   // channel buffer before drop
    config.OperationalEventsBatchSize       = 256;    // events per flush batch
    config.OperationalEventsFlushIntervalMs = 1000;   // ms between flushes
    config.OperationalEventsDropOldest      = true;    // drop strategy when full
    config.OperationalEventsSchemaVersion   = "1.0";  // stamped on every event
    config.OperationalEventsStoreCapacity   = 10000;  // in-memory ring buffer size
});
```

---

## Dashboard Data Service — `IBusDashboardDataService`

All dashboard data is exposed through `IBusDashboardDataService` (defined in `SimplyWorks.Bus.RabbitMqExtensions`, implemented and registered by `SimplyWorks.Bus`). Inject it directly to build your own custom dashboard, REST API, or health probe — no dependency on `SimplyWorks.Bus.RabbitMqViewer` needed. See [Building a Custom Dashboard](#building-a-custom-dashboard) for a complete guide.

```csharp
public class OpsController : ControllerBase
{
    private readonly IBusDashboardDataService _dash;
    public OpsController(IBusDashboardDataService dash) => _dash = dash;

    [HttpGet("ops/summary")]
    public async Task<IActionResult> Summary()
        => Ok(await _dash.GetSummaryAsync());

    [HttpGet("ops/consumers")]
    public async Task<IActionResult> Consumers()
        => Ok(await _dash.GetConsumerHealthAsync());

    [HttpGet("ops/queues")]
    public async Task<IActionResult> Queues()
        => Ok(await _dash.GetQueueDetailsAsync());

    [HttpGet("ops/retries")]
    public async Task<IActionResult> Retries()
        => Ok(await _dash.GetRetryAnalysisAsync());

    [HttpGet("ops/dead-letters")]
    public async Task<IActionResult> DeadLetters()
        => Ok(await _dash.GetDeadLetterSummaryAsync());

    [HttpGet("ops/alerts")]
    public async Task<IActionResult> Alerts()
        => Ok(await _dash.GetAlertsAsync());

    [HttpGet("ops/events")]
    public IActionResult Events(
        [FromQuery] string? consumer, [FromQuery] string? messageType,
        [FromQuery] string? correlationId, [FromQuery] string? traceId,
        [FromQuery] string? eventName, [FromQuery] int limit = 200)
        => Ok(_dash.GetRecentEvents(new OperationalEventFilter(
            ConsumerName: consumer, MessageType: messageType,
            CorrelationId: correlationId, TraceId: traceId,
            EventName: eventName, Limit: limit)));
}
```

**View models:**

| Record | Key fields |
|---|---|
| `DashboardSummary` | `TotalConsumers`, `UnhealthyConsumers`, `DisconnectedConsumers`, `TotalQueueDepth`, `TotalRetryBacklog`, `TotalDeadLetterBacklog`, `TotalIncomingRate`, `TotalAckRate`, `ActiveAlerts`, `LastUpdatedUtc` |
| `ConsumerHealthView` | All `ConsumerCount` fields + `QueueName`, `IsBackpressured`, `HealthStatus` (`AlertSeverity`) |
| `QueueDetailView` | Main/retry/dead-letter queue names and depths, consumer count, rates |
| `RetryAnalysisView` | Per-consumer retry backlog ordered by size with severity |
| `DeadLetterSummaryView` | Per-consumer DL count, last exception type/message, last failure timestamp |
| `DashboardAlert` | `Severity` (`Info/Warning/Critical`), `Title`, `Detail`, `QueueName`, `ConsumerName`, `TimestampUtc` |

**`OperationalEventFilter` fields** (all optional, string fields are case-insensitive substring matches):

`ApplicationName`, `ConsumerName`, `MessageType`, `CorrelationId`, `TraceId`, `QueueName`, `EventName` (exact), `From`, `To`, `Limit` (default 200)

---

## Custom Alert Thresholds — `IAlertEvaluator`

Default thresholds are configured on `BusOptions`:

```csharp
services.AddBus(config =>
{
    config.AlertRetryWarningThreshold       = 10;   // Warning when retry backlog ≥ N
    config.AlertRetryCriticalThreshold      = 100;  // Critical when retry backlog ≥ N
    config.AlertDeadLetterCriticalThreshold = 100;  // Critical when DL count ≥ N
    config.QueueBackpressureThreshold       = 5000; // backpressure warning threshold
});
```

To apply domain-specific or SLA-based thresholds, replace the default evaluator:

```csharp
public class MyAlertEvaluator : IAlertEvaluator
{
    public IReadOnlyList<DashboardAlert> Evaluate(ConsumerHealthView[] consumers)
    {
        var alerts = new List<DashboardAlert>();
        foreach (var c in consumers)
        {
            if (c.Name == "PaymentConsumer" && c.FailedCount > 0)
                alerts.Add(new DashboardAlert(
                    AlertSeverity.Critical, "Payment Dead Letter",
                    $"{c.FailedCount} failed payments require immediate attention.",
                    c.QueueName, c.Name, DateTime.UtcNow));
        }
        return alerts;
    }
}

// Register before AddBus() — TryAddSingleton means yours wins
services.AddSingleton<IAlertEvaluator, MyAlertEvaluator>();
services.AddBus(...);
```

---

## Building a Custom Dashboard

If you do not want to use `SimplyWorks.Bus.RabbitMqViewer` — e.g. you want React, Blazor, an existing admin framework, or a JSON API for a mobile app — everything you need is in `SimplyWorks.Bus.RabbitMqExtensions`. You **never** need to install the viewer package.

### Package requirements

```bash
dotnet add package SimplyWorks.Bus                       # core runtime (always required)
dotnet add package SimplyWorks.Bus.RabbitMqExtensions    # contracts + data service
# SimplyWorks.Bus.RabbitMqViewer is NOT needed
```

### What the library provides

All interfaces below are registered automatically by `services.AddBus(...)`. Just inject what you need.

| Interface | Description |
|---|---|
| `IBusDashboardDataService` | Aggregate read layer — summary, consumer health, queues, retries, dead letters, alerts, events |
| `IConsumerReader` | Raw per-consumer queue statistics from the RabbitMQ Management API (with configurable caching) |
| `IErrorQueueReader` | Peek at messages in retry and dead-letter queues without removing them |
| `IOperationalEventStore` | Query the in-memory event ring buffer with `OperationalEventFilter` |
| `IAlertEvaluator` | Evaluate a `ConsumerHealthView[]` snapshot and return `DashboardAlert` objects |
| `IOperationalEventBatchSink` | Implement to stream event batches to external systems (Elasticsearch, ClickHouse, etc.) |

### Minimal REST API example (no viewer package)

```csharp
// Program.cs
builder.Services.AddBus(config => { config.ApplicationName = "MyApp"; /* ... */ });
builder.Services.AddBusPublish();
builder.Services.AddBusConsume();

var app = builder.Build();

app.MapGet("/ops/summary",      async (IBusDashboardDataService d) => await d.GetSummaryAsync());
app.MapGet("/ops/consumers",    async (IBusDashboardDataService d) => await d.GetConsumerHealthAsync());
app.MapGet("/ops/queues",       async (IBusDashboardDataService d) => await d.GetQueueDetailsAsync());
app.MapGet("/ops/retries",      async (IBusDashboardDataService d) => await d.GetRetryAnalysisAsync());
app.MapGet("/ops/dead-letters", async (IBusDashboardDataService d) => await d.GetDeadLetterSummaryAsync());
app.MapGet("/ops/alerts",       async (IBusDashboardDataService d) => await d.GetAlertsAsync());
app.MapGet("/ops/events",       (IBusDashboardDataService d,
                                  string? consumer, string? messageType,
                                  string? eventName, int limit = 100) =>
    d.GetRecentEvents(new OperationalEventFilter(
        ConsumerName: consumer, MessageType: messageType,
        EventName: eventName, Limit: limit)));

app.Run();
```

### Querying the operational event store directly

```csharp
public class MyOpsService
{
    private readonly IOperationalEventStore _store;
    public MyOpsService(IOperationalEventStore store) => _store = store;

    public IReadOnlyList<IOperationalEvent> GetRecentFailures(int limit = 50) =>
        _store.GetRecent(new OperationalEventFilter(
            EventName: "MessageProcessingFailed",
            Limit: limit));

    public long TotalEventsSinceStartup => _store.TotalReceived;
}
```

### Pattern matching on event records

All events are strongly typed C# records inheriting from `OperationalEventBase`. Use pattern matching to extract type-specific fields:

```csharp
foreach (var evt in _store.GetRecent())
{
    switch (evt)
    {
        case MessageProcessingFailed f:
            Console.WriteLine($"[FAIL]     {f.ConsumerName} — {f.ExceptionType}: {f.ExceptionMessage}");
            break;
        case MessageProcessingCompleted c:
            Console.WriteLine($"[OK]       {c.ConsumerName} in {c.ProcessingDurationMs:F1} ms");
            break;
        case MessageRetryScheduled r:
            Console.WriteLine($"[RETRY]    {r.ConsumerName} attempt {r.RetryCount}, {r.RemainingRetryCount} remaining");
            break;
        case MessageMovedToDeadLetter dl:
            Console.WriteLine($"[DLQ]      {dl.ConsumerName} → {dl.DeadLetterRoutingKey}");
            break;
        case QueueBackpressureDetected bp:
            Console.WriteLine($"[PRESSURE] {bp.QueueName} depth={bp.QueueDepth} threshold={bp.Threshold}");
            break;
        case ConsumerConnected cc:
            Console.WriteLine($"[CONNECT]  {cc.ConsumerName} tag={cc.ConsumerTag}");
            break;
        case ConsumerDisconnected cd:
            Console.WriteLine($"[DISCONN]  {cd.ConsumerName} reason={cd.Reason}");
            break;
        case PublishFailed pf:
            Console.WriteLine($"[PUB FAIL] {pf.MessageType} — {pf.ExceptionType}");
            break;
    }
}
```

### Replacing or extending the in-memory event store

Register `IOperationalEventBatchSink` to stream events alongside the built-in ring buffer:

```csharp
public class ElasticsearchSink : IOperationalEventBatchSink
{
    public async Task PublishBatch(IReadOnlyList<IOperationalEvent> events,
        CancellationToken cancellationToken = default)
        => await _esClient.BulkAsync(events, cancellationToken);
}

services.AddSingleton<IOperationalEventBatchSink, ElasticsearchSink>();
services.AddBus(...); // in-memory store and your sink both active
```

To **replace** query access with your own persistent store:

```csharp
public class ClickHouseEventStore : IOperationalEventStore, IOperationalEventBatchSink
{
    public long TotalReceived => /* query row count */;
    public IReadOnlyList<IOperationalEvent> GetRecent(OperationalEventFilter? filter = null)
        => /* translate filter → SQL → query */;
    public async Task PublishBatch(IReadOnlyList<IOperationalEvent> events,
        CancellationToken ct = default)
        => await _clickHouse.BulkInsertAsync(events, ct);
}

// Register BEFORE AddBus() — TryAddSingleton means yours wins
services.AddSingleton<ClickHouseEventStore>();
services.AddSingleton<IOperationalEventStore>(sp => sp.GetRequiredService<ClickHouseEventStore>());
services.AddSingleton<IOperationalEventBatchSink>(sp => sp.GetRequiredService<ClickHouseEventStore>());
services.AddBus(...);
```

### Health probe using `ConsumerHealthView.HealthStatus`

```csharp
builder.Services.AddHealthChecks()
    .AddAsyncCheck("bus-consumers", async (IBusDashboardDataService dash, ct) =>
    {
        var consumers    = await dash.GetConsumerHealthAsync(ct);
        var disconnected = consumers.Where(c => c.TotalNodes == 0).ToList();
        var critical     = consumers.Where(c => c.HealthStatus == AlertSeverity.Critical).ToList();

        if (disconnected.Any())
            return HealthCheckResult.Unhealthy(
                $"{disconnected.Count} consumer(s) disconnected: " +
                string.Join(", ", disconnected.Select(c => c.Name)));

        if (critical.Any())
            return HealthCheckResult.Degraded($"{critical.Count} consumer(s) in critical state.");

        return HealthCheckResult.Healthy($"{consumers.Length} consumer(s) all healthy.");
    });
```

---

## Operations Viewer Dashboard

`SimplyWorks.Bus.RabbitMqViewer` adds a server-rendered operations dashboard built with **Pico.css + HTMX**. No JavaScript framework required. All tables auto-refresh via HTMX polling with CSS animations.

```bash
dotnet add package SimplyWorks.Bus.RabbitMqViewer
```

### Pages

| Route | Content |
|---|---|
| `/bus-viewer` | **Overview** — summary cards, consumer health table, active alerts, live event feed |
| `/bus-viewer/consumers` | **Consumer Health** — full grid with status badges, rates, prefetch, priority |
| `/bus-viewer/queues` | **Queue Details** — main + retry + dead-letter depths and rates per queue |
| `/bus-viewer/retries` | **Retry Analysis** — consumers with retry backlogs ordered by severity |
| `/bus-viewer/dead-letters` | **Dead-Letter Inspection** — counts, last exception, last failure timestamp |
| `/bus-viewer/events` | **Live Events** — filterable operational event stream with inline exception details |
| `/bus-viewer/login` | **Login page** — form-based credential entry (no browser credential caching) |
| `/bus-viewer/logout` | **Logout** — clears session cookie and redirects to login |

### UI features

- 🌗 **Dark / Light mode toggle** — persisted in `localStorage`; theme restored before first paint to prevent flash
- ⚠️ **Critical status tooltips** — hovering a "⚠ Critical" badge shows a bullet list of exactly why the consumer is critical (disconnected nodes, dead-letter count, retry count, backpressure, publish/ack imbalance)
- ✨ **Live refresh animations** — a blue-purple shimmer bar sweeps the top edge of each table zone while loading; each `<tbody>` row slides up and fades in with a 60 ms stagger on data arrival
- 🔴 **Pulsing live-data dot** — a green dot next to "Updated HH:mm:ss" confirms live polling is active
- Data auto-refreshes: consumer/queue/retry tables every 10 s, events every 5 s, dead-letters every 15 s

### Registration

```csharp
// Program.cs / Startup.ConfigureServices — call after AddBus()
builder.Services.AddBusViewer(o => o.UseBasicAuth());
```

```csharp
// Middleware pipeline
app.UseStaticFiles();       // serves /_content/SimplyWorks.Bus.RabbitMqViewer/bus-viewer.css
app.UseRouting();
app.UseAuthentication();    // required for RequirePolicy() mode
app.UseAuthorization();
app.UseBusViewer();
app.MapRazorPages();        // discovers BusViewer area automatically
```

> **Note:** `UseBusViewer()` can be placed at any position in the pipeline. When `UseBasicAuth()` is active, an `IStartupFilter` automatically inserts the viewer's authentication gate at the very beginning of the pipeline — before `UseAuthorization` — so 403 errors from the host application's authorization policies can never block the viewer.

### Authentication

#### Mode 1 — Form-based login (`UseBasicAuth()`)

Credentials are validated against `IConfiguration` at request time (supports secret rotation without restart). On success a short-lived **session cookie** is issued:

- Cookie `.BusViewerAuth`, path-scoped to `/bus-viewer`, `HttpOnly`, `SameSite=Strict`
- **Session-only**: deleted when the browser closes, 8-hour absolute maximum
- No browser credential caching (unlike HTTP Basic auth browser dialogs)
- Logout at `/bus-viewer/logout` clears the cookie immediately

```csharp
builder.Services.AddBusViewer(o => o.UseBasicAuth(
    usernameConfigKey: "BusViewer:Username",   // default key
    passwordConfigKey: "BusViewer:Password")); // default key
```

```json
{
  "BusViewer": { "Username": "ops", "Password": "super-secret" }
}
```

Environment variable equivalents: `BusViewer__Username`, `BusViewer__Password`

Both must be set. While either is empty the login answers `503` and signs nobody in.

#### Mode 2 — Decoupled / policy (recommended for production)

Delegates entirely to the host's authorization pipeline. Any scheme works (JWT, cookie, OIDC, Windows Auth):

```csharp
builder.Services.AddAuthorization(o =>
    o.AddPolicy("OpsOnly", p => p.RequireRole("ops")));

builder.Services.AddBusViewer(o => o.RequirePolicy("OpsOnly"));
```

#### Mode 3 — Anonymous (development only)

A viewer registered with no mode at all starts only when the environment is `Development`. Anywhere else an open viewer has to be asked for with `AllowAnonymous()`, and startup throws `InvalidOperationException` without it. When `IHostEnvironment.IsProduction()` is true it throws as well unless explicitly suppressed:

```csharp
builder.Services.AddBusViewer(o =>
{
    o.AllowAnonymous();
    o.AllowAnonymousInProduction = true; // only if behind proxy/network policy
});
```

### Viewer options reference

| Option | Default | Description |
|---|---|---|
| `Title` | `"SW.Bus Operations"` | Header title displayed in the sidebar |
| `AuthMode` | `None` | Set via `RequirePolicy()`, `UseBasicAuth()`, or `AllowAnonymous()` |
| `PolicyName` | `null` | Policy name used when `AuthMode = Policy` |
| `UsernameConfigKey` | `"BusViewer:Username"` | Config key for the login username |
| `PasswordConfigKey` | `"BusViewer:Password"` | Config key for the login password |
| `AllowAnonymousInProduction` | `false` | Suppress production guard for anonymous mode |

---

## Full `BusOptions` Reference

```csharp
services.AddBus(config =>
{
    // ── Identity ──────────────────────────────────────────────────────────
    config.ApplicationName = "OrderService";

    // ── Connection ────────────────────────────────────────────────────────
    config.HeartBeatTimeOut   = 60;                      // heartbeat seconds (0 = off)
    config.ManagementUrl      = "http://localhost:15672"; // defaults from AMQP URI
    config.ManagementUsername = "guest";
    config.ManagementPassword = "guest";
    config.VirtualHost        = "/";

    // ── Queue defaults ────────────────────────────────────────────────────
    config.DefaultQueuePrefetch       = 4;   // QoS prefetch per consumer
    config.DefaultConsumerConcurrency = 1;   // messages of one queue processed at once per node
    config.DefaultRetryCount          = 5;   // retries before dead-letter
    config.DefaultRetryAfter          = 60;  // seconds between retries
    config.DefaultMaxPriority         = 0;   // 0 = priority queues disabled

    // ── Per-queue overrides ───────────────────────────────────────────────
    config.AddQueueOption("OrderConsumer.OrderCreated",
        prefetch: 10, retryCount: 3, retryAfterSeconds: 30, priority: 5, concurrency: 4);

    // ── Publishing and shutdown ───────────────────────────────────────────
    config.PublisherConfirms = true;                     // a publish waits for the broker's confirm
    config.PublishTimeout    = TimeSpan.FromSeconds(15); // a publish the broker hasn't taken by then throws
    config.DrainTimeout      = TimeSpan.FromSeconds(30); // wait for running messages on stop

    // ── Broadcast listeners ───────────────────────────────────────────────
    config.ListenRetryCount = 5;
    config.ListenRetryAfter = 60;

    // ── Monitoring ────────────────────────────────────────────────────────
    config.MonitoringCacheSeconds = 5;    // cache management API responses (3–60)

    // ── JWT context propagation ───────────────────────────────────────────
    config.Token.Key      = "your-secret-key";
    config.Token.Issuer   = "your-issuer";
    config.Token.Audience = "your-audience";
    config.AdditionalUserTokenKeys.Add("another-accepted-key");    // while changing the key; also Bus:AdditionalUserTokenKeys
    config.OnInvalidUserToken = InvalidUserTokenBehavior.Fail;     // or ContinueAnonymous, ContinueAnonymousSilently

    // ── Operational events pipeline ───────────────────────────────────────
    config.OperationalEventsEnabled         = true;
    config.OperationalEventsBufferCapacity  = 8192;    // channel buffer before drop
    config.OperationalEventsBatchSize       = 256;     // events per flush batch
    config.OperationalEventsFlushIntervalMs = 1000;    // ms between flushes
    config.OperationalEventsDropOldest      = true;    // drop strategy when buffer full
    config.OperationalEventsSchemaVersion   = "1.0";   // stamped on every event
    config.OperationalEventsStoreCapacity   = 10000;   // in-memory ring buffer size

    // ── Alert thresholds ─────────────────────────────────────────────────
    config.QueueBackpressureThreshold       = 5000;    // queue depth → backpressure event
    config.AlertRetryWarningThreshold       = 10;      // retry count → Warning alert
    config.AlertRetryCriticalThreshold      = 100;     // retry count → Critical alert
    config.AlertDeadLetterCriticalThreshold = 100;     // DL count → Critical alert
});
```

---

## Architecture

```
┌─────────────────────────────────────────────────────────────────┐
│                        RabbitMQ Broker                          │
│  Process Exchange (direct) ──► Consumer Queue                   │
│                                    │ on failure                 │
│                                    ▼                            │
│  Dead-Letter Exchange ──► Retry Queue ──► (TTL) ──► Consumer Q  │
│                       └──► Bad Queue (exhausted retries)        │
│                                                                 │
│  Node Exchange (direct) ──► Per-Instance Queue (broadcasts)     │
└─────────────────────────────────────────────────────────────────┘
          ▲                       │
          │ publish               │ consume
          ▼                       ▼
┌─────────────────────────────────────────────────────────────────┐
│                    SimplyWorks.Bus Runtime                       │
│  BasicPublisher ─── ActivitySource ─── OperationalEventPublisher│
│  ConsumerRunner ─── ActivitySource ─── OperationalEventPublisher│
│  ConsumersService ──────────────────── OperationalEventPublisher│
│                                                                 │
│  OperationalEventDispatcher (BackgroundService)                 │
│  ├── InMemoryOperationalEventStore (ring buffer)                │
│  └── [custom IOperationalEventBatchSink sinks]                  │
│                                                                 │
│  BusDashboardDataService ── IConsumerReader (+ cache)           │
│                          ── IOperationalEventStore              │
│                          ── IAlertEvaluator                     │
└─────────────────────────────────────────────────────────────────┘
          │
          ▼ (optional)
┌─────────────────────────────────────────────────────────────────┐
│         SimplyWorks.Bus.RabbitMqViewer                          │
│  /bus-viewer            Overview dashboard                      │
│  /bus-viewer/consumers  Consumer health grid                    │
│  /bus-viewer/queues     Queue depths & rates                    │
│  /bus-viewer/retries    Retry analysis                          │
│  /bus-viewer/dead-letters Dead-letter inspection                │
│  /bus-viewer/events     Live operational event stream           │
└─────────────────────────────────────────────────────────────────┘
```

**Queue naming convention:**

```
{env}.{app}.{ConsumerClass}.{MessageType}
{env}.{app}.{ConsumerClass}.{MessageType}.retry
{env}.{app}.{ConsumerClass}.{MessageType}.bad
```

Example with `ApplicationName = "OrderService"` in `Development`:
```
v3.development.orderservice.ordercreatedconsumer.ordercreated
v3.development.orderservice.ordercreatedconsumer.ordercreated.retry
v3.development.orderservice.ordercreatedconsumer.ordercreated.bad
```

---

## Testing

### Unit tests

```csharp
// Replace IPublish with a no-op — no RabbitMQ connection required
services.AddBusPublishMock();

// IBusDashboardDataService, IConsumerReader, IErrorQueueReader are standard
// interfaces — mock them with any mocking library
```

### Integration tests

The `SW.Bus.IntegrationTests` project spins up a real RabbitMQ container (`rabbitmq:3.13-management`) via [Testcontainers](https://testcontainers.com/). Docker must be running.

```bash
dotnet test SW.Bus.IntegrationTests/SW.Bus.IntegrationTests.csproj
```

#### What is tested

**`ConsumerRefreshTests`** — calls `IBroadcast.RefreshConsumers` after a consumer's message type disappears, and asserts the consumer stops reading from that queue while the queue itself is left in place.

**`ConcurrencyTests`**: a queue runs as many messages at once as its concurrency; at 1 it runs them one at a time in order; concurrency comes from the consumer options, then `AddQueueOption`, then `DefaultConsumerConcurrency`, and prefetch caps it; a refresh moves a consumer to a new concurrency without processing a message twice; a refresh applies a new prefetch; concurrent publishes from one scope and from many scopes all arrive.

**`ConnectionTests`**: a publish against a stopped broker throws, and publishing resumes when it returns; a publish the broker blocks (a memory alarm) fails after `PublishTimeout`, and publishing resumes when the alarm clears; the consumer connection is named after the application; a broker restart leaves exactly one consumer per queue (read through `IConsumerReader`) and on the node queue; a host whose broker is down at boot starts, reports not connected, and connects when the broker returns.

**`DrainAndRetryTests`**: stopping lets running messages finish and acknowledge, and returns the ones not started; a message still running at the drain timeout returns to its queue; a failing message is retried its retry count and then moved to the bad queue with the same headers as before.

**`PublishedValuesTests`**: values published beside the body reach the consumer as bus values.

**`UserTokenKeyTests`**: hosts that sign with different keys process each other's messages and broadcasts, with their user, when each lists the other's key as an additional one; a message signed with a key nobody listed goes to the bad queue without a retry.

**`SignalTests`**: every subscribed instance gets each signal once; topic patterns choose what an instance receives; a failing receiver or a type nobody receives loses only that signal; the instance queue is exclusive, auto-deleted and carries its TTL, length and drop-head; a full queue drops the oldest; signals older than the TTL expire; receivers run up to the concurrency at once; bad topics and oversized signals throw; a blocking broker makes sends drop at once and they resume when it stops; a stopped broker makes sends drop within the timeout, and receivers come back with it with `OnSignalsMissed` called and one consumer; a stopped instance leaves no queue behind.

#### Structure

| File | Role |
|---|---|
| `BusHarness` | Boots a real `IHost` against a container's connection string; waits for `ConsumersService` to declare topology |
| `Broker` | Container helpers: stop and start the broker application, read a queue's counts and consumers |
| `DynamicConsumer` | `IConsume` whose message types can change at runtime, like an application's database-driven consumers |
| `WorkConsumer` | `IConsumeExtended` whose types, options and handlers a test sets, recording how many ran at once and in what order |
| `ConsumerRefreshTests` and the classes above | The scenarios above |

---

## Dependencies

| Package | Version | Used for |
|---|---|---|
| `RabbitMQ.Client` | 7.2.2 | AMQP connection and channel management |
| `EasyNetQ.Management.Client` | 3.0.1 | RabbitMQ Management API calls |
| `Scrutor` | 4.2.2 | Assembly scanning for consumers |
| `SimplyWorks.HttpExtensions` | 8.1.1 | JWT and request context propagation |
| `SimplyWorks.PrimitiveTypes` | 10.0.0 | `RequestContext`, `IConsume<T>`, etc. |

---

## Concurrency, Publisher Confirms and Shutdown

### Consumer concurrency

Every queue a node consumes has its own channel. The channel's consumer dispatch concurrency is how many messages of that queue the node processes at the same time:

| Setting | Where | Default |
|---|---|---|
| `ConsumerOptions.Concurrency` | `IConsumeExtended` / `IConsumeExtended<T>` options | null: falls through |
| `concurrency:` | `BusOptions.AddQueueOption` | null: falls through |
| `BusOptions.DefaultConsumerConcurrency` | the bus | 1 |

- **1** processes the queue's messages one at a time, in the order they arrive on the node. This is the behaviour of 10.x.
- **Above 1** processes them in parallel and their order is not kept. The consumer must be safe to run concurrently (it gets a DI scope per message, as before).
- **Prefetch still caps it.** The broker never sends a node more than prefetch unacknowledged messages, so the effective concurrency is the smaller of the two. Prefetch is the buffer, concurrency is the parallelism.
- Broadcast listeners (`IListen<T>`) always run one at a time.

Parallel handlers also run in parallel against whatever they call: a database pool, a partner's API, memory for payloads. Size the concurrency with that in mind.

### Publisher confirms

With `BusOptions.PublisherConfirms` (default true), `IPublish`, `IPublishWithValues` and `IBroadcast` complete only when the broker confirms it has the message, and throw when the broker refuses it or cannot be reached. A publish that returned means the broker has the message.

- Each DI scope publishes on a channel of its own, opened on the scope's first publish and closed with the scope. The channel is safe to publish on from several threads of the scope.
- A publish waits about one broker round trip (plus the broker's disk write for persistent messages) for its confirm. Publishes in parallel (for example `Task.WhenAll`) share that wait.
- The client adds an `x-dotnet-pub-seq-no` header to each confirmed message, its own tracking number. The original's is not copied to the dead-letter copy of a failed message; the copy carries the number of its own confirmed publish.
- The publisher connection and the consumer connection are separate, as before, so the broker's flow control on a busy publisher never holds back consumer acknowledgements.
- A publish waits at most `BusOptions.PublishTimeout` (default 15 s) to open its channel, send, and be confirmed, then throws a `BusException`. A broker short of memory or disk blocks every connection that publishes until the alarm clears; without the timeout, each publishing request would wait that long. A publish that timed out may or may not have reached the broker. `TimeSpan.Zero` waits as long as it takes.
- A channel's close is bounded too, so a scope that ends while the broker blocks publishers is not held either.

### Dead-lettering

A message that fails its last retry is copied to its bad queue on a confirmed channel of the publisher connection, and only then acknowledged. If the broker does not confirm the copy (it is down, or blocking publishers past `PublishTimeout`), the message is rejected to its retry queue instead, and comes back after its retry delay to be dead-lettered again. A failed message is therefore never lost between the two, though a crash between the copy and the acknowledgement can leave it in the bad queue twice.

### Connecting and recovery

The bus no longer connects inside `AddBus` or `AddBusPublish`. The connections open, and the exchanges are declared, in the background after the host starts, retrying until the broker answers. A host whose broker is down at boot therefore starts, and connects when the broker returns. Use `IBusConnectionStatus.IsConnected` (and `LastError`) for a readiness check.

After an outage the client's automatic recovery reconnects and restores the exchanges, queues, bindings and consumers on their existing channels. The bus does not re-attach consumers itself, so a recovered node has exactly one consumer per queue.

### Shutdown

When the host stops, the bus:

1. stops starting new messages and cancels every consumer at the broker;
2. waits up to `BusOptions.DrainTimeout` (default 30 s, also bounded by the host's shutdown token) for the messages being processed to finish and be acknowledged; they can still publish;
3. closes the channels and connections.

Messages prefetched but not started, and any still running when the drain times out, are unacknowledged and return to their queue when the channel closes, to be processed again by another node. The .NET host's own `HostOptions.ShutdownTimeout` (30 s by default) and, on Kubernetes, `terminationGracePeriodSeconds` (30 s by default) must leave room for the drain.

---

## Upgrading to 10.2

10.2 adds [signals](#signals-102) and changes nothing that exists: no interface, option, queue, exchange or binding of 10.1 is touched, so 10.1 and 10.2 nodes run side by side. The signal exchange `v3.{env}.signals` is declared only by applications that call `AddBusSignals` or `AddBusSignalReceivers`. The bus now also logs when the broker blocks and unblocks the publisher connection (a memory or disk alarm).

## Upgrading to 10.1

10.1 moves the bus to RabbitMQ.Client 7. The public interfaces (`IPublish`, `IPublishWithValues`, `IBroadcast`, `IConsume`, `IConsume<T>`, `IConsumeExtended`, `IListen<T>`) and the option names are unchanged. Queue names, arguments and bindings, the retry and bad queue TTLs, and the exchanges are exactly as they were, so a 10.1 node redeclares an existing 10.0 topology without the broker refusing it, and 10.0 and 10.1 nodes can run side by side during a rollout.

What changes in behaviour:

- **Concurrency.** New, per queue; the default of 1 keeps the 10.x behaviour.
- **Publisher confirms.** On by default: a publish now waits for the broker and throws when the broker does not have the message. Set `PublisherConfirms = false` for the 10.x fire-and-forget behaviour.
- **Connecting.** `AddBus` and `AddBusPublish` no longer connect or declare the exchanges, and no longer throw when the broker is down; the host starts and the bus connects in the background. Check `IBusConnectionStatus` where readiness matters.
- **Shutdown.** Stopping now drains running messages (`DrainTimeout`) instead of cutting them off.
- **Message headers.** Published messages carry the client's `x-dotnet-pub-seq-no` header when confirms are on.

What can break:

- **`RabbitMQ.Client` 7 arrives transitively.** One process loads one version of the client, so code in the same application that uses `RabbitMQ.Client` directly must move to the 7 API at the same time: `IModel` is `IChannel`, `CreateModel()` is `CreateChannelAsync()`, every operation is async (`QueueDeclareAsync`, `BasicPublishAsync`, `BasicAckAsync`), consumers use `ReceivedAsync`, and `BasicDeliverEventArgs.BasicProperties` is `IReadOnlyBasicProperties`. See the [client's migration guide](https://github.com/rabbitmq/rabbitmq-dotnet-client/blob/main/v7-MIGRATION.md).
- **`ConnectionFactory` is no longer registered in DI** by `AddBusConsume` / `AddBusListen`. Create your own if you resolved it.
- **`BusOptions.AddQueueOption`** gained an optional `concurrency` parameter at the end: source compatible, but code compiled against 10.x must be rebuilt.
- **`ConsumerDefinition.ConsumerObject`** is the client 7 `AsyncEventingBasicConsumer`.

---

## Contributing

1. Fork the repository
2. Create a feature branch
3. Make your changes with tests
4. Submit a pull request

## License

MIT — see [LICENSE](LICENSE)

## Support

- Issues: [github.com/simplify9/SW-Bus/issues](https://github.com/simplify9/SW-Bus/issues)
- Sample app: `SW.Bus.SampleWeb` project in this repository

