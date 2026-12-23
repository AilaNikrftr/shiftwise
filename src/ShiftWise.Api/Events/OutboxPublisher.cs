using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShiftWise.Api.Data;

namespace ShiftWise.Api.Events;

// Moves committed outbox rows to Kafka.
//
// Delivery is at least once: a row is marked published only after Kafka acknowledges
// it (acks=all). If the process dies between the ack and the UPDATE, the row is sent
// again on the next run, and the consumer drops the duplicate by event id.
public sealed class OutboxPublisher(AppDbContext db, IProducer<string, string> producer, IOptions<KafkaOptions> options, TimeProvider clock)
{
    private readonly KafkaOptions _opt = options.Value;

    public static ProducerConfig ProducerConfig(string bootstrapServers) => new()
    {
        BootstrapServers = bootstrapServers,
        // Idempotent producer: retries inside the client can't create duplicates or
        // reorder messages within a partition.
        EnableIdempotence = true,
        Acks = Acks.All,
        MessageSendMaxRetries = 5,
        LingerMs = 5
    };

    // Returns how many rows were published.
    public async Task<int> PublishBatchAsync(CancellationToken ct = default)
    {
        var batch = await db.OutboxMessages
            .Where(m => m.PublishedAt == null)
            .OrderBy(m => m.Id)
            .Take(_opt.PublishBatchSize)
            .ToListAsync(ct);

        if (batch.Count == 0)
        {
            return 0;
        }

        // Key = shift id, so every event for one shift lands on the same partition
        // and is read in order. Sends are pipelined; the idempotent producer keeps order.
        var sends = batch.Select(m =>
        {
            var evt = ShiftEvent.FromOutbox(m);
            return producer.ProduceAsync(_opt.Topic, new Message<string, string>
            {
                Key = m.ShiftId.ToString(),
                Value = evt.ToJson(),
                Headers = new Headers { { "event-id", BitConverter.GetBytes(m.Id) } }
            }, ct);
        }).ToList();

        var now = clock.GetUtcNow().UtcDateTime;
        var published = 0;
        for (var i = 0; i < batch.Count; i++)
        {
            try
            {
                await sends[i];
                batch[i].PublishedAt = now;
                published++;
            }
            catch (ProduceException<string, string>)
            {
                // Left unpublished; retried on the next poll. Events carry the full
                // shift state, so a later event overtaking this one is harmless.
            }
        }

        await db.SaveChangesAsync(ct);
        return published;
    }
}

// Runs the publisher in the API process when Kafka:BootstrapServers is set.
public sealed class OutboxPublisherService(IServiceScopeFactory scopes, IOptions<KafkaOptions> options, ILogger<OutboxPublisherService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var publisher = scope.ServiceProvider.GetRequiredService<OutboxPublisher>();
                var sent = await publisher.PublishBatchAsync(stoppingToken);
                if (sent > 0)
                {
                    log.LogInformation("Published {Count} shift events", sent);
                    continue; // there may be more waiting
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Outbox publish failed; retrying");
            }

            await Task.Delay(options.Value.PollInterval, stoppingToken);
        }
    }
}
