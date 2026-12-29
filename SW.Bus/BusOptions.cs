using SW.HttpExtensions;
using System;
using System.Collections.Generic;
using SW.Bus.RabbitMqExtensions;

namespace SW.Bus
{
    /// <summary>
    /// Provides configuration options for the message bus including queue settings, retry policies, and RabbitMQ connection parameters.
    /// </summary>
    public class BusOptions
    {
        private const string NodeMessageName = "__broadcast";
        internal const string SourceNodeIdHeaderName = "source-node-id";

        /// <summary>
        /// The header carrying the published type's contract, "key@major", when the type declares one with
        /// SW.PrimitiveTypes.ContractAttribute (PrimitiveTypes 10.0.2 and later). Absent otherwise.
        /// </summary>
        public const string ContractHeaderName = "contract";
        const string versionPrefix = "v3.";
        private readonly string environment;
        
        /// <summary>
        /// Initializes a new instance of the <see cref="BusOptions"/> class.
        /// Sets default values for queue prefetch, retry policies, and creates unique node identifiers.
        /// </summary>
        /// <param name="environment">The deployment environment name (e.g., "dev", "staging", "production"). Used to create isolated exchanges.</param>
        public BusOptions(string environment)
        {
            Options = new Dictionary<string, QueueOptions>(StringComparer.OrdinalIgnoreCase);
            DefaultQueuePrefetch = 4;
            DefaultRetryCount = 5;
            DefaultRetryAfter = 60;
            ListenRetryCount = 5;
            ListenRetryAfter = 60;
            HeartBeatTimeOut = 0;
            Token = new JwtTokenParameters();
            this.environment = environment;
            ProcessExchange = $"{versionPrefix}{environment}".ToLower();
            DeadLetterExchange = $"{versionPrefix}{environment}.deadletter".ToLower();
            NodeId = Guid.NewGuid().ToString("N");
        }
        
        private int monitoringCacheSeconds = 5;

        /// <summary>
        /// Gets or sets a value indicating whether operational lifecycle events are emitted.
        /// Default: true.
        /// </summary>
        public bool OperationalEventsEnabled { get; set; } = true;

        /// <summary>
        /// Gets or sets the in-memory channel capacity used to buffer operational events before flushing.
        /// Default: 8192.
        /// </summary>
        public int OperationalEventsBufferCapacity { get; set; } = 8192;

        /// <summary>
        /// Gets or sets the maximum number of operational events per flush batch.
        /// Default: 256.
        /// </summary>
        public int OperationalEventsBatchSize { get; set; } = 256;

        /// <summary>
        /// Gets or sets the flush interval (milliseconds) for operational event batches.
        /// Default: 1000 milliseconds.
        /// </summary>
        public int OperationalEventsFlushIntervalMs { get; set; } = 1000;

        /// <summary>
        /// Gets or sets whether to drop oldest events when the operational event buffer is full.
        /// When false, new events are dropped.
        /// Default: true.
        /// </summary>
        public bool OperationalEventsDropOldest { get; set; } = true;

        /// <summary>
        /// Gets or sets the schema version added to emitted operational events.
        /// Increment when adding a breaking contract change.
        /// Default: 1.0.
        /// </summary>
        public string OperationalEventsSchemaVersion { get; set; } = "1.0";

        /// <summary>
        /// Gets or sets the queue depth threshold that triggers <c>QueueBackpressureDetected</c> events.
        /// Set to 0 to disable queue backpressure checks.
        /// Default: 5000.
        /// </summary>
        public long QueueBackpressureThreshold { get; set; } = 5000;

        /// <summary>
        /// Gets or sets the capacity of the in-memory operational event ring buffer.
        /// When the buffer is full, oldest events are overwritten.
        /// Default: 10000. Minimum enforced value: 1000.
        /// </summary>
        public int OperationalEventsStoreCapacity { get; set; } = 10000;

        /// <summary>
        /// Gets or sets the retry-queue backlog count that triggers a <c>Warning</c> alert.
        /// Default: 10.
        /// </summary>
        public int AlertRetryWarningThreshold { get; set; } = 10;

