namespace ShiftWise.Api.Domain;

// A shift change waiting to be published to Kafka. Rows are written in the same
// transaction as the change itself (transactional outbox), so an event exists if and
// only if the change committed. OutboxPublisher sends them and sets PublishedAt.
public class OutboxMessage
{
    // Identity column. Also used as the event id and as a per-shift version number:
    // a later change to the same shift always gets a bigger id.
    public long Id { get; set; }

    public int ShiftId { get; set; }
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTime OccurredAt { get; set; }
    public DateTime? PublishedAt { get; set; }
}

// Read model built by the Kafka consumer: one row per live shift, with the hours
// payroll needs. It lags the Shifts table by however long the pipeline takes
// (eventual consistency).
public class PayrollShift
{
    public int ShiftId { get; set; }
    public int CompanyId { get; set; }
    public int EmployeeId { get; set; }
    public DateTime StartsAt { get; set; }
    public DateTime EndsAt { get; set; }
    public bool IsCancelled { get; set; }

    // Outbox id of the last event applied to this row. Older events are ignored.
    public long LastEventId { get; set; }
}

// Ids of events the consumer has already applied. Kafka delivers at least once,
// so the same event can arrive twice; this table makes applying it a no-op.
public class ProcessedEvent
{
    public long EventId { get; set; }
    public DateTime ProcessedAt { get; set; }
}
