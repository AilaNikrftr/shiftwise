using Microsoft.EntityFrameworkCore;
using ShiftWise.Api.Contracts;
using ShiftWise.Api.Events;
using ShiftWise.Api.Services;

namespace ShiftWise.Api.Tests;

public class ShiftEventTests : IDisposable
{
    private readonly TestData _data = new();
    private readonly DateTime _day = TestData.Today.AddDays(1);

    [Fact]
    public async Task Service_writes_one_outbox_event_per_change()
    {
        var service = new ShiftService(_data.Db);
        var me = TestData.As(_data.ManagerA);
        var created = await service.CreateAsync(me, new SaveShiftRequest(_data.Alice.Id, _day.AddHours(9), _day.AddHours(17), "Barista", null));
        await service.UpdateAsync(me, created.Id, new SaveShiftRequest(_data.Bob.Id, _day.AddHours(9), _day.AddHours(13), "Barista", null));
        await service.DeleteAsync(me, created.Id);

        var rows = await _data.Db.OutboxMessages.OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(new[] { ShiftEventTypes.Scheduled, ShiftEventTypes.Changed, ShiftEventTypes.Cancelled }, rows.Select(r => r.Type));
        Assert.All(rows, r => Assert.Equal(created.Id, r.ShiftId));

        var changed = ShiftEvent.FromOutbox(rows[1]);
        Assert.Equal(rows[1].Id, changed.EventId);
        Assert.Equal(_data.Bob.Id, changed.EmployeeId);
        Assert.Equal(_day.AddHours(13), changed.EndsAt);
    }

    [Fact]
    public async Task Rejected_change_writes_no_event()
    {
        var service = new ShiftService(_data.Db);
        await Assert.ThrowsAnyAsync<Exception>(() => service.CreateAsync(TestData.As(_data.ManagerA),
            new SaveShiftRequest(_data.Alice.Id, _day.AddHours(17), _day.AddHours(9), "Barista", null)));
        Assert.Empty(_data.Db.OutboxMessages);
    }

    [Fact]
    public void Json_round_trips()
    {
        var e = new ShiftEvent(3, ShiftEventTypes.Changed, 4, 1, 2, _day.AddHours(9), _day.AddHours(17), _day);
        Assert.Equal(e, ShiftEvent.Parse(e.ToJson()));
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("null")]
    [InlineData("""{"eventId":0,"type":"ShiftScheduled","shiftId":4}""")]
    [InlineData("""{"eventId":3,"type":"ShiftExploded","shiftId":4}""")]
    [InlineData("""{"eventId":3,"type":"ShiftScheduled","shiftId":0}""")]
    public void Parse_rejects_bad_messages(string json)
    {
        Assert.ThrowsAny<Exception>(() => ShiftEvent.Parse(json));
    }

    public void Dispose() => _data.Dispose();
}
