using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RabbitMQ.Client;
using SW.PrimitiveTypes;
using Testcontainers.RabbitMq;

namespace SW.Bus.IntegrationTests;

public class SignedPlaced { public string Number { get; set; } = ""; }

public class SignedNotice { public string Number { get; set; } = ""; }

/// <summary>Singleton recording, as "number:user", what a host's consumer and listener received.</summary>
public class ReceivedUsers
{
    public ConcurrentQueue<string> Messages { get; } = new();

    internal void Add(string number, RequestContext context) =>
        Messages.Enqueue($"{number}:{context.User?.FindFirst("name")?.Value ?? "nobody"}");
}

public class SignedPlacedConsumer(RequestContext context, ReceivedUsers received) : IConsume<SignedPlaced>
{
    public Task Process(SignedPlaced message)
    {
        received.Add(message.Number, context);
        return Task.CompletedTask;
    }
}

public class SignedNoticeListener(RequestContext context, ReceivedUsers received) : IListen<SignedNotice>
{
    public Task Process(SignedNotice message)
    {
        received.Add(message.Number, context);
        return Task.CompletedTask;
    }
}

/// <summary>
/// BusOptions.AdditionalUserTokenKeys: hosts that sign with different keys read each other's messages, with
/// their user, when each accepts the other's key; a key nobody listed still dead-letters the message.
/// </summary>
[TestClass]
public class UserTokenKeyTests
{
    private const string OldKey = "old-key-0123456789-0123456789-0123456789";
    private const string NewKey = "new-key-0123456789-0123456789-0123456789";

    private static RabbitMqContainer _container = null!;

    [ClassInitialize]
    public static async Task ClassInitialize(TestContext _)
    {
        _container = Broker.Create();
        await _container.StartAsync();
    }

    [ClassCleanup]
    public static async Task ClassCleanup() => await _container.DisposeAsync();

    [TestMethod]
    public async Task During_a_key_change_messages_pass_both_ways_with_their_user()
    {
        var hosts = await Task.WhenAll(
            Start("notchanged", OldKey, NewKey),
            Start("changed", NewKey, OldKey),
            Start("finished", NewKey));
        await using var notChanged = hosts[0];
        await using var changed = hosts[1];
        await using var finished = hosts[2];

        await Publish(notChanged, new SignedPlaced { Number = "from-old" });
        await Publish(changed, new SignedPlaced { Number = "from-new" });

        foreach (var host in new[] { notChanged, changed })
        {
            Assert.IsTrue(await Broker.Eventually(() => Received(host).Length == 2), $"{host.Options.ApplicationName} is missing a message");
            CollectionAssert.AreEquivalent(new[] { "from-old:sam", "from-new:sam" }, Received(host));
        }

        // Accepts only the new key, so it also shows that a host with additional keys signs with its own. Bad
        // queues are bound by consumer and message name, not application, so one message here is one for all hosts.
        Assert.IsTrue(await Broker.Eventually(async () =>
            Received(finished).Length == 1 && (await Broker.Queue(_container, BadQueue(finished))).Messages == 1));
        CollectionAssert.AreEqual(new[] { "from-new:sam" }, Received(finished));
    }

    [TestMethod]
    public async Task A_message_signed_with_an_unknown_key_goes_to_the_bad_queue_at_once()
    {
        const string unknownKey = "unknown-key-0123456789-0123456789-0123456789";
        var hosts = await Task.WhenAll(
            Start("stranger", unknownKey),
            Start("strict", NewKey, OldKey),
            Start("anonymous", NewKey, OldKey, o => o.OnInvalidUserToken = InvalidUserTokenBehavior.ContinueAnonymous));
        await using var stranger = hosts[0];
        await using var strict = hosts[1];
        await using var anonymous = hosts[2];

        await Publish(stranger, new SignedPlaced { Number = "unknown" });

        // The default retry delay is 60 s: arriving here sooner means it was not retried.
        Assert.IsTrue(await Broker.Eventually(async () => (await Broker.Queue(_container, BadQueue(strict))).Messages == 1));
        Assert.AreEqual(0, Received(strict).Length);

        await using var conn = await new ConnectionFactory { Uri = new Uri(_container.GetConnectionString()) }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        var bad = await channel.BasicGetAsync(BadQueue(strict), autoAck: true);
        var error = Encoding.UTF8.GetString((byte[])bad!.BasicProperties.Headers!["exception1"]!);
        StringAssert.Contains(error, "could not be validated");
        foreach (var key in new[] { OldKey, NewKey })
            Assert.IsFalse(error.Contains(key), "a key must not be on the dead letter");

        Assert.IsTrue(await Broker.Eventually(() => Received(anonymous).Length == 1));
        CollectionAssert.AreEqual(new[] { "unknown:nobody" }, Received(anonymous), "OnInvalidUserToken still decides");
    }

