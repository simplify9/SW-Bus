using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SW.Bus.RabbitMqExtensions;
using Testcontainers.RabbitMq;

namespace SW.Bus.IntegrationTests;

public sealed class ShipmentSignal
{
    public string Id { get; set; } = "";
    public bool Fail { get; set; }
    public int DelayMs { get; set; }
}

/// <summary>A signal type with no receiver anywhere.</summary>
public sealed class OrphanSignal
{
    public string Note { get; set; } = "";
}

/// <summary>What one node's receivers saw.</summary>
public sealed class SignalInbox
{
    public ConcurrentQueue<(string Topic, string Id)> Received { get; } = new();
    public int Missed;
    public int Running;
    public int MaxRunning;

    public string[] Ids => Received.Select(r => r.Id).ToArray();
}

public class ShipmentSignalReceiver(SignalInbox inbox) : IReceiveSignal<ShipmentSignal>
{
    public async Task Process(string topic, ShipmentSignal message)
    {
        var running = Interlocked.Increment(ref inbox.Running);
        int max;
        while (running > (max = Volatile.Read(ref inbox.MaxRunning)) &&
               Interlocked.CompareExchange(ref inbox.MaxRunning, running, max) != max)
        {
        }

        try
        {
            if (message.DelayMs > 0) await Task.Delay(message.DelayMs);
            if (message.Fail) throw new InvalidOperationException("This receiver fails on purpose.");
            inbox.Received.Enqueue((topic, message.Id));
        }
        finally
        {
            Interlocked.Decrement(ref inbox.Running);
        }
    }
}

