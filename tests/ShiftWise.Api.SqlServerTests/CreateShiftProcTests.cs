using ShiftWise.Api.Common;
using ShiftWise.Api.Contracts;
using ShiftWise.Api.Data;
using ShiftWise.Api.Domain;
using ShiftWise.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace ShiftWise.Api.SqlServerTests;

[Collection(SqlServerCollection.Name)]
public class CreateShiftProcTests(SqlServerContainer server) : SqlServerTestBase(server)
{
    private User _manager = null!, _alice = null!, _bob = null!, _carol = null!;

    protected override async Task SeedAsync(AppDbContext db)
    {
        var a = new Company { Name = "A" };
        var b = new Company { Name = "B" };
        _manager = NewUser(a, "Manager", UserRole.Manager);
        _alice = NewUser(a, "Alice");
        _bob = NewUser(a, "Bob");
        _carol = NewUser(b, "Carol");
        db.Users.AddRange(_manager, _alice, _bob, _carol);
        await db.SaveChangesAsync();
    }

    private Task<int> CreateAsync(AppDbContext db, User who, DateTime start, DateTime end, int companyId = 0) =>
        db.CreateShiftAsync(companyId == 0 ? who.CompanyId : companyId, who.Id, start, end, "Barista", null, 16);

    [Fact]
    public async Task Inserts_and_returns_the_new_id()
    {
        await using var db = NewDb();
        var id = await CreateAsync(db, _alice, Monday.AddHours(9), Monday.AddHours(17));

        var saved = await db.Shifts.SingleAsync(s => s.Id == id);
        Assert.Equal(_alice.Id, saved.EmployeeId);
        Assert.Equal(Monday.AddHours(17), saved.EndsAt);
    }

    [Fact]
    public async Task Overlap_is_rejected_but_back_to_back_is_allowed()
    {
        await using var db = NewDb();
        await CreateAsync(db, _alice, Monday.AddHours(9), Monday.AddHours(15));

        var conflict = await Assert.ThrowsAsync<AppException>(
            () => CreateAsync(db, _alice, Monday.AddHours(14), Monday.AddHours(18)));
        Assert.Equal(409, conflict.StatusCode);

        await CreateAsync(db, _alice, Monday.AddHours(15), Monday.AddHours(20)); // back-to-back
        await CreateAsync(db, _bob, Monday.AddHours(9), Monday.AddHours(15));    // someone else
        Assert.Equal(3, await db.Shifts.CountAsync());
    }

    [Fact]
    public async Task Long_shift_that_started_the_day_before_still_counts_as_an_overlap()
    {
        // Checks the "StartsAt > @StartsAt - @MaxShiftHours" range bound doesn't cut off real overlaps.
        await using var db = NewDb();
        await CreateAsync(db, _alice, Monday.AddHours(-15), Monday.AddHours(1)); // 16h, ends 01:00

        var ex = await Assert.ThrowsAsync<AppException>(
            () => CreateAsync(db, _alice, Monday.AddMinutes(30), Monday.AddHours(8)));
        Assert.Equal(409, ex.StatusCode);
    }

    [Fact]
    public async Task Bad_input_and_other_companies_employees_are_rejected()
    {
        await using var db = NewDb();

        var backwards = await Assert.ThrowsAsync<AppException>(() => CreateAsync(db, _alice, Monday.AddHours(9), Monday.AddHours(8)));
        Assert.Equal(400, backwards.StatusCode);

        var tooLong = await Assert.ThrowsAsync<AppException>(() => CreateAsync(db, _alice, Monday, Monday.AddHours(17)));
        Assert.Equal(400, tooLong.StatusCode);

        var otherCompany = await Assert.ThrowsAsync<AppException>(
            () => CreateAsync(db, _carol, Monday.AddHours(9), Monday.AddHours(17), companyId: _manager.CompanyId));
        Assert.Equal(404, otherCompany.StatusCode);

        Assert.Equal(0, await db.Shifts.CountAsync());
    }

    [Fact]
    public async Task Concurrent_requests_for_the_same_person_book_exactly_one_shift()
    {
        // 25 managers try to give Alice an overlapping shift at the same moment, each on
        // its own connection, through the real ShiftService.
        const int attempts = 25;
        var gate = new TaskCompletionSource();

        var tasks = Enumerable.Range(0, attempts).Select(async i =>
        {
            await using var db = NewDb();
            var service = new ShiftService(db);
            var request = new SaveShiftRequest(_alice.Id, Monday.AddHours(9).AddMinutes(i), Monday.AddHours(17), "Barista", null);
            await gate.Task;
            try
            {
                await service.CreateAsync(As(_manager), request);
                return true;
            }
            catch (AppException ex) when (ex.StatusCode == 409)
            {
                return false;
            }
        }).ToList();

        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, results.Count(ok => ok));
        await using var check = NewDb();
        Assert.Equal(1, await check.Shifts.CountAsync(s => s.EmployeeId == _alice.Id));
    }
}
