using ShiftWise.Api.Common;
using ShiftWise.Api.Data;
using ShiftWise.Api.Domain;
using ShiftWise.Api.Services;

namespace ShiftWise.Api.SqlServerTests;

[Collection(SqlServerCollection.Name)]
public class HoursReportProcTests(SqlServerContainer server) : SqlServerTestBase(server)
{
    private User _manager = null!, _alice = null!, _bob = null!, _gone = null!, _carol = null!;

    protected override async Task SeedAsync(AppDbContext db)
    {
        var a = new Company { Name = "A" };
        var b = new Company { Name = "B" };
        _manager = NewUser(a, "Manager", UserRole.Manager);
        _alice = NewUser(a, "Alice");
        _bob = NewUser(a, "Bob");
        _gone = NewUser(a, "Former");
        _gone.IsActive = false;
        _carol = NewUser(b, "Carol");
        db.Users.AddRange(_manager, _alice, _bob, _gone, _carol);
        await db.SaveChangesAsync();
    }

    private async Task AddShiftAsync(User who, DateTime start, DateTime end)
    {
        await using var db = NewDb();
        db.Shifts.Add(new Shift { CompanyId = who.CompanyId, EmployeeId = who.Id, StartsAt = start, EndsAt = end, Position = "Barista" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Report_sums_hours_and_lists_active_people_with_zero_hours()
    {
        var d1 = Monday.AddDays(1);
        await AddShiftAsync(_alice, d1.AddHours(9), d1.AddHours(17));                         // 8h
        await AddShiftAsync(_alice, d1.AddDays(1).AddHours(9), d1.AddDays(1).AddHours(13.5)); // 4.5h
        await AddShiftAsync(_alice, Monday.AddDays(7).AddHours(9), Monday.AddDays(7).AddHours(17)); // starts at 'to': excluded
        await AddShiftAsync(_gone, d1.AddHours(9), d1.AddHours(10));                          // inactive
        await AddShiftAsync(_carol, d1.AddHours(9), d1.AddHours(17));                         // other company

        await using var db = NewDb();
        var rows = await new ReportService(db).HoursAsync(As(_manager), Monday, Monday.AddDays(7));

        Assert.Equal(new[] { "Alice", "Bob", "Manager" }, rows.Select(r => r.EmployeeName));
        var alice = rows.Single(r => r.EmployeeId == _alice.Id);
        Assert.Equal(2, alice.ShiftCount);
        Assert.Equal(12.5, alice.TotalHours);
        Assert.Equal(0, rows.Single(r => r.EmployeeId == _bob.Id).ShiftCount);
    }

    [Fact]
    public async Task Report_matches_a_plain_csharp_calculation_on_random_data()
    {
        var rng = new Random(42);
        var people = new[] { _manager, _alice, _bob };
        var shifts = new List<Shift>();
        for (var i = 0; i < 400; i++)
        {
            var who = people[rng.Next(people.Length)];
            var start = Monday.AddDays(rng.Next(-10, 40)).AddMinutes(rng.Next(0, 24 * 60));
            var end = start.AddMinutes(rng.Next(15, 16 * 60));
            shifts.Add(new Shift { CompanyId = who.CompanyId, EmployeeId = who.Id, StartsAt = start, EndsAt = end, Position = "Cook" });
        }

        await using (var seed = NewDb())
        {
            seed.Shifts.AddRange(shifts);
            await seed.SaveChangesAsync();
        }

        var from = Monday;
        var to = Monday.AddDays(21);
        await using var db = NewDb();
        var rows = await db.HoursReportAsync(_manager.CompanyId, from, to);

        foreach (var person in people)
        {
            var mine = shifts.Where(s => s.EmployeeId == person.Id && s.StartsAt >= from && s.StartsAt < to).ToList();
            var row = rows.Single(r => r.EmployeeId == person.Id);
            Assert.Equal(mine.Count, row.ShiftCount);
            Assert.Equal(Math.Round(mine.Sum(s => (s.EndsAt - s.StartsAt).TotalHours), 2), row.TotalHours);
        }
    }

    [Fact]
    public async Task Bad_range_is_rejected_by_the_procedure_itself()
    {
        await using var db = NewDb();
        var ex = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(
            () => db.HoursReportAsync(_manager.CompanyId, Monday, Monday));
        Assert.Equal(50400, ex.Number);
    }
}
