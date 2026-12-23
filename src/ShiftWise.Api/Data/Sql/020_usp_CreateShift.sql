-- Inserts a shift only if the employee is free, as one atomic step.
--
-- The C# version checks for an overlap and then inserts. Two managers booking the
-- same person at the same moment can both pass the check and both insert. Here the
-- employee's row is read WITH (UPDLOCK, HOLDLOCK) first, which works as a lock per
-- employee: a second call for the same person waits until the first one commits,
-- then sees its shift. Calls for different employees don't block each other.
--
-- Error numbers: 50400 bad input, 50404 employee not found, 50409 overlap.
CREATE OR ALTER PROCEDURE dbo.usp_CreateShift
    @CompanyId     int,
    @EmployeeId    int,
    @StartsAt      datetime2,
    @EndsAt        datetime2,
    @Position      nvarchar(60),
    @Notes         nvarchar(500) = NULL,
    @MaxShiftHours int = 16,
    @ShiftId       int OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @EndsAt <= @StartsAt
        THROW 50400, N'A shift has to end after it starts.', 1;

    IF DATEDIFF_BIG(SECOND, @StartsAt, @EndsAt) > @MaxShiftHours * 3600
        THROW 50400, N'Shift is longer than the maximum length.', 1;

    BEGIN TRANSACTION;

    IF NOT EXISTS (
        SELECT 1
        FROM dbo.Users WITH (UPDLOCK, HOLDLOCK)
        WHERE Id = @EmployeeId AND CompanyId = @CompanyId AND IsActive = 1)
    BEGIN
        ROLLBACK TRANSACTION;
        THROW 50404, N'Employee not found.', 1;
    END;

    -- Overlap: each range starts before the other ends (back-to-back is fine).
    -- No shift is longer than @MaxShiftHours, so anything that overlaps must start
    -- after @StartsAt - @MaxShiftHours. That extra predicate turns the seek on
    -- IX_Shifts_EmployeeId_StartsAt into a short range instead of the employee's
    -- whole shift history.
    IF EXISTS (
        SELECT 1
        FROM dbo.Shifts
        WHERE EmployeeId = @EmployeeId
          AND StartsAt > DATEADD(HOUR, -@MaxShiftHours, @StartsAt)
          AND StartsAt < @EndsAt
          AND EndsAt   > @StartsAt)
    BEGIN
        ROLLBACK TRANSACTION;
        THROW 50409, N'Employee already has a shift during that time.', 1;
    END;

    INSERT INTO dbo.Shifts (CompanyId, EmployeeId, StartsAt, EndsAt, Position, Notes)
    VALUES (@CompanyId, @EmployeeId, @StartsAt, @EndsAt, @Position, @Notes);

    SET @ShiftId = CAST(SCOPE_IDENTITY() AS int);

    -- Transactional outbox: the event row commits or rolls back with the shift.
    -- Column names match the C# ShiftEvent JSON (camelCase); eventId is stamped
    -- by the publisher from the outbox identity.
    DECLARE @Now datetime2 = SYSUTCDATETIME();
    INSERT INTO dbo.OutboxMessages (ShiftId, Type, Payload, OccurredAt)
    SELECT @ShiftId, N'ShiftScheduled',
           (SELECT CAST(0 AS bigint)  AS eventId,
                   N'ShiftScheduled'  AS [type],
                   @ShiftId           AS shiftId,
                   @CompanyId         AS companyId,
                   @EmployeeId        AS employeeId,
                   @StartsAt          AS startsAt,
                   @EndsAt            AS endsAt,
                   @Now               AS occurredAt
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
           @Now;

    COMMIT TRANSACTION;
END
