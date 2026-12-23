namespace ShiftWise.Api.Events;

public enum ApplyResult
{
    Applied,
    Duplicate, // this event id was applied before
    Stale      // a newer event for the same shift was already applied
}

// Where the consumer writes. Implementations must record the event id and update
// the read model in one transaction, so a crash can't leave one without the other.
public interface IPayrollProjection
{
    Task<ApplyResult> ApplyAsync(ShiftEvent evt, CancellationToken ct = default);
}
