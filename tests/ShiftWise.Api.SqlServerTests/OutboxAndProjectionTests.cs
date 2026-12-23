using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShiftWise.Api.Common;
using ShiftWise.Api.Contracts;
using ShiftWise.Api.Data;
using ShiftWise.Api.Domain;
using ShiftWise.Api.Events;
using ShiftWise.Api.Services;
using Testcontainers.Kafka;

namespace ShiftWise.Api.SqlServerTests;

[Collection(SqlServerCollection.Name)]
public class OutboxAndProjectionTests(SqlServerContainer server) : SqlServerTestBase(server)
{
    private User _manager = null!, _alice = null!, _bob = null!;

    protected override async Task SeedAsync(AppDbContext db)
    {
        var a = new Company { Name = "A" };
        _manager = NewUser(a, "Manager", UserRole.Manager);
        _alice = NewUser(a, "Alice");
        _bob = NewUser(a, "Bob");
        db.Users.AddRange(_manager, _alice, _bob);
        await db.SaveChangesAsync();
    }

    private SaveShiftRequest Req(User who, int startHour, int hours) =>
        new(who.Id, Monday.AddHours(startHour), Monday.AddHours(startHour + hours), "Barista", null);

    private static ShiftEvent Evt(long id, string type, int shiftId, int startHour) =>
        new(id, type, shiftId, 1, 1, Monday.AddHours(startHour), Monday.AddHours(startHour + 4), Monday);

    [Fact]
    public async Task Create_procedure_writes_the_shift_and_a_parseable_outbox_event_in_one_transaction()
    {
        await using var db = NewDb();
        var dto = await new ShiftService(db).CreateAsync(As(_manager), Req(_alice, 9, 8));

        var row = await db.OutboxMessages.SingleAsync();
        Assert.Equal(dto.Id, row.ShiftId);
        Assert.Null(row.PublishedAt);

        var evt = ShiftEvent.FromOutbox(row);
        // FromOutbox only stamps the id; Parse checks everything else the procedure wrote.
        evt = ShiftEvent.Parse(evt.ToJson());
        Assert.Equal(ShiftEventTypes.Scheduled, evt.Type);
        Assert.Equal(_alice.Id, evt.EmployeeId);
        Assert.Equal(Monday.AddHours(9), evt.StartsAt);
        Assert.Equal(Monday.AddHours(17), evt.EndsAt);
    }

    [Fact]
    public async Task Rejected_create_leaves_no_outbox_row()
    {
        await using var db = NewDb();
        await db.CreateShiftAsync(_alice.CompanyId, _alice.Id, Monday.AddHours(9), Monday.AddHours(17), "Barista", null, 16);

        // Overlap: the procedure throws 50409 and rolls back, so no second event.
        await Assert.ThrowsAsync<AppException>(() =>
            db.CreateShiftAsync(_alice.CompanyId, _alice.Id, Monday.AddHours(12), Monday.AddHours(14), "Barista", null, 16));

        Assert.Equal(1, await db.Shifts.CountAsync());
        Assert.Equal(1, await db.OutboxMessages.CountAsync());
    }

    [Fact]
    public async Task Update_and_delete_write_changed_and_cancelled_events()
    {
        await using var db = NewDb();
        var service = new ShiftService(db);
        var dto = await service.CreateAsync(As(_manager), Req(_alice, 9, 8));
        await service.UpdateAsync(As(_manager), dto.Id, Req(_alice, 10, 4));
        await service.DeleteAsync(As(_manager), dto.Id);

        var types = await db.OutboxMessages.OrderBy(m => m.Id).Select(m => m.Type).ToListAsync();
        Assert.Equal(new[] { ShiftEventTypes.Scheduled, ShiftEventTypes.Changed, ShiftEventTypes.Cancelled }, types);
    }

    [Fact]
    public async Task Projection_applies_once_ignores_duplicates_and_ignores_older_events()
    {
        var clock = TimeProvider.System;
        async Task<ApplyResult> Apply(ShiftEvent e)
        {
            await using var db = NewDb();
            return await new SqlPayrollProjection(db, clock).ApplyAsync(e);
        }

        Assert.Equal(ApplyResult.Applied, await Apply(Evt(5, ShiftEventTypes.Changed, 77, 12)));
        Assert.Equal(ApplyResult.Duplicate, await Apply(Evt(5, ShiftEventTypes.Changed, 77, 12)));
        Assert.Equal(ApplyResult.Stale, await Apply(Evt(4, ShiftEventTypes.Scheduled, 77, 9)));
        Assert.Equal(ApplyResult.Duplicate, await Apply(Evt(4, ShiftEventTypes.Scheduled, 77, 9)));

        await using var check = NewDb();
        var row = await check.PayrollShifts.SingleAsync();
        Assert.Equal(Monday.AddHours(12), row.StartsAt);
        Assert.Equal(5, row.LastEventId);
        Assert.Equal(new long[] { 4, 5 }, await check.ProcessedEvents.Select(p => p.EventId).OrderBy(x => x).ToListAsync());
    }

