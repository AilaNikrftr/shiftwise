using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Options;

namespace ShiftWise.Api.Events;

public enum ConsumeOutcome
{
    Applied,
    Duplicate,
    Stale,
    DeadLettered
}

// Reads shift events and applies them to the payroll read model.
//
// - Offsets are committed by hand, only after the event is applied or parked in the
//   dead-letter topic. A crash before the commit means the message is read again,
//   which the projection treats as a duplicate (at-least-once + idempotent = applied once).
// - A message that can't be parsed goes straight to the DLQ; retrying won't fix it.
// - A message that fails to apply (database down, deadlock) is retried with
//   exponential backoff, then parked in the DLQ so one bad message can't block the partition.
public sealed class ShiftEventConsumer(
    IConsumer<string, string> consumer,
    IProducer<string, string> dlqProducer,
    Func<ShiftEvent, CancellationToken, Task<ApplyResult>> apply,
    IOptions<KafkaOptions> options,
    ILogger<ShiftEventConsumer> log)
{
    private readonly KafkaOptions _opt = options.Value;

    public static ConsumerConfig ConsumerConfig(string bootstrapServers, string group) => new()
    {
        BootstrapServers = bootstrapServers,
        GroupId = group,
        EnableAutoCommit = false,
        AutoOffsetReset = AutoOffsetReset.Earliest,
        // Don't read messages from producer transactions that were aborted.
        IsolationLevel = IsolationLevel.ReadCommitted
    };

    public async Task RunAsync(CancellationToken ct)
    {
        consumer.Subscribe(_opt.Topic);
        while (!ct.IsCancellationRequested)
        {
            ConsumeResult<string, string>? result;
            try
            {
                result = consumer.Consume(TimeSpan.FromMilliseconds(500));
            }
            catch (ConsumeException ex)
            {
                log.LogWarning(ex, "Consume failed");
                continue;
            }

            if (result is null || result.IsPartitionEOF)
            {
                continue;
            }

            await HandleAsync(result, ct);
        }
    }

    public async Task<ConsumeOutcome> HandleAsync(ConsumeResult<string, string> result, CancellationToken ct = default)
    {
        var outcome = await ProcessAsync(result, ct);
        consumer.Commit(result);
        return outcome;
    }

    private async Task<ConsumeOutcome> ProcessAsync(ConsumeResult<string, string> result, CancellationToken ct)
    {
        ShiftEvent evt;
        try
        {
            evt = ShiftEvent.Parse(result.Message.Value);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or NotSupportedException)
        {
            await DeadLetterAsync(result, "unparseable", ex, attempts: 0, ct);
            return ConsumeOutcome.DeadLettered;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await apply(evt, ct) switch
                {
                    ApplyResult.Applied => ConsumeOutcome.Applied,
                    ApplyResult.Duplicate => ConsumeOutcome.Duplicate,
                    _ => ConsumeOutcome.Stale
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= _opt.MaxApplyAttempts)
                {
                    await DeadLetterAsync(result, "apply-failed", ex, attempt, ct);
                    return ConsumeOutcome.DeadLettered;
                }

                var delay = _opt.RetryBaseDelay * Math.Pow(2, attempt - 1);
                log.LogWarning(ex, "Applying event {EventId} failed (attempt {Attempt}); retrying in {Delay}", evt.EventId, attempt, delay);
                await Task.Delay(delay, ct);
            }
        }
    }

    private async Task DeadLetterAsync(ConsumeResult<string, string> result, string reason, Exception ex, int attempts, CancellationToken ct)
    {
        log.LogError(ex, "Sending message at {TopicPartitionOffset} to the DLQ ({Reason})", result.TopicPartitionOffset, reason);

        var headers = new Headers
        {
            { "dlq-reason", Encoding.UTF8.GetBytes(reason) },
            { "dlq-error", Encoding.UTF8.GetBytes(ex.Message) },
            { "dlq-attempts", Encoding.UTF8.GetBytes(attempts.ToString()) },
            { "dlq-source", Encoding.UTF8.GetBytes(result.TopicPartitionOffset.ToString()) }
        };

        // If this throws, the offset isn't committed and the message is retried later.
        await dlqProducer.ProduceAsync(_opt.DeadLetterTopic, new Message<string, string>
        {
            Key = result.Message.Key,
            Value = result.Message.Value,
            Headers = headers
        }, ct);
    }
}

// Hosts the consumer in the API process when Kafka:BootstrapServers is set.
public sealed class ShiftEventConsumerService(IServiceScopeFactory scopes, IOptions<KafkaOptions> options, ILoggerFactory logs) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(async () =>
    {
        var opt = options.Value;
        using var consumer = new ConsumerBuilder<string, string>(
            ShiftEventConsumer.ConsumerConfig(opt.BootstrapServers, opt.ConsumerGroup)).Build();
        using var dlq = new ProducerBuilder<string, string>(
            OutboxPublisher.ProducerConfig(opt.BootstrapServers)).Build();

        // A fresh scope (and DbContext) per attempt, disposed afterwards.
        async Task<ApplyResult> Apply(ShiftEvent evt, CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IPayrollProjection>().ApplyAsync(evt, ct);
        }

        var worker = new ShiftEventConsumer(consumer, dlq, Apply, options, logs.CreateLogger<ShiftEventConsumer>());
        try
        {
            await worker.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            consumer.Close();
        }
    }, stoppingToken);
}