/// <summary>
/// Signals against a real broker: fan-out to every node, topic patterns, the node queue's limits, receivers
/// that fail, and a sender that never waits on a stopped or blocking broker.
/// </summary>
[TestClass]
public class SignalTests
{
    private static RabbitMqContainer _container = null!;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        _container = Broker.Create();
        await _container.StartAsync();
    }

    [ClassCleanup]
    public static async Task ClassCleanup() => await _container.DisposeAsync();

    [TestCleanup]
    public async Task TestCleanup()
    {
        await Broker.StartApp(_container);
        await Broker.UnblockPublishers(_container);
    }

    private static async Task<BusHarness> Node(string[]? patterns = null, Action<SignalReceiverOptions>? receive = null,
        bool receives = true, Action<SignalOptions>? send = null)
    {
        var harness = await BusHarness.StartAsync(_container.GetConnectionString(), configureServices: s =>
        {
            s.AddSingleton<SignalInbox>();
            s.AddBusSignals(send);
            if (receives)
                s.AddBusSignalReceivers(o =>
                {
                    foreach (var pattern in patterns ?? ["rt.#"]) o.Subscribe(pattern);
                    o.OnSignalsMissed = (sp, _) =>
                    {
                        Interlocked.Increment(ref sp.GetRequiredService<SignalInbox>().Missed);
                        return Task.CompletedTask;
                    };
                    receive?.Invoke(o);
                }, typeof(SignalTests).Assembly);
        }, waitForTopology: false);

        // A node drops what it sends before its bus is connected, by design.
        Assert.IsTrue(await Broker.Eventually(() => harness.Services.GetRequiredService<IBusConnectionStatus>().IsConnected),
            "The node never connected.");
        if (receives)
            Assert.IsTrue(await Broker.Eventually(async () =>
                await Broker.ManagementConsumers(_container, QueueOf(harness)) == 1), "The node's signal queue got no consumer.");
        return harness;
    }

    private static string QueueOf(BusHarness node) => $"{node.Options.SignalExchange}.itest:{node.Options.NodeId}";

    private static SignalInbox Inbox(BusHarness node) => node.Services.GetRequiredService<SignalInbox>();

    private static ISignal Signal(BusHarness node) => node.Services.GetRequiredService<ISignal>();

    private static async Task SendAll(BusHarness node, string topic, params ShipmentSignal[] signals)
    {
        foreach (var s in signals)
            Assert.IsTrue(await Signal(node).Send(topic, s), $"Signal {s.Id} was dropped.");
    }

    [TestMethod]
    public async Task Every_subscribed_node_gets_each_signal_once()
    {
        await using var a = await Node();
        await using var b = await Node();
        await using var sender = await Node(receives: false);

        var ids = Enumerable.Range(0, 20).Select(i => i.ToString()).ToArray();
        await SendAll(sender, "rt.shipments.changed", ids.Select(i => new ShipmentSignal { Id = i }).ToArray());

        Assert.IsTrue(await Broker.Eventually(() => Inbox(a).Received.Count >= 20 && Inbox(b).Received.Count >= 20),
            $"a got {Inbox(a).Received.Count}, b got {Inbox(b).Received.Count} of 20.");
        await Task.Delay(1000);
        CollectionAssert.AreEquivalent(ids, Inbox(a).Ids, "Node a missed or repeated a signal.");
        CollectionAssert.AreEquivalent(ids, Inbox(b).Ids, "Node b missed or repeated a signal.");
        Assert.IsTrue(Inbox(a).Received.All(r => r.Topic == "rt.shipments.changed"), "The receiver got the wrong topic.");
    }

    [TestMethod]
    public async Task Patterns_choose_the_topics_a_node_receives()
    {
        await using var node = await Node(["rt.shipments.*", "audit.#"]);

        await SendAll(node, "rt.shipments.changed", new ShipmentSignal { Id = "one word" });
        await SendAll(node, "rt.shipments.changed.42", new ShipmentSignal { Id = "two words" });
        await SendAll(node, "rt.stock.changed", new ShipmentSignal { Id = "other branch" });
        await SendAll(node, "audit.a.b.c", new ShipmentSignal { Id = "hash" });

        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Received.Count >= 2));
        await Task.Delay(1500);
        CollectionAssert.AreEquivalent(new[] { "one word", "hash" }, Inbox(node).Ids);
    }

    [TestMethod]
    public async Task A_failing_receiver_or_an_unknown_type_loses_only_that_signal()
    {
        await using var node = await Node();

        await SendAll(node, "rt.x", new ShipmentSignal { Id = "fails", Fail = true });
        Assert.IsTrue(await Signal(node).Send("rt.x", new OrphanSignal { Note = "nobody receives this type" }));
        await SendAll(node, "rt.x", new ShipmentSignal { Id = "after" });

        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Ids.Contains("after")), "The feed stopped after a failure.");
        CollectionAssert.AreEqual(new[] { "after" }, Inbox(node).Ids);
    }

    [TestMethod]
    public async Task The_node_queue_is_exclusive_and_bounded()
    {
        await using var node = await Node(receive: o =>
        {
            o.MessageTtl = TimeSpan.FromSeconds(7);
            o.MaxQueueLength = 123;
        });

        var queue = await Broker.ManagementQueue(_container, QueueOf(node));
        Assert.IsNotNull(queue, "The node queue doesn't exist.");
        var q = queue.Value;
        Assert.IsFalse(q.GetProperty("durable").GetBoolean(), "durable");
        Assert.IsTrue(q.GetProperty("exclusive").GetBoolean(), "exclusive");
        Assert.IsTrue(q.GetProperty("auto_delete").GetBoolean(), "auto_delete");
        var args = q.GetProperty("arguments");
        Assert.AreEqual(7000, args.GetProperty("x-message-ttl").GetInt32());
        Assert.AreEqual(123, args.GetProperty("x-max-length").GetInt32());
        Assert.AreEqual("drop-head", args.GetProperty("x-overflow").GetString());
    }

    [TestMethod]
    public async Task A_full_node_queue_drops_the_oldest_signals()
    {
        await using var node = await Node(receive: o =>
        {
            o.Concurrency = 1;
            o.Prefetch = 1;
            o.MaxQueueLength = 3;
        });

        // The first holds the only slot for 3 s while 10 more arrive; the queue keeps the newest 3.
        await SendAll(node, "rt.x", new ShipmentSignal { Id = "busy", DelayMs = 3000 });
        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Running == 1, 10));
        await SendAll(node, "rt.x", Enumerable.Range(1, 10).Select(i => new ShipmentSignal { Id = i.ToString() }).ToArray());

        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Received.Count >= 4, 15));
        await Task.Delay(1000);
        CollectionAssert.AreEqual(new[] { "busy", "8", "9", "10" }, Inbox(node).Ids);
    }

    [TestMethod]
    public async Task Signals_that_wait_longer_than_the_ttl_expire()
    {
        await using var node = await Node(receive: o =>
        {
            o.Concurrency = 1;
            o.Prefetch = 1;
            o.MessageTtl = TimeSpan.FromSeconds(1);
        });

        await SendAll(node, "rt.x", new ShipmentSignal { Id = "busy", DelayMs = 3000 });
        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Running == 1, 10));
        await SendAll(node, "rt.x", new ShipmentSignal { Id = "stale" });
        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Received.Count >= 1, 10));
        await SendAll(node, "rt.x", new ShipmentSignal { Id = "fresh" });

        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Ids.Contains("fresh"), 10));
        CollectionAssert.AreEqual(new[] { "busy", "fresh" }, Inbox(node).Ids, "A signal older than the TTL was delivered.");
    }

    [TestMethod]
    public async Task Receivers_run_in_parallel_up_to_the_concurrency()
    {
        await using var node = await Node(receive: o => o.Concurrency = 4);

        await SendAll(node, "rt.x", Enumerable.Range(0, 8).Select(i => new ShipmentSignal { Id = $"{i}", DelayMs = 500 }).ToArray());

        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Received.Count == 8, 15));
        Assert.AreEqual(4, Inbox(node).MaxRunning, "Signals didn't run 4 at a time.");
    }

    [TestMethod]
    public async Task Bad_topics_and_oversized_signals_throw()
    {
        await using var node = await Node(receives: false, send: o => o.MaxMessageBytes = 100);
        var signal = Signal(node);

        await Assert.ThrowsExceptionAsync<ArgumentException>(async () => await signal.Send("", new ShipmentSignal()));
        await Assert.ThrowsExceptionAsync<ArgumentException>(async () => await signal.Send("rt.*", new ShipmentSignal()));
        await Assert.ThrowsExceptionAsync<ArgumentException>(async () => await signal.Send("rt.#", new ShipmentSignal()));
        await Assert.ThrowsExceptionAsync<ArgumentException>(async () => await signal.Send(new string('a', 256), new ShipmentSignal()));
        await Assert.ThrowsExceptionAsync<ArgumentException>(async () =>
            await signal.Send("rt.x", new ShipmentSignal { Id = new string('x', 200) }));
    }

    [TestMethod]
    public async Task A_blocking_broker_makes_sends_drop_at_once_and_they_resume_when_it_stops()
    {
        await using var node = await Node(send: o => o.SendTimeout = TimeSpan.FromSeconds(2));
        await SendAll(node, "rt.x", new ShipmentSignal { Id = "before" });
        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Ids.Contains("before")));

        await Broker.BlockPublishers(_container);
        var dropped = false;
        var slowest = TimeSpan.Zero;
        var until = Stopwatch.StartNew();
        while (!dropped && until.Elapsed < TimeSpan.FromSeconds(20))
        {
            var sw = Stopwatch.StartNew();
            dropped = !await Signal(node).Send("rt.x", new ShipmentSignal { Id = "during" });
            if (sw.Elapsed > slowest) slowest = sw.Elapsed;
            await Task.Delay(250);
        }

        Assert.IsTrue(dropped, "No send was dropped while the broker blocked publishers.");
        Assert.IsTrue(slowest < TimeSpan.FromSeconds(3), $"A send took {slowest.TotalSeconds:0.0} s against a blocking broker.");
        var sw2 = Stopwatch.StartNew();
        Assert.IsFalse(await Signal(node).Send("rt.x", new ShipmentSignal { Id = "during" }), "A send went through while blocked.");
        Assert.IsTrue(sw2.Elapsed < TimeSpan.FromMilliseconds(100), $"A send to a blocked connection took {sw2.ElapsedMilliseconds} ms instead of dropping at once.");

        await Broker.UnblockPublishers(_container);
        Assert.IsTrue(await Broker.Eventually(async () => await Signal(node).Send("rt.x", new ShipmentSignal { Id = "after" }), 30),
            "Sends never resumed after the broker stopped blocking.");
        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Ids.Contains("after"), 30), "A signal sent after the block never arrived.");
    }

    [TestMethod]
    public async Task A_stopped_broker_makes_sends_drop_quickly_and_receivers_come_back_with_it()
    {
        await using var node = await Node(send: o => o.SendTimeout = TimeSpan.FromSeconds(2));
        await SendAll(node, "rt.x", new ShipmentSignal { Id = "before" });
        Assert.IsTrue(await Broker.Eventually(() => Inbox(node).Ids.Contains("before")));

        await Broker.StopApp(_container);
        for (var i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            Assert.IsFalse(await Signal(node).Send("rt.x", new ShipmentSignal { Id = "lost" }), "A send to a stopped broker succeeded.");
            Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(3), $"A send to a stopped broker took {sw.Elapsed.TotalSeconds:0.0} s.");
        }

        await Broker.StartApp(_container);
        Assert.IsTrue(await Broker.Eventually(async () =>
            await Signal(node).Send("rt.x", new ShipmentSignal { Id = "after" }) && Inbox(node).Ids.Contains("after"), 60),
            "Signals never flowed again after the broker came back.");
        Assert.IsTrue(Inbox(node).Missed >= 1, "OnSignalsMissed wasn't called after the connection recovered.");
        Assert.IsFalse(Inbox(node).Ids.Contains("lost"), "A signal sent to a stopped broker arrived.");
        // The management API's statistics lag a few seconds: wait for them, then check no second consumer appears.
        Assert.IsTrue(await Broker.Eventually(async () => await Broker.ManagementConsumers(_container, QueueOf(node)) == 1),
            "The node queue has no consumer after recovery.");
        await Task.Delay(TimeSpan.FromSeconds(6));
        Assert.AreEqual(1, await Broker.ManagementConsumers(_container, QueueOf(node)), "The node queue should have exactly one consumer after recovery.");
    }

    [TestMethod]
    public async Task A_stopped_node_leaves_no_queue_behind()
    {
        var node = await Node();
        var queue = QueueOf(node);
        Assert.IsNotNull(await Broker.ManagementQueue(_container, queue));

        await node.DisposeAsync();

        Assert.IsTrue(await Broker.Eventually(async () => await Broker.ManagementQueue(_container, queue) == null),
            "The node queue outlived its node.");
    }
}
