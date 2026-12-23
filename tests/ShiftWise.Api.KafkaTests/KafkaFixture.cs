using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShiftWise.Api.Events;
using Testcontainers.Kafka;

namespace ShiftWise.Api.KafkaTests;

// One real Kafka broker (KRaft, single node) for the test run.
public sealed class KafkaContainerFixture : IAsyncLifetime
{
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.6.1").Build();

    public string BootstrapServers => _kafka.GetBootstrapAddress();

    public Task InitializeAsync() => _kafka.StartAsync();
    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();
}

[CollectionDefinition(Name)]
public class KafkaCollection : ICollectionFixture<KafkaContainerFixture>
{
    public const string Name = "kafka";
}

// Every test gets its own topics and consumer group, so tests can't see each other's messages.
public abstract class KafkaTestBase(KafkaContainerFixture kafka) : IAsyncLifetime
{
    protected KafkaContainerFixture Kafka { get; } = kafka;
    protected KafkaOptions Options { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        Options = new KafkaOptions
        {
            BootstrapServers = Kafka.BootstrapServers,
            Topic = $"shift-events-{id}",
            DeadLetterTopic = $"shift-events-{id}.dlq",
            ConsumerGroup = $"payroll-{id}",
            RetryBaseDelay = TimeSpan.FromMilliseconds(20)
        };

        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Kafka.BootstrapServers }).Build();
        await admin.CreateTopicsAsync(
        [
            new TopicSpecification { Name = Options.Topic, NumPartitions = 3, ReplicationFactor = 1 },
            new TopicSpecification { Name = Options.DeadLetterTopic, NumPartitions = 1, ReplicationFactor = 1 }
        ]);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    protected IOptions<KafkaOptions> Opt => Microsoft.Extensions.Options.Options.Create(Options);

    protected IProducer<string, string> NewProducer() =>
        new ProducerBuilder<string, string>(OutboxPublisher.ProducerConfig(Kafka.BootstrapServers)).Build();

    protected IConsumer<string, string> NewConsumer(string? group = null) =>
        new ConsumerBuilder<string, string>(
            ShiftEventConsumer.ConsumerConfig(Kafka.BootstrapServers, group ?? Options.ConsumerGroup)).Build();

    protected ShiftEventConsumer NewWorker(IConsumer<string, string> consumer, IProducer<string, string> dlq,
        Func<ShiftEvent, CancellationToken, Task<ApplyResult>> apply) =>
        new(consumer, dlq, apply, Opt, NullLogger<ShiftEventConsumer>.Instance);

    // Reads every message currently on a topic (from the start) with a throwaway group.
    protected List<ConsumeResult<string, string>> ReadAll(string topic, int expected, TimeSpan? timeout = null)
    {
        using var c = NewConsumer("reader-" + Guid.NewGuid().ToString("N")[..8]);
        c.Subscribe(topic);
        var found = new List<ConsumeResult<string, string>>();
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (DateTime.UtcNow < deadline && found.Count < expected)
        {
            var r = c.Consume(TimeSpan.FromMilliseconds(250));
            if (r is not null && !r.IsPartitionEOF) found.Add(r);
        }
        // Give a duplicate a moment to show up if it exists.
        var extra = c.Consume(TimeSpan.FromMilliseconds(500));
        if (extra is not null && !extra.IsPartitionEOF) found.Add(extra);
        c.Close();
        return found;
    }

    // Consumes and handles messages until `count` have been handled or the time runs out.
    protected static async Task<List<ConsumeOutcome>> HandleAsync(ShiftEventConsumer worker, IConsumer<string, string> consumer, int count)
    {
        var outcomes = new List<ConsumeOutcome>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (outcomes.Count < count && DateTime.UtcNow < deadline)
        {
            var r = consumer.Consume(TimeSpan.FromMilliseconds(250));
            if (r is null || r.IsPartitionEOF) continue;
            outcomes.Add(await worker.HandleAsync(r));
        }
        return outcomes;
    }
}

// Same rules as SqlPayrollProjection (duplicate by event id, ignore older events per
// shift), kept in memory so the Kafka tests run without SQL Server. The SQL version
// is tested against a real SQL Server in ShiftWise.Api.SqlServerTests.
public sealed class InMemoryProjection
{
    private readonly object _gate = new();
    public HashSet<long> Processed { get; } = [];
    public Dictionary<int, ShiftEvent> Shifts { get; } = [];
    public int Calls;

    public Task<ApplyResult> ApplyAsync(ShiftEvent e, CancellationToken ct)
    {
        lock (_gate)
        {
            Calls++;
            if (!Processed.Add(e.EventId)) return Task.FromResult(ApplyResult.Duplicate);
            if (Shifts.TryGetValue(e.ShiftId, out var cur) && cur.EventId > e.EventId)
                return Task.FromResult(ApplyResult.Stale);
            Shifts[e.ShiftId] = e;
            return Task.FromResult(ApplyResult.Applied);
        }
    }
}