    [TestMethod]
    public async Task Broadcast_listeners_accept_the_additional_keys_too()
    {
        // One application, so every host is a node the broadcast reaches.
        var hosts = await Task.WhenAll(
            Start("listening", OldKey, NewKey),
            Start("listening", NewKey, OldKey),
            Start("listening", NewKey));
        await using var notChanged = hosts[0];
        await using var changed = hosts[1];
        await using var finished = hosts[2];

        await Broadcast(notChanged, new SignedNotice { Number = "from-old" });
        await Broadcast(changed, new SignedNotice { Number = "from-new" });

        foreach (var host in new[] { notChanged, changed })
        {
            Assert.IsTrue(await Broker.Eventually(() => Received(host).Length == 2));
            CollectionAssert.AreEquivalent(new[] { "from-old:sam", "from-new:sam" }, Received(host));
        }

        Assert.IsTrue(await Broker.Eventually(async () => Received(finished).Length == 1 &&
            (await Broker.Queue(_container, finished.Options.NodeBadQueueName)).Messages == 1));
        CollectionAssert.AreEqual(new[] { "from-new:sam" }, Received(finished));
    }

    [TestMethod]
    public async Task During_an_audience_change_messages_pass_both_ways_with_their_user()
    {
        var hosts = await Task.WhenAll(
            Start("audaccepting", NewKey, configure: o => o.AdditionalUserTokenAudiences.Add("bus")),
            Start("audchanged", NewKey, configure: o => { o.UserTokenAudience = "bus"; o.AdditionalUserTokenAudiences.Add("audience"); }),
            Start("audleftbehind", NewKey));
        await using var accepting = hosts[0];
        await using var changed = hosts[1];
        await using var leftBehind = hosts[2];

        await Publish(accepting, new SignedPlaced { Number = "old-audience" });
        await Publish(changed, new SignedPlaced { Number = "bus-audience" });

        foreach (var host in new[] { accepting, changed })
        {
            Assert.IsTrue(await Broker.Eventually(() => Received(host).Length == 2), $"{host.Options.ApplicationName} is missing a message");
            CollectionAssert.AreEquivalent(new[] { "old-audience:sam", "bus-audience:sam" }, Received(host));
        }

        // Never told about the bus's audience: the reason every service accepts it before any writes it.
        Assert.IsTrue(await Broker.Eventually(async () =>
            Received(leftBehind).Length == 1 && (await Broker.Queue(_container, BadQueue(leftBehind))).Messages == 1));
        CollectionAssert.AreEqual(new[] { "old-audience:sam" }, Received(leftBehind));
    }

    [TestMethod]
    public async Task With_publishing_the_user_turned_off_a_message_carries_none()
    {
        var hosts = await Task.WhenAll(
            Start("silent", NewKey, configure: o => o.PublishUserToken = false),
            Start("hearing", NewKey));
        await using var silent = hosts[0];
        await using var hearing = hosts[1];

        await Publish(silent, new SignedPlaced { Number = "no-user" });

        foreach (var host in new[] { silent, hearing })
        {
            Assert.IsTrue(await Broker.Eventually(() => Received(host).Length == 1));
            CollectionAssert.AreEqual(new[] { "no-user:nobody" }, Received(host));
        }
    }

    private static Task<BusHarness> Start(string application, string key, string? additionalKey = null,
        Action<BusOptions>? configure = null) =>
        BusHarness.StartAsync(_container.GetConnectionString(), o =>
        {
            o.ApplicationName = application;
            o.Token.Key = key;
            o.Token.Issuer = "issuer";
            o.Token.Audience = "audience";
            if (additionalKey != null) o.AdditionalUserTokenKeys.Add(additionalKey);
            configure?.Invoke(o);
        });

    private static string[] Received(BusHarness host) =>
        host.Services.GetRequiredService<ReceivedUsers>().Messages.ToArray();

    private static string BadQueue(BusHarness host) =>
        $"{host.Options.ProcessExchange}.{host.Options.ApplicationName}.{nameof(SignedPlacedConsumer)}.{nameof(SignedPlaced)}.bad".ToLower();

    private static async Task Publish(BusHarness host, SignedPlaced message)
    {
        await using var scope = host.Services.CreateAsyncScope();
        SignIn(scope.ServiceProvider);
        await scope.ServiceProvider.GetRequiredService<IPublish>().Publish(message);
    }

    private static async Task Broadcast(BusHarness host, SignedNotice message)
    {
        await using var scope = host.Services.CreateAsyncScope();
        SignIn(scope.ServiceProvider);
        await scope.ServiceProvider.GetRequiredService<IBroadcast>().Broadcast(message);
    }

    private static void SignIn(IServiceProvider services) =>
        services.GetRequiredService<RequestContext>()
            .Set(new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", "sam")], "test")));
}