        /// <summary>
        /// Gets or sets the retry-queue backlog count that escalates an alert to <c>Critical</c>.
        /// Default: 100.
        /// </summary>
        public int AlertRetryCriticalThreshold { get; set; } = 100;

        /// <summary>
        /// Gets or sets the dead-letter backlog count that escalates an alert to <c>Critical</c>.
        /// Any dead-letter count greater than zero triggers a <c>Warning</c> automatically.
        /// Default: 100.
        /// </summary>
        public int AlertDeadLetterCriticalThreshold { get; set; } = 100;
        
        /// <summary>
        /// Gets or sets the cache duration in seconds for RabbitMQ management API monitoring data.
        /// Used by <see cref="ConsumerReader"/> to cache queue statistics and reduce load on RabbitMQ.
        /// Valid range: 3-60 seconds. Values outside this range are automatically clamped for safety.
        /// Default: 5 seconds.
        /// </summary>
        /// <remarks>
        /// Lower values (3-5 seconds) provide fresher data but increase API calls to RabbitMQ.
        /// Higher values (30-60 seconds) reduce API load but may show stale statistics.
        /// </remarks>
        /// <example>
        /// <code>
        /// services.AddBus(options => 
        /// {
        ///     options.MonitoringCacheSeconds = 10; // Cache for 10 seconds
        /// });
        /// </code>
        /// </example>
        public int MonitoringCacheSeconds 
        { 
            get => monitoringCacheSeconds;
            // Clamp the value between 3 and 60 seconds for safety
            set => monitoringCacheSeconds = Math.Clamp(value, 3, 60); 
        }
        
        /// <summary>
        /// Gets or sets the heartbeat timeout in seconds for RabbitMQ connections.
        /// Used to detect network or broker failures. Set to 0 to disable heartbeats.
        /// Default: 0 (disabled).
        /// </summary>
        /// <remarks>
        /// When set to a positive value, the client and server will exchange heartbeat frames
        /// to ensure the connection is alive. Recommended value is 60 seconds for production.
        /// </remarks>
        public int HeartBeatTimeOut { get; set; }

        /// <summary>
        /// Gets or sets the base URL for the RabbitMQ Management API.
        /// If not set, defaults to http://{hostname}:15672 based on the connection string.
        /// </summary>
        /// <example>http://localhost:15672</example>
        public string ManagementUrl { get; set; }
        
        /// <summary>
        /// Gets or sets the username for RabbitMQ Management API authentication.
        /// If not set, defaults to the username from the connection string.
        /// </summary>
        public string ManagementUsername { get; set; }
        
        /// <summary>
        /// Gets or sets the password for RabbitMQ Management API authentication.
        /// If not set, defaults to the password from the connection string.
        /// </summary>
        public string ManagementPassword { get; set; }
        
        /// <summary>
        /// Gets or sets the RabbitMQ virtual host name.
        /// If not set, defaults to the virtual host from the connection string.
        /// </summary>
        public string VirtualHost { get; set; }

        /// <summary>The 'RabbitMQ' connection string, read by <c>AddBus</c>.</summary>
        internal string ConnectionString { get; set; }

        internal TimeSpan RequestedHeartbeat =>
            HeartBeatTimeOut > 0 ? TimeSpan.FromSeconds(HeartBeatTimeOut) : TimeSpan.Zero;
            
        /// <summary>
        /// Gets or sets the JWT token parameters for authentication when publishing or consuming messages.
        /// Used to include authentication information in message headers for cross-service authorization.
        /// </summary>
        public JwtTokenParameters Token { get; set; }

        /// <summary>
        /// What a consumer does with a message whose user token it cannot validate (for example a different
        /// signing key than the publisher's). Defaults to <see cref="InvalidUserTokenBehavior.Fail"/>.
        /// </summary>
        public InvalidUserTokenBehavior OnInvalidUserToken { get; set; } = InvalidUserTokenBehavior.Fail;

