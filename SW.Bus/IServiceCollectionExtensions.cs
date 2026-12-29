using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using SW.HttpExtensions;
using SW.PrimitiveTypes;
using SW.Bus.RabbitMqExtensions;
using System;
using System.Linq;
using System.Reflection;

namespace SW.Bus
{
    public static class IServiceCollectionExtensions
    {
        /// <summary>
        /// Configures the message bus infrastructure including exchanges, consumer reader, and HTTP client for RabbitMQ management API.
        /// This method declares all required exchanges and sets up the consumer discovery and statistics reader.
        /// </summary>
        /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
        /// <param name="configure">Optional action to configure <see cref="BusOptions"/>.</param>
        /// <param name="environmentName">Optional environment name. If not provided, uses the current environment from <see cref="IHostEnvironment"/>.</param>
        /// <returns>The <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="BusException">Thrown when the RabbitMQ connection string is not configured, or a bus setting is not valid.</exception>
        public static IServiceCollection AddBus(this IServiceCollection services, Action<BusOptions> configure = null,
            string environmentName = null)
        {
            var serviceProvider = services.BuildServiceProvider();
            var configuration = serviceProvider.GetRequiredService<IConfiguration>();
            var envName = string.IsNullOrEmpty(environmentName)
                ? serviceProvider.GetRequiredService<IHostEnvironment>().EnvironmentName
                : environmentName;


            var busOptions = new BusOptions(envName);

            // from configuration (e.g. env var Bus__OnInvalidUserToken); the configure callback below overrides it
            var onInvalidUserToken = configuration["Bus:OnInvalidUserToken"];
            if (!string.IsNullOrWhiteSpace(onInvalidUserToken))
            {
                if (!Enum.TryParse(onInvalidUserToken.Trim(), true, out InvalidUserTokenBehavior behavior) ||
                    !Enum.IsDefined(behavior))
                    throw new BusException(
                        $"'Bus:OnInvalidUserToken' value '{onInvalidUserToken}' is not valid. " +
                        $"Use one of: {string.Join(", ", Enum.GetNames<InvalidUserTokenBehavior>())}.");
                busOptions.OnInvalidUserToken = behavior;
            }

            UserTokens.AddConfiguredKeys(busOptions, configuration);
            UserTokens.AddConfiguredScope(busOptions, configuration);

            configure?.Invoke(busOptions);

            services.AddSingleton(busOptions);

            var rabbitUrl = serviceProvider.GetRequiredService<IConfiguration>().GetConnectionString("RabbitMQ");

            if (!busOptions.Token.IsValid)
                configuration.GetSection(JwtTokenParameters.ConfigurationSection).Bind(busOptions.Token);

            UserTokens.ValidateAdditionalKeys(busOptions);
            UserTokens.ValidateScope(busOptions);

            if (string.IsNullOrEmpty(rabbitUrl))
            {
                throw new BusException("Connection string named 'RabbitMQ' is required.");
            }

            busOptions.ConnectionString = rabbitUrl;

            // Parsed only, for the management API defaults below; the bus connects in BusConnection.
            var factory = new ConnectionFactory { Uri = new Uri(rabbitUrl) };

            if (string.IsNullOrEmpty(busOptions.ManagementUrl))
            {
                busOptions.ManagementUrl = $"http://{factory.HostName}:15672";
            }
            if (string.IsNullOrEmpty(busOptions.ManagementUsername))
            {
                busOptions.ManagementUsername = factory.UserName;
            }
            if (string.IsNullOrEmpty(busOptions.ManagementPassword))
            {
                busOptions.ManagementPassword = factory.Password;
            }
            if (string.IsNullOrEmpty(busOptions.VirtualHost))
            {
                busOptions.VirtualHost = factory.VirtualHost;
            }

            services.AddSingleton<IConsumerReader, ConsumerReader>();
            services.AddSingleton<ConsumerDiscovery>();
            services.AddMemoryCache();
            services.AddSingleton<BusMetrics>();
            services.AddSingleton<OperationalEventBuffer>();
            services.AddSingleton<IOperationalEventPublisher, OperationalEventChannelPublisher>();
            services.AddHostedService<OperationalEventDispatcher>();

            // Dashboard data layer — in-memory event ring buffer is registered as both
            // IOperationalEventBatchSink (receives from dispatcher) and IOperationalEventStore
            // (queried by the dashboard). Additional sinks (Elasticsearch, ClickHouse, etc.)
            // can be added by the caller via AddSingleton<IOperationalEventBatchSink, MySink>().
            services.AddSingleton<InMemoryOperationalEventStore>();
            services.AddSingleton<IOperationalEventStore>(sp =>
                sp.GetRequiredService<InMemoryOperationalEventStore>());
            services.AddSingleton<IOperationalEventBatchSink>(sp =>
                sp.GetRequiredService<InMemoryOperationalEventStore>());
            services.TryAddSingleton<IAlertEvaluator, AlertEvaluator>();
            services.TryAddSingleton<IBusDashboardDataService, BusDashboardDataService>();

            // The connections open, and the exchanges are declared, when the host starts, not here, so a
            // host whose broker is down still builds and starts. Registered before the consumer service so
            // it stops after it: hosted services stop in reverse order, and draining consumers may publish.
            services.AddSingleton(new BusConnectionNames
            {
                Publisher = $"{Assembly.GetCallingAssembly().GetName().Name} Publisher",
                // Named after the application, like the publisher, so the broker's connection list tells
                // services apart; every service's consumer connection used to be "SW.Bus Consumer".
                Consumer = $"{Assembly.GetCallingAssembly().GetName().Name} Consumer"
            });
            services.AddSingleton<BusConnection>();
            services.AddSingleton<IBusConnectionStatus>(sp => sp.GetRequiredService<BusConnection>());
            services.AddHostedService(sp => sp.GetRequiredService<BusConnection>());

            services.AddHttpClient<IConsumerReader, ConsumerReader>((sp, client) =>
            {
                var options = sp.GetRequiredService<BusOptions>();
    
                // Set the BaseAddress here so it's ready for the ManagementClient
                client.BaseAddress = new Uri(options.ManagementUrl);
            });
            
            services.AddHttpClient<IErrorQueueReader, ErrorQueueReader>((sp, client) =>
            {
                var options = sp.GetRequiredService<BusOptions>();
    
                // Set the BaseAddress here so it's ready for the ManagementClient
                client.BaseAddress = new Uri(options.ManagementUrl);
            });

            
            return services;
        }

