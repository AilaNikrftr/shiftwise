using Microsoft.EntityFrameworkCore;
using ShiftWise.Api.Data;
using ShiftWise.Api.Domain;

namespace ShiftWise.Api.Events;

// SQL Server read model. The ProcessedEvents insert and the PayrollShifts upsert
// share one transaction: either both happen or neither does.
public sealed class SqlPayrollProjection(AppDbContext db, TimeProvider clock) : IPayrollProjection
{
    // The app enables EF's retry-on-failure strategy, which only allows a hand-made
    // transaction inside the strategy, so the whole unit is retried together.
    public Task<ApplyResult> ApplyAsync(ShiftEvent evt, CancellationToken ct = default) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(() => ApplyOnceAsync(evt, ct));

    private async Task<ApplyResult> ApplyOnceAsync(ShiftEvent evt, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Primary key on EventId: a second delivery fails here and we report Duplicate.
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO dbo.ProcessedEvents (EventId, ProcessedAt)
            SELECT {evt.EventId}, {clock.GetUtcNow().UtcDateTime}
            WHERE NOT EXISTS (SELECT 1 FROM dbo.ProcessedEvents WITH (UPDLOCK, HOLDLOCK) WHERE EventId = {evt.EventId})", ct);
        if (inserted == 0)
        {
            await tx.RollbackAsync(ct);
            return ApplyResult.Duplicate;
        }

        var row = await db.PayrollShifts.SingleOrDefaultAsync(p => p.ShiftId == evt.ShiftId, ct);
        if (row is not null && row.LastEventId > evt.EventId)
        {
            // Keep the id so a redelivery is still a Duplicate, but don't touch the row.
            await tx.CommitAsync(ct);
            return ApplyResult.Stale;
        }

        if (row is null)
        {
            row = new PayrollShift { ShiftId = evt.ShiftId };
            db.PayrollShifts.Add(row);
        }

        row.CompanyId = evt.CompanyId;
        row.EmployeeId = evt.EmployeeId;
        row.StartsAt = evt.StartsAt;
        row.EndsAt = evt.EndsAt;
        row.IsCancelled = evt.Type == ShiftEventTypes.Cancelled;
        row.LastEventId = evt.EventId;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ApplyResult.Applied;
    }
}
