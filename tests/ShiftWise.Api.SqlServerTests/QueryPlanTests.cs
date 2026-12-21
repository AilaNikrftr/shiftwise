using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using ShiftWise.Api.Data;
using ShiftWise.Api.Domain;
using Xunit.Abstractions;

namespace ShiftWise.Api.SqlServerTests;

// Performance checks against real execution plans, on 100,000 shifts across 50 companies.
// They pin down the tuning work so a later schema change that drops an index (or adds a
// key lookup) fails CI instead of quietly getting slower.
[Collection(SqlServerCollection.Name)]
public class QueryPlanTests(SqlServerContainer server, ITestOutputHelper output) : SqlServerTestBase(server)
{
    private static readonly XNamespace Sp = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
    private const int Companies = 50, PeoplePerCompany = 10, ShiftCount = 100_000;

    private int _companyId, _employeeId;

    protected override async Task SeedAsync(AppDbContext db)
    {
        for (var c = 0; c < Companies; c++)
        {
            var company = new Company { Name = $"Company {c}" };
            for (var p = 0; p < PeoplePerCompany; p++)
            {
                db.Users.Add(NewUser(company, $"Person {c}-{p}"));
            }
        }
        await db.SaveChangesAsync();

        var first = db.Users.OrderBy(u => u.Id).First();
        _companyId = first.CompanyId;
        _employeeId = first.Id;

        // Set-based load: each employee gets one 8-hour shift every ~2.5 days,
        // spread over about 18 months, so no shifts overlap.
        await ExecAsync($"""
            WITH n AS (
                SELECT TOP ({ShiftCount}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i
                FROM sys.all_objects a CROSS JOIN sys.all_objects b),
            u AS (
                SELECT Id, CompanyId, ROW_NUMBER() OVER (ORDER BY Id) - 1 AS k, COUNT(*) OVER () AS total
                FROM dbo.Users)
            INSERT INTO dbo.Shifts (CompanyId, EmployeeId, StartsAt, EndsAt, Position)
            SELECT u.CompanyId, u.Id,
                   DATEADD(HOUR, (n.i / u.total) * 60 + 9, '2029-01-01'),
                   DATEADD(HOUR, (n.i / u.total) * 60 + 17, '2029-01-01'),
                   N'Barista'
            FROM n JOIN u ON u.k = n.i % u.total;
            UPDATE STATISTICS dbo.Shifts WITH FULLSCAN;
            """);
    }

    [Fact]
    public async Task Hours_report_seeks_the_covering_index_with_no_key_lookups()
    {
        var plan = await CapturePlanAsync(
            "EXEC dbo.usp_HoursReport @CompanyId = @c, @From = '2029-03-01', @To = '2029-04-01'",
            new SqlParameter("@c", _companyId));

        var shiftOps = ShiftsAccess(plan);
        Assert.Contains(shiftOps, op => op.PhysicalOp == "Index Seek" && op.Index == "[IX_Shifts_CompanyId_StartsAt]");
        Assert.DoesNotContain(shiftOps, op => op.Lookup);
        Assert.DoesNotContain(shiftOps, op => op.PhysicalOp is "Clustered Index Scan" or "Table Scan" or "Index Scan");
    }

    [Fact]
    public async Task Overlap_check_is_a_bounded_range_seek_on_the_employee_index()
    {
        var plan = await CapturePlanAsync("""
            DECLARE @id int;
            EXEC dbo.usp_CreateShift @CompanyId = @c, @EmployeeId = @e,
                 @StartsAt = '2031-06-01T09:00:00', @EndsAt = '2031-06-01T17:00:00',
                 @Position = N'Barista', @ShiftId = @id OUTPUT;
            """,
            new SqlParameter("@c", _companyId), new SqlParameter("@e", _employeeId));

        var seek = plan.Descendants(Sp + "IndexScan")
            .Where(s => s.Element(Sp + "Object")?.Attribute("Index")?.Value == "[IX_Shifts_EmployeeId_StartsAt]")
            .ToList();
        Assert.NotEmpty(seek);

        // Both ends of the StartsAt range are in the seek, not left as a residual filter:
        // EmployeeId = @e AND StartsAt > @StartsAt - 16h AND StartsAt < @EndsAt.
        var ranges = seek.SelectMany(s => s.Descendants(Sp + "SeekKeys")).ToList();
        Assert.Contains(ranges, r => r.Element(Sp + "StartRange") != null && r.Element(Sp + "EndRange") != null);
        Assert.DoesNotContain(ShiftsAccess(plan), op => op.Lookup || op.PhysicalOp is "Clustered Index Scan" or "Table Scan");
    }