        /// <summary>
        /// Keys, besides <see cref="Token"/>'s own, that a consumer or listener accepts on a message's user token,
        /// so that services sharing a broker can change their signing key one after another without failing each
        /// other's messages. Empty by default.
        /// </summary>
        /// <remarks>
        /// <para>Only for reading messages: publishing always signs with <see cref="Token"/>'s key, and HTTP
        /// authentication never uses these. The token's own key is tried first, then these in order; issuer,
        /// audience and lifetime are checked the same way for all of them. Listing the current key here too is harmless.</para>
        /// <para>Also read from configuration, "Bus:AdditionalUserTokenKeys" (environment variables
        /// Bus__AdditionalUserTokenKeys__0, __1...), before the <c>AddBus</c> callback runs. <c>AddBus</c> throws
        /// when a key is blank or cannot be used to sign, or when <see cref="Token"/> is not set.</para>
        /// </remarks>
        public IList<string> AdditionalUserTokenKeys { get; } = new List<string>();

        /// <summary>
        /// The audience written on a message's user token and expected of one. Unset, it is
        /// <see cref="Token"/>'s audience, as it always was - and then a token taken from a message is
        /// also one the service's HTTP API accepts, for as long as it lives. Set it to a name of the bus's
        /// own and a message's token is good for messages only.
        /// </summary>
        /// <remarks>
        /// Every service sharing the broker must accept an audience before any of them writes it: list it in
        /// <see cref="AdditionalUserTokenAudiences"/> everywhere first, then set it here. Also read from
        /// configuration, "Bus:UserTokenAudience", before the <c>AddBus</c> callback runs.
        /// </remarks>
        public string UserTokenAudience { get; set; }

        /// <summary>
        /// Audiences, besides the one this service writes, that a consumer or listener accepts on a message's
        /// user token, so that services sharing a broker can change audience one after another. Empty by
        /// default. Only for reading messages; HTTP authentication never uses these. Also read from
        /// configuration, "Bus:AdditionalUserTokenAudiences" (Bus__AdditionalUserTokenAudiences__0, __1...).
        /// </summary>
        public IList<string> AdditionalUserTokenAudiences { get; } = new List<string>();

        /// <summary>
        /// How long a message's user token is good for from the moment it is published. Unset, the token
        /// helper's own default, 7 days. It has to outlast a message's wait: its retries, and its stay in
        /// a bad queue if it is to be processed again from there with its user. Also read from
        /// configuration, "Bus:UserTokenLifetime", as a time span ("01:00:00").
        /// </summary>
        public TimeSpan? UserTokenLifetime { get; set; }

        /// <summary>
        /// Whether a message published by a signed-in user carries that user as a token. True by default.
        /// False, messages carry no user and consumers process them without one: for services where no
        /// consumer reads the user. Also read from configuration, "Bus:PublishUserToken".
        /// </summary>
        public bool PublishUserToken { get; set; } = true;
        
        /// <summary>
        /// Headers stamped on every published message, such as which deployment published it. A header the bus
        /// sets itself (contract, trace, user, correlation, Id...) keeps its value when a name here clashes with it.
        /// Names are compared case-insensitively. Empty by default.
        /// </summary>
        public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets or sets the application name used in queue and exchange naming.
        /// When set, queues are named: {Exchange}.{ApplicationName}.{ConsumerName}.{MessageName}
        /// When not set, queues are named: {Exchange}.{ConsumerName}.{MessageName}
        /// This allows multiple applications to have isolated queues in the same environment.
        /// </summary>
        public string ApplicationName { get; set; }
        
        /// <summary>
        /// Gets or sets the default prefetch count (QoS) for all queues.
        /// Determines how many unacknowledged messages a consumer can have at once.
        /// Default: 4.
        /// </summary>
        /// <remarks>
        /// Higher values increase throughput but use more memory.
        /// Lower values reduce memory usage but may decrease throughput.
        /// Can be overridden per queue using <see cref="AddQueueOption"/>.
        /// </remarks>
        public ushort DefaultQueuePrefetch { get; set; }

        /// <summary>
        /// Gets or sets how many messages of one queue a node processes at the same time, for queues
        /// that do not set their own (<see cref="ConsumerOptions.Concurrency"/> or <see cref="AddQueueOption"/>).
        /// Default: 1, one at a time in the order they arrive.
        /// </summary>
        /// <remarks>
        /// Each queue has its own channel, and this is that channel's consumer dispatch concurrency.
        /// The effective concurrency is the smaller of this and the queue's prefetch, because the
        /// broker never sends a node more than prefetch unacknowledged messages. Above 1, messages
        /// of the queue are not processed in order and the consumer must be safe to run in parallel.
        /// </remarks>
        public ushort DefaultConsumerConcurrency { get; set; } = 1;