    [Fact]
    public async Task Concurrent_redeliveries_of_one_event_apply_it_exactly_once()
    {
        var evt = Evt(9, ShiftEventTypes.Scheduled, 88, 9);
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            // The consumer retries deadlock victims; do the same here.
            for (var attempt = 1; ; attempt++)
            {
                await using var db = NewDb();
                try
                {
                    return await new SqlPayrollProjection(db, TimeProvider.System).ApplyAsync(evt);
                }
                catch (Exception ex) when (IsDeadlock(ex) && attempt < 5)
                {
                }
            }
        }));

        Assert.Equal(1, results.Count(r => r == ApplyResult.Applied));
        Assert.Equal(9, results.Count(r => r == ApplyResult.Duplicate));
    }

    private static bool IsDeadlock(Exception ex) =>
        ex is Microsoft.Data.SqlClient.SqlException { Number: 1205 } ||
        ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 1205 };

    // Full path on real infrastructure: API service -> SQL Server outbox -> Kafka ->
    // consumer -> PayrollShifts. The read model ends up matching the Shifts table.
    [Fact]
    public async Task End_to_end_read_model_converges_to_the_shifts_table()
    {
        await using var kafka = new KafkaBuilder("confluentinc/cp-kafka:7.6.1").Build();
        await kafka.StartAsync();

        var opt = new KafkaOptions
        {
            BootstrapServers = kafka.GetBootstrapAddress(),
            Topic = "shift-events-e2e",
            DeadLetterTopic = "shift-events-e2e.dlq",
            ConsumerGroup = "payroll-e2e",
            RetryBaseDelay = TimeSpan.FromMilliseconds(20)
        };
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = opt.BootstrapServers }).Build())
        {
            await admin.CreateTopicsAsync(
            [
                new TopicSpecification { Name = opt.Topic, NumPartitions = 3, ReplicationFactor = 1 },
                new TopicSpecification { Name = opt.DeadLetterTopic, NumPartitions = 1, ReplicationFactor = 1 }
            ]);
        }

        // Changes through the normal service.
        int keep, moved, cancelled;
        await using (var db = NewDb())
        {
            var s = new ShiftService(db);
            keep = (await s.CreateAsync(As(_manager), Req(_alice, 9, 8))).Id;
            moved = (await s.CreateAsync(As(_manager), Req(_bob, 9, 8))).Id;
            cancelled = (await s.CreateAsync(As(_manager), Req(_alice, 30, 4))).Id;
            await s.UpdateAsync(As(_manager), moved, Req(_bob, 13, 6));
            await s.DeleteAsync(As(_manager), cancelled);
        }

        using var producer = new ProducerBuilder<string, string>(OutboxPublisher.ProducerConfig(opt.BootstrapServers)).Build();
        var options = Options.Create(opt);
        await using (var db = NewDb())
        {
            Assert.Equal(5, await new OutboxPublisher(db, producer, options, TimeProvider.System).PublishBatchAsync());
            // Re-send everything once to prove duplicates are harmless.
            foreach (var m in db.OutboxMessages) m.PublishedAt = null;
            await db.SaveChangesAsync();
            Assert.Equal(5, await new OutboxPublisher(db, producer, options, TimeProvider.System).PublishBatchAsync());
        }

        using var consumer = new ConsumerBuilder<string, string>(
            ShiftEventConsumer.ConsumerConfig(opt.BootstrapServers, opt.ConsumerGroup)).Build();
        consumer.Subscribe(opt.Topic);
        async Task<ApplyResult> Apply(ShiftEvent e, CancellationToken ct)
        {
            await using var db = NewDb();
            return await new SqlPayrollProjection(db, TimeProvider.System).ApplyAsync(e, ct);
        }
        var worker = new ShiftEventConsumer(consumer, producer, Apply, options, NullLogger<ShiftEventConsumer>.Instance);

        var outcomes = new List<ConsumeOutcome>();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (outcomes.Count < 10 && DateTime.UtcNow < deadline)
        {
            var r = consumer.Consume(TimeSpan.FromMilliseconds(250));
            if (r is not null && !r.IsPartitionEOF) outcomes.Add(await worker.HandleAsync(r));
        }
        consumer.Close();

        Assert.Equal(10, outcomes.Count);
        Assert.Equal(5, outcomes.Count(o => o == ConsumeOutcome.Applied));
        Assert.Equal(5, outcomes.Count(o => o == ConsumeOutcome.Duplicate));

        await using var check = NewDb();
        var live = await check.PayrollShifts.Where(p => !p.IsCancelled).OrderBy(p => p.ShiftId).ToListAsync();
        var shifts = await check.Shifts.OrderBy(s => s.Id).ToListAsync();
        Assert.Equal(shifts.Select(s => (s.Id, s.EmployeeId, s.StartsAt, s.EndsAt)),
                     live.Select(p => (p.ShiftId, p.EmployeeId, p.StartsAt, p.EndsAt)));
        Assert.True((await check.PayrollShifts.SingleAsync(p => p.ShiftId == cancelled)).IsCancelled);
        Assert.Equal(Monday.AddHours(13), live.Single(p => p.ShiftId == moved).StartsAt);
        Assert.Contains(live, p => p.ShiftId == keep);
    }
}
