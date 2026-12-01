using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using SW.Bus.RabbitMqExtensions;

namespace SW.Bus;

internal sealed class SignalReceiverDefinition
{
    public Type ServiceType { get; init; }
    public Type MessageType { get; init; }
    public string TypeName { get; init; }

    /// <summary>Calls <c>Process(topic, message)</c> on a resolved receiver, without reflection per signal.</summary>
    public Func<object, string, object, Task> Invoke { get; init; }
}

/// <summary>The receivers found in the scanned assemblies, by the signal type name they handle.</summary>
internal sealed class SignalReceiverRegistry
{
    private static readonly MethodInfo InvokeTypedMethod =
        typeof(SignalReceiverRegistry).GetMethod(nameof(InvokeTyped), BindingFlags.NonPublic | BindingFlags.Static);

    public SignalReceiverRegistry(IEnumerable<Type> receiverTypes)
    {
        ByTypeName = receiverTypes
            .SelectMany(Describe)
            .GroupBy(d => d.TypeName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, SignalReceiverDefinition[]> ByTypeName { get; }

    /// <summary>Public, concrete classes implementing <see cref="IReceiveSignal{TMessage}"/>.</summary>
    public static IEnumerable<Type> Find(IEnumerable<Assembly> assemblies) => assemblies
        .SelectMany(a => a.GetExportedTypes())
        .Where(t => t.IsClass && !t.IsAbstract && !t.IsGenericTypeDefinition && typeof(IReceiveSignalBase).IsAssignableFrom(t))
        .Distinct();

    private static IEnumerable<SignalReceiverDefinition> Describe(Type receiverType) => receiverType.GetInterfaces()
        .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReceiveSignal<>))
        .Select(i =>
        {
            var messageType = i.GetGenericArguments()[0];
            return new SignalReceiverDefinition
            {
                ServiceType = receiverType,
                MessageType = messageType,
                TypeName = SignalNames.TypeName(messageType),
                Invoke = InvokeTypedMethod.MakeGenericMethod(messageType)
                    .CreateDelegate<Func<object, string, object, Task>>()
            };
        });

    private static Task InvokeTyped<TMessage>(object receiver, string topic, object message) where TMessage : class =>
        ((IReceiveSignal<TMessage>)receiver).Process(topic, (TMessage)message);
}