        /// <summary>
        /// Gets or sets whether publishes wait for the broker to confirm it has the message.
        /// When true, <see cref="SW.PrimitiveTypes.IPublish"/> and <see cref="SW.PrimitiveTypes.IBroadcast"/> complete only once the broker
        /// has taken responsibility for the message, and throw when it refuses it or cannot be reached.
        /// Default: true.
        /// </summary>
        public bool PublisherConfirms { get; set; } = true;

        /// <summary>
        /// Gets or sets how long a publish may wait for the broker before it fails: to open its channel, to send,
        /// and, with <see cref="PublisherConfirms"/>, for the confirm. A broker that blocks publishers (a memory or
        /// disk alarm) otherwise holds every publishing request until the alarm clears.
        /// A publish that times out throws; the broker may or may not have the message.
        /// Default: 15 seconds. <see cref="TimeSpan.Zero"/> waits as long as it takes.
        /// </summary>
        public TimeSpan PublishTimeout { get; set; } = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Gets or sets how long stopping the bus waits for messages already being processed to finish
        /// and be acknowledged, after the consumers stop receiving new ones. Messages still running
        /// when it expires are returned to their queue when the channel closes.
        /// Default: 30 seconds. The host's own shutdown timeout also bounds it.
        /// </summary>
        public TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(30);
        
        /// <summary>
        /// Gets or sets the default number of retry attempts for failed messages.
        /// After this many failures, messages are moved to the bad/dead letter queue.
        /// Default: 5.
        /// </summary>
        /// <remarks>
        /// Can be overridden per queue using <see cref="AddQueueOption"/>.
        /// Set to 0 to disable retries (messages go directly to bad queue on failure).
        /// </remarks>
        public ushort DefaultRetryCount { get; set; }
        
        /// <summary>
        /// Gets or sets the default delay in seconds before retrying a failed message.
        /// Default: 60 seconds.
        /// </summary>
        /// <remarks>
        /// Can be overridden per queue using <see cref="AddQueueOption"/>.
        /// Uses RabbitMQ's TTL (time-to-live) mechanism for delayed redelivery.
        /// </remarks>
        public uint DefaultRetryAfter { get; set; }
        
        /// <summary>
        /// Gets or sets the default maximum priority level for queues.
        /// When set to a value greater than 0, enables priority queues where messages can have priorities 0 to this value.
        /// Default: 0 (priority disabled).
        /// </summary>
        /// <remarks>
        /// Priority queues have performance overhead. Use only when needed.
        /// Higher priority messages are delivered before lower priority ones.
        /// </remarks>
        public int DefaultMaxPriority { get; set; }
        
        /// <summary>
        /// Gets or sets the unique identifier for this application node/instance.
        /// Used for broadcast message routing to ensure each instance gets its own copy.
        /// Auto-generated as a new GUID on startup.
        /// </summary>
        public string NodeId { get; set; }
        
        /// <summary>
        /// Gets or sets the number of retry attempts for broadcast listener messages.
        /// Default: 5.
        /// </summary>
        public int ListenRetryCount { get; set; }
        
        /// <summary>
        /// Gets or sets the delay in seconds before retrying a failed broadcast listener message.
        /// Default: 60 seconds.
        /// </summary>
        public ushort ListenRetryAfter { get; set; }
        
        /// <summary>
        /// Gets the dictionary of per-queue configuration options.
        /// Use <see cref="AddQueueOption"/> to add queue-specific settings.
        /// </summary>
        public IDictionary<string, QueueOptions> Options { get; }
        public string NodeQueueName => $"{NodeExchange}:{NodeId}".ToLower();
        public string NodeRoutingKey => $"{NodeExchange}{NodeMessageName}";
        public string NodeRetryQueueName => $"{NodeQueueName}_retry".ToLower();
        public string NodeRetryRoutingKey => $"{NodeRoutingKey}_{NodeId}_retry".ToLower();
        public string NodeBadQueueName => $"{NodeExchange}_bad".ToLower();
        public string NodeBadRoutingKey => NodeBadQueueName;
        public IDictionary<string, object> NodeRetryArgs => ListenRetryCount == 0 ? null : new Dictionary<string, object>
        {
            { "x-dead-letter-exchange", NodeExchange},
            { "x-dead-letter-routing-key", NodeRetryRoutingKey},
            { "x-message-ttl", ListenRetryAfter == 0 ? 100 : ListenRetryAfter * 1000 }
        };

