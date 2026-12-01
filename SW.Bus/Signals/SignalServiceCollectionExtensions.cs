using System;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SW.Bus.RabbitMqExtensions;

namespace SW.Bus;

/// <summary>Registers signals: <see cref="ISignal"/> to send them and <see cref="IReceiveSignal{TMessage}"/> to receive them.</summary>
public static class SignalServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ISignal"/> (a singleton). Needs <c>AddBus</c>; the order of the calls doesn't matter.
    /// </summary>
    /// <remarks>
    /// Signals go out on a channel of the bus's publisher connection, so they add no connection to the broker.
    /// Calling this again replaces the options.
    /// </remarks>
    public static IServiceCollection AddBusSignals(this IServiceCollection services, Action<SignalOptions> configure = null)
    {
        var options = new SignalOptions();
        configure?.Invoke(options);
        options.Validate();

        services.RemoveAll<SignalOptions>();
        services.AddSingleton(options);
        services.TryAddSingleton<SignalSender>();
        services.TryAddSingleton<ISignal>(sp => sp.GetRequiredService<SignalSender>());
        return services;
    }

    /// <summary>
    /// Gives this node a queue on the signal exchange, bound to the patterns subscribed in
    /// <paramref name="configure"/>, and runs the <see cref="IReceiveSignal{TMessage}"/> classes found in
    /// <paramref name="assemblies"/> (the calling assembly when none are given) for what arrives.
    /// </summary>
    /// <remarks>
    /// Like <c>AddBusConsume</c>, gate this behind a setting for local runs: a local process with a shared
    /// environment name would otherwise receive that environment's signals. Call it once.
    /// </remarks>
    public static IServiceCollection AddBusSignalReceivers(this IServiceCollection services,
        Action<SignalReceiverOptions> configure, params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(d => d.ServiceType == typeof(SignalReceiverOptions)))
            throw new BusException($"{nameof(AddBusSignalReceivers)} was already called.");

        var options = new SignalReceiverOptions();
        configure(options);
        options.Validate();

        if (assemblies.Length == 0) assemblies = [Assembly.GetCallingAssembly()];
        var receiverTypes = SignalReceiverRegistry.Find(assemblies).ToArray();
        foreach (var type in receiverTypes)
            services.TryAddScoped(type);

        services.AddSingleton(options);
        services.AddSingleton(new SignalReceiverRegistry(receiverTypes));
        services.AddSingleton<SignalReceiverService>();
        services.AddHostedService(sp => sp.GetRequiredService<SignalReceiverService>());
        return services;
    }
}