        /// <summary>
        /// Registers publishing services for sending messages to the message bus.
        /// Configures the publisher for both direct messaging (<see cref="IPublish"/>) and broadcasting (<see cref="IBroadcast"/>).
        /// </summary>
        /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
        /// <returns>The <see cref="IServiceCollection"/> for chaining.</returns>
        /// <remarks>
        /// Each DI scope publishes on its own channel, opened on the scope's first publish and closed with
        /// the scope. With <see cref="BusOptions.PublisherConfirms"/> on, a publish completes when the
        /// broker has the message and throws when it does not.
        /// </remarks>
        public static IServiceCollection AddBusPublish(this IServiceCollection services)
        {
            var sp = services.BuildServiceProvider();
            var busOptions = sp.GetRequiredService<BusOptions>();
            var names = sp.GetRequiredService<BusConnectionNames>();
            names.Publisher = $"{Assembly.GetCallingAssembly().GetName().Name} Publisher";

            return services.AddScoped(serviceProvider => new BasicPublisher(
                serviceProvider.GetRequiredService<BusConnection>(),
                serviceProvider.GetRequiredService<BusOptions>(),
                serviceProvider.GetRequiredService<RequestContext>(),
                serviceProvider.GetRequiredService<IOperationalEventPublisher>(),
                serviceProvider.GetRequiredService<BusMetrics>()))
            .AddScoped(serviceProvider => new Publisher(
                serviceProvider.GetRequiredService<BasicPublisher>(),
                busOptions.ProcessExchange))
            .AddScoped<IPublish>(serviceProvider => serviceProvider.GetRequiredService<Publisher>())
            .AddScoped<IPublishWithValues>(serviceProvider => serviceProvider.GetRequiredService<Publisher>())
            .AddScoped<IBroadcast, Broadcaster>(serviceProvider => new Broadcaster(
                serviceProvider.GetRequiredService<BasicPublisher>(),
                busOptions.NodeExchange, busOptions.NodeRoutingKey));

        }