        public IDictionary<string, object> NodeProcessArgs => new Dictionary<string, object>
        {
            { "x-dead-letter-exchange", NodeDeadLetterExchange },
            { "x-dead-letter-routing-key", NodeRetryRoutingKey },
            
        };
        
        public string ProcessExchange { get; }
        public string DeadLetterExchange { get; }

        /// <summary>
        /// The topic exchange signals go to (<see cref="ISignal"/>): one per environment and shared by every
        /// application, so any service can signal the nodes of any other. <c>v3.{environment}.signals</c>.
        /// </summary>
        public string SignalExchange => $"{versionPrefix}{environment}.signals".ToLower();

        /// <summary>
        /// Gets the environment name passed into the bus options constructor.
        /// </summary>
        public string EnvironmentName => environment;

        public string NodeExchange =>
            $"{versionPrefix}{environment}{(string.IsNullOrWhiteSpace(ApplicationName) ? "" : $".{ApplicationName}")}.node".ToLower();
        public string NodeDeadLetterExchange =>
            $"{versionPrefix}{environment}{(string.IsNullOrWhiteSpace(ApplicationName) ? "" : $".{ApplicationName}")}.node.deadletter".ToLower();

        /// <summary>
        /// Adds or updates queue-specific configuration options, overriding the default settings.
        /// </summary>
        /// <param name="queueName">The name of the queue to configure. Case-insensitive.</param>
        /// <param name="prefetch">The prefetch count (QoS) for this queue. If null, uses <see cref="DefaultQueuePrefetch"/>.</param>
        /// <param name="retryCount">The number of retry attempts for this queue. If null, uses <see cref="DefaultRetryCount"/>.</param>
        /// <param name="retryAfterSeconds">The delay in seconds before retrying. If null, uses <see cref="DefaultRetryAfter"/>.</param>
        /// <param name="priority">The maximum priority level for this queue. If null, uses <see cref="DefaultMaxPriority"/>.</param>
        /// <param name="concurrency">How many messages of this queue a node processes at the same time. If null, uses <see cref="DefaultConsumerConcurrency"/>.</param>
        /// <example>
        /// <code>
        /// services.AddBus(options => 
        /// {
        ///     // High-priority queue with more prefetch for throughput
        ///     options.AddQueueOption("OrderConsumer.OrderCreated", prefetch: 10, retryCount: 3);
        ///     
        ///     // Critical queue with priority support
        ///     options.AddQueueOption("PaymentConsumer.PaymentProcessed", priority: 10);
        /// });
        /// </code>
        /// </example>
        public void AddQueueOption(string queueName, ushort? prefetch = null, int? retryCount = null, uint? retryAfterSeconds = null,int? priority = null,
            ushort? concurrency = null)
        {
            Options[queueName.ToLower()] = new QueueOptions
            {
                Prefetch = prefetch,
                RetryCount = retryCount,
                RetryAfterSeconds = retryAfterSeconds,
                Priority = priority,
                Concurrency = concurrency
            };
        }

    }

    /// <summary>
    /// How a consumer reacts to a message carrying a user token it cannot validate.
    /// </summary>
    public enum InvalidUserTokenBehavior
    {
        /// <summary>
        /// Fail the message without retrying; it is moved to the dead-letter queue.
        /// </summary>
        Fail = 0,

        /// <summary>
        /// Log a warning and process the message with no user, as if it had been published without one.
        /// Only for consumers whose handlers do not depend on the caller's identity.
        /// </summary>
        ContinueAnonymous = 1,

        /// <summary>
        /// Same as <see cref="ContinueAnonymous"/> but without the warning log, for consumers where the
        /// mismatch is expected and the log would only be noise.
        /// </summary>
        ContinueAnonymousSilently = 2
    }
}