    [Fact]
    public async Task Covering_index_reads_far_fewer_pages_than_a_clustered_scan()
    {
        var tuned = await LogicalReadsOnShiftsAsync(
            "EXEC dbo.usp_HoursReport @CompanyId = @c, @From = '2029-03-01', @To = '2029-04-01'");

        // Same aggregate, forced onto the clustered index: what the query costs
        // without IX_Shifts_CompanyId_StartsAt.
        var baseline = await LogicalReadsOnShiftsAsync("""
            SELECT s.EmployeeId, COUNT(*), SUM(DATEDIFF_BIG(SECOND, s.StartsAt, s.EndsAt))
            FROM dbo.Shifts AS s WITH (INDEX(1))
            WHERE s.CompanyId = @c AND s.StartsAt >= '2029-03-01' AND s.StartsAt < '2029-04-01'
            GROUP BY s.EmployeeId;
            """);

        output.WriteLine($"Shifts logical reads, one company-month of {ShiftCount:N0} rows: covering seek = {tuned}, clustered scan = {baseline}");
        Assert.True(tuned * 10 < baseline, $"expected at least 10x fewer reads, got {tuned} vs {baseline}");
    }

    // --- helpers -------------------------------------------------------------

    private record ShiftOp(string PhysicalOp, string? Index, bool Lookup);

    private static List<ShiftOp> ShiftsAccess(XElement plan) =>
        plan.Descendants(Sp + "RelOp")
            .Select(op => (op, scan: op.Elements().FirstOrDefault(e => e.Name == Sp + "IndexScan" || e.Name == Sp + "TableScan")))
            .Where(x => x.scan?.Element(Sp + "Object")?.Attribute("Table")?.Value == "[Shifts]")
            .Select(x => new ShiftOp(
                x.op.Attribute("PhysicalOp")!.Value,
                x.scan!.Element(Sp + "Object")?.Attribute("Index")?.Value,
                x.scan.Attribute("Lookup")?.Value is "1" or "true"))
            .ToList();

    private async Task<XElement> CapturePlanAsync(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new SqlCommand($"SET STATISTICS XML ON;\n{sql}\nSET STATISTICS XML OFF;", connection);
        cmd.Parameters.AddRange(parameters);

        var plans = new XElement("plans");
        await using var reader = await cmd.ExecuteReaderAsync();
        do
        {
            var isPlan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.OrdinalIgnoreCase);
            while (await reader.ReadAsync())
            {
                if (isPlan)
                {
                    plans.Add(XElement.Parse(reader.GetString(0)));
                }
            }
        } while (await reader.NextResultAsync());

        Assert.NotEmpty(plans.Elements());
        return plans;
    }

    private async Task<long> LogicalReadsOnShiftsAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await connection.OpenAsync();

        await using (var warm = new SqlCommand(sql, connection))
        {
            warm.Parameters.AddWithValue("@c", _companyId);
            await warm.ExecuteNonQueryAsync(); // warm the buffer pool so we compare logical reads only
        }

        messages.Clear();
        await using var cmd = new SqlCommand($"SET STATISTICS IO ON;\n{sql}\nSET STATISTICS IO OFF;", connection);
        cmd.Parameters.AddWithValue("@c", _companyId);
        await cmd.ExecuteNonQueryAsync();

        return messages
            .SelectMany(m => m.Split('\n'))
            .Select(line => Regex.Match(line, @"Table 'Shifts'\. Scan count \d+, logical reads (\d+)"))
            .Where(m => m.Success)
            .Sum(m => long.Parse(m.Groups[1].Value));
    }

    private async Task ExecAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new SqlCommand(sql, connection) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync();
    }
}
