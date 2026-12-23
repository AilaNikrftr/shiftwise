using System.Text;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using ShiftWise.Api.Data;
using ShiftWise.Api.Domain;
using ShiftWise.Api.Events;

namespace ShiftWise.Api.KafkaTests;

[Collection(KafkaCollection.Name)]
public class PipelineTests(KafkaContainerFixture kafka) : KafkaTestBase(kafka)
{
    private static readonly DateTime Day = new(2030, 3, 5);

    private static AppDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options);

    private static Shift NewShift(int id, int employee, int startHour, int hours) => new()
    {
        Id = id, CompanyId = 1, EmployeeId = employee,
        StartsAt = Day.AddHours(startHour), EndsAt = Day.AddHours(startHour + hours), Position = "Barista"
    };

    private async Task<string> SeedOutboxAsync(params OutboxMessage[] rows)
    {
        var name = Guid.NewGuid().ToString();
        await using var db = NewDb(name);
        db.OutboxMessages.AddRange(rows);
        await db.SaveChangesAsync();
        return name;
    }

    private static Message<string, string> Raw(string key, string value) => new() { Key = key, Value = value };

    private static string Header(ConsumeResult<string, string> r, string name) =>
        Encoding.UTF8.GetString(r.Message.Headers.GetLastBytes(name));

    [Fact]
    public async Task Publisher_sends_outbox_rows_keyed_by_shift_and_marks_them_published()
    {
        var db = await SeedOutboxAsync(
            ShiftEvent.ToOutbox(ShiftEventTypes.Scheduled, NewShift(10, 1, 9, 8), Day),
            ShiftEvent.ToOutbox(ShiftEventTypes.Scheduled, NewShift(11, 2, 9, 4), Day),
            ShiftEvent.ToOutbox(ShiftEventTypes.Changed, NewShift(10, 1, 10, 6), Day));

        using var producer = NewProducer();
        await using (var ctx = NewDb(db))
        {
            var sent = await new OutboxPublisher(ctx, producer, Opt, TimeProvider.System).PublishBatchAsync();
            Assert.Equal(3, sent);
            // Nothing left: a second run sends nothing.
            Assert.Equal(0, await new OutboxPublisher(ctx, producer, Opt, TimeProvider.System).PublishBatchAsync());
        }

        await using (var ctx = NewDb(db))
        {
            Assert.All(await ctx.OutboxMessages.ToListAsync(), m => Assert.NotNull(m.PublishedAt));
        }

        var messages = ReadAll(Options.Topic, expected: 3);
        Assert.Equal(3, messages.Count);
        var events = messages.Select(m => (m, e: ShiftEvent.Parse(m.Message.Value))).ToList();
        Assert.All(events, x => Assert.Equal(x.e.ShiftId.ToString(), x.m.Message.Key));
        Assert.Equal(new long[] { 1, 2, 3 }, events.Select(x => x.e.EventId).Order());

        // Both events for shift 10 share a partition and arrive in order.
        var shift10 = events.Where(x => x.e.ShiftId == 10).ToList();
        Assert.Single(shift10.Select(x => x.m.Partition.Value).Distinct());
        Assert.Equal(new[] { ShiftEventTypes.Scheduled, ShiftEventTypes.Changed },
            shift10.OrderBy(x => x.m.Offset.Value).Select(x => x.e.Type));
    }

    [Fact]
    public async Task Crash_before_marking_published_resends_and_consumer_applies_once()
    {
        var db = await SeedOutboxAsync(
            ShiftEvent.ToOutbox(ShiftEventTypes.Scheduled, NewShift(20, 1, 9, 8), Day),
            ShiftEvent.ToOutbox(ShiftEventTypes.Scheduled, NewShift(21, 2, 9, 8), Day));

        using var producer = NewProducer();
        await using (var ctx = NewDb(db))
        {
            await new OutboxPublisher(ctx, producer, Opt, TimeProvider.System).PublishBatchAsync();
            // Simulate the process dying after Kafka acked but before the UPDATE committed.
            foreach (var m in ctx.OutboxMessages) m.PublishedAt = null;
            await ctx.SaveChangesAsync();
            await new OutboxPublisher(ctx, producer, Opt, TimeProvider.System).PublishBatchAsync();
        }

        var projection = new InMemoryProjection();
        using var consumer = NewConsumer();
        consumer.Subscribe(Options.Topic);
        var outcomes = await HandleAsync(NewWorker(consumer, producer, projection.ApplyAsync), consumer, 4);

        Assert.Equal(2, outcomes.Count(o => o == ConsumeOutcome.Applied));
        Assert.Equal(2, outcomes.Count(o => o == ConsumeOutcome.Duplicate));
        Assert.Equal(new[] { 20, 21 }, projection.Shifts.Keys.Order());
        consumer.Close();
    }

    [Fact]
    public async Task Poison_message_goes_to_the_dlq_and_the_next_message_is_still_processed()
    {
        using var producer = NewProducer();
        var good = new ShiftEvent(7, ShiftEventTypes.Scheduled, 30, 1, 1, Day.AddHours(9), Day.AddHours(17), Day);
        // Same key = same partition, so the good message sits behind the bad one.
        await producer.ProduceAsync(Options.Topic, Raw("30", "{not json"));
        await producer.ProduceAsync(Options.Topic, Raw("30", good.ToJson()));

        var projection = new InMemoryProjection();
        using var consumer = NewConsumer();
        consumer.Subscribe(Options.Topic);
        var outcomes = await HandleAsync(NewWorker(consumer, producer, projection.ApplyAsync), consumer, 2);

        Assert.Equal(new[] { ConsumeOutcome.DeadLettered, ConsumeOutcome.Applied }, outcomes);
        Assert.True(projection.Shifts.ContainsKey(30));

        var dlq = Assert.Single(ReadAll(Options.DeadLetterTopic, expected: 1));
        Assert.Equal("{not json", dlq.Message.Value);
        Assert.Equal("unparseable", Header(dlq, "dlq-reason"));
        Assert.Equal("0", Header(dlq, "dlq-attempts"));
        Assert.StartsWith(Options.Topic, Header(dlq, "dlq-source"));
        consumer.Close();
    }

    [Fact]
    public async Task Transient_failures_are_retried_with_backoff_then_applied()
    {
        using var producer = NewProducer();
        var evt = new ShiftEvent(8, ShiftEventTypes.Scheduled, 40, 1, 1, Day.AddHours(9), Day.AddHours(17), Day);
        await producer.ProduceAsync(Options.Topic, Raw("40", evt.ToJson()));

        var projection = new InMemoryProjection();
        var calls = 0;
        Task<ApplyResult> Flaky(ShiftEvent e, CancellationToken ct) =>
            ++calls < 3 ? throw new TimeoutException("database busy") : projection.ApplyAsync(e, ct);

        using var consumer = NewConsumer();
        consumer.Subscribe(Options.Topic);
        var outcomes = await HandleAsync(NewWorker(consumer, producer, Flaky), consumer, 1);

        Assert.Equal(new[] { ConsumeOutcome.Applied }, outcomes);
        Assert.Equal(3, calls);
        Assert.Empty(ReadAll(Options.DeadLetterTopic, expected: 0, timeout: TimeSpan.FromSeconds(2)));
        consumer.Close();
    }

    [Fact]
    public async Task Message_that_keeps_failing_is_parked_in_the_dlq_after_max_attempts()
    {
        using var producer = NewProducer();
        var evt = new ShiftEvent(9, ShiftEventTypes.Scheduled, 50, 1, 1, Day.AddHours(9), Day.AddHours(17), Day);
        await producer.ProduceAsync(Options.Topic, Raw("50", evt.ToJson()));

        var calls = 0;
        Task<ApplyResult> Broken(ShiftEvent e, CancellationToken ct) =>
            throw new InvalidOperationException($"attempt {++calls} failed");

        using var consumer = NewConsumer();
        consumer.Subscribe(Options.Topic);
        var outcomes = await HandleAsync(NewWorker(consumer, producer, Broken), consumer, 1);

        Assert.Equal(new[] { ConsumeOutcome.DeadLettered }, outcomes);
        Assert.Equal(Options.MaxApplyAttempts, calls);
        var dlq = Assert.Single(ReadAll(Options.DeadLetterTopic, expected: 1));
        Assert.Equal("apply-failed", Header(dlq, "dlq-reason"));
        Assert.Equal("3", Header(dlq, "dlq-attempts"));
        Assert.Equal("attempt 3 failed", Header(dlq, "dlq-error"));
        consumer.Close();
    }

    [Fact]
    public async Task Offsets_are_committed_only_after_handling_so_a_restart_resumes_after_the_last_handled_message()
    {
        using var producer = NewProducer();
        for (var i = 1; i <= 3; i++)
        {
            var e = new ShiftEvent(100 + i, ShiftEventTypes.Scheduled, 60, 1, 1, Day.AddHours(i), Day.AddHours(i + 1), Day);
            await producer.ProduceAsync(Options.Topic, Raw("60", e.ToJson()));
        }

        var projection = new InMemoryProjection();
        using (var first = NewConsumer())
        {
            first.Subscribe(Options.Topic);
            await HandleAsync(NewWorker(first, producer, projection.ApplyAsync), first, 1);
            // Read the 2nd message but "crash" before handling (no commit).
            var unhandled = first.Consume(TimeSpan.FromSeconds(10));
            Assert.NotNull(unhandled);
            first.Close();
        }

        using var second = NewConsumer();
        second.Subscribe(Options.Topic);
        var outcomes = await HandleAsync(NewWorker(second, producer, projection.ApplyAsync), second, 2);

        Assert.Equal(new[] { ConsumeOutcome.Applied, ConsumeOutcome.Applied }, outcomes);
        Assert.Equal(new long[] { 101, 102, 103 }, projection.Processed.Order());
        Assert.Equal(103, projection.Shifts[60].EventId);
        second.Close();
    }

    [Fact]
    public async Task Older_event_arriving_late_does_not_overwrite_newer_state()
    {
        using var producer = NewProducer();
        var newer = new ShiftEvent(201, ShiftEventTypes.Changed, 70, 1, 1, Day.AddHours(12), Day.AddHours(16), Day);
        var older = new ShiftEvent(200, ShiftEventTypes.Scheduled, 70, 1, 1, Day.AddHours(9), Day.AddHours(17), Day);
        await producer.ProduceAsync(Options.Topic, Raw("70", newer.ToJson()));
        await producer.ProduceAsync(Options.Topic, Raw("70", older.ToJson()));

        var projection = new InMemoryProjection();
        using var consumer = NewConsumer();
        consumer.Subscribe(Options.Topic);
        var outcomes = await HandleAsync(NewWorker(consumer, producer, projection.ApplyAsync), consumer, 2);

        Assert.Equal(new[] { ConsumeOutcome.Applied, ConsumeOutcome.Stale }, outcomes);
        Assert.Equal(Day.AddHours(12), projection.Shifts[70].StartsAt);
        consumer.Close();
    }
}
