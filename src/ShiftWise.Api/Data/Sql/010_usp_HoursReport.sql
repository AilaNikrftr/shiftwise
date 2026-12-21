-- Hours per active employee for shifts that start inside [@From, @To).
-- Same result as the LINQ version in ReportService, but the grouping and the
-- date math happen on the server, so only one row per employee comes back.
CREATE OR ALTER PROCEDURE dbo.usp_HoursReport
    @CompanyId int,
    @From      datetime2,
    @To        datetime2
AS
BEGIN
    SET NOCOUNT ON;

    IF @To <= @From
        THROW 50400, N'''to'' must be after ''from''.', 1;

    -- Seeks IX_Shifts_CompanyId_StartsAt. EmployeeId and EndsAt are included
    -- columns on that index, so there are no key lookups into the clustered index.
    WITH totals AS (
        SELECT s.EmployeeId,
               COUNT(*) AS ShiftCount,
               SUM(DATEDIFF_BIG(SECOND, s.StartsAt, s.EndsAt)) AS Seconds
        FROM dbo.Shifts AS s
        WHERE s.CompanyId = @CompanyId
          AND s.StartsAt >= @From
          AND s.StartsAt <  @To
        GROUP BY s.EmployeeId
    )
    SELECT u.Id                                   AS EmployeeId,
           u.FullName                             AS EmployeeName,
           COALESCE(t.ShiftCount, 0)              AS ShiftCount,
           CAST(ROUND(COALESCE(t.Seconds, 0) / 3600.0, 2) AS decimal(10, 2)) AS TotalHours
    FROM dbo.Users AS u
    LEFT JOIN totals AS t ON t.EmployeeId = u.Id
    WHERE u.CompanyId = @CompanyId
      AND u.IsActive = 1
    ORDER BY u.FullName, u.Id;
END
