using System.Text.Json;
using System.Text.Json.Serialization;
using ShiftWise.Api.Domain;

namespace ShiftWise.Api.Events;

public static class ShiftEventTypes
{
    public const string Scheduled = "ShiftScheduled";
    public const string Changed = "ShiftChanged";
    public const string Cancelled = "ShiftCancelled";
}

// What goes on the wire. EventId is the outbox row id; it is filled in by the
// publisher because the database assigns it.
public record ShiftEvent(
    long EventId,
    string Type,
    int ShiftId,
    int CompanyId,
    int EmployeeId,
    DateTime StartsAt,
    DateTime EndsAt,
    DateTime OccurredAt)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    // Throws on anything that isn't a valid event, so the consumer can send it to the DLQ.
    public static ShiftEvent Parse(string json)
    {
        var e = JsonSerializer.Deserialize<ShiftEvent>(json, Json)
            ?? throw new FormatException("Empty event.");
        if (e.EventId <= 0 || e.ShiftId <= 0)
            throw new FormatException("Event is missing its id or shift id.");
        if (e.Type is not (ShiftEventTypes.Scheduled or ShiftEventTypes.Changed or ShiftEventTypes.Cancelled))
            throw new FormatException($"Unknown event type '{e.Type}'.");
        return e;
    }

    public static OutboxMessage ToOutbox(string type, Shift shift, DateTime now) => new()
    {
        ShiftId = shift.Id,
        Type = type,
        OccurredAt = now,
        // EventId is 0 here; the publisher stamps the real id before sending.
        Payload = new ShiftEvent(0, type, shift.Id, shift.CompanyId, shift.EmployeeId,
            shift.StartsAt, shift.EndsAt, now).ToJson()
    };

    public static ShiftEvent FromOutbox(OutboxMessage m) =>
        JsonSerializer.Deserialize<ShiftEvent>(m.Payload, Json)! with { EventId = m.Id };
}