        /// <summary>
        /// Registers a mock publisher for testing purposes.
        /// The mock publisher does not send messages to RabbitMQ.
        /// </summary>
        /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
        /// <returns>The <see cref="IServiceCollection"/> for chaining.</returns>
        public static IServiceCollection AddBusPublishMock(this IServiceCollection services)
        {
            services.AddScoped<MockPublisher>();
            services.AddScoped<IPublish>(serviceProvider => serviceProvider.GetRequiredService<MockPublisher>());
            services.AddScoped<IPublishWithValues>(serviceProvider => serviceProvider.GetRequiredService<MockPublisher>());
            return services;
        }

        /// <summary>
        /// Registers consumers and listeners for processing messages from the message bus.
        /// Scans the specified assemblies for types implementing <see cref="IConsume"/>, <see cref="IConsumeExtended"/>, 
        /// <see cref="IConsume{T}"/>, and <see cref="IListen{T}"/> interfaces and registers them with scoped lifetime.
        /// </summary>
        /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
        /// <param name="assemblies">The assemblies to scan for consumers and listeners. If not provided, scans the calling assembly.</param>
        /// <returns>The <see cref="IServiceCollection"/> for chaining.</returns>
        public static IServiceCollection AddBusConsume(this IServiceCollection services, params Assembly[] assemblies)
        {
            if (assemblies.Length == 0) assemblies = new[] { Assembly.GetCallingAssembly() };

            return services.Scan(scan => scan
                .FromAssemblies(assemblies)
                .AddClasses(classes => classes.AssignableTo<IConsume>())
                .As<IConsume>().AsSelf().WithScopedLifetime())
            .Scan(scan => scan
                .FromAssemblies(assemblies)
                .AddClasses(classes => classes.AssignableTo<IConsumeExtended>())
                .As<IConsumeExtended>().AsSelf().WithScopedLifetime())
            .Scan(scan => scan
                .FromAssemblies(assemblies)
                .AddClasses(classes => classes.AssignableTo(typeof(IConsume<>)))
                .AsImplementedInterfaces().AsSelf().WithScopedLifetime())
            .RegisterListeners(assemblies)
            .AddConsumerService();
        }

        /// <summary>
        /// Registers listeners only for processing broadcast messages from the message bus.
        /// Scans the specified assemblies for types implementing <see cref="IListen{T}"/> interface and registers them with scoped lifetime.
        /// </summary>
        /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
        /// <param name="assemblies">The assemblies to scan for listeners. If not provided, scans the calling assembly.</param>
        /// <returns>The <see cref="IServiceCollection"/> for chaining.</returns>
        public static IServiceCollection AddBusListen(this IServiceCollection services, params Assembly[] assemblies)
        {
            if (assemblies.Length == 0) assemblies = new[] { Assembly.GetCallingAssembly() };
            
            return services.Scan(scan => scan
                .FromAssemblies(assemblies)
                .AddClasses(classes => classes.AssignableTo(typeof(IListen<>)))
                .AsImplementedInterfaces().AsSelf().WithScopedLifetime())
            .AddConsumerService();
        }


        private static IServiceCollection AddConsumerService(this IServiceCollection services)
        {
            services.AddHostedService<ConsumersService>();
            services.AddSingleton<ConsumerRunner>();
            return services;
        }

        private static IServiceCollection RegisterListeners(this IServiceCollection services, Assembly[] assemblies) =>
            services.Scan(scan => scan
                .FromAssemblies(assemblies)
                .AddClasses(classes => classes.AssignableTo(typeof(IListen<>)))
                .AsImplementedInterfaces().AsSelf().WithScopedLifetime());
    }
}