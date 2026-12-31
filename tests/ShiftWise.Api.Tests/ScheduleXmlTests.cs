using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Microsoft.EntityFrameworkCore;
using ShiftWise.Api.Common;
using ShiftWise.Api.Services;
using ShiftWise.Api.Xml;

namespace ShiftWise.Api.Tests;

public class ScheduleXmlTests : IDisposable
{
    private readonly TestData _data = new();
    private readonly ScheduleXmlImporter _importer;
    private static readonly DateTime Day = TestData.Today.AddDays(1);

    public ScheduleXmlTests()
    {
        _importer = new ScheduleXmlImporter(_data.Db);
    }

    private static string Doc(params string[] shifts) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
        "<schedule xmlns=\"urn:shiftwise:schedule:v1\">\n" +
        string.Join("\n", shifts) +
        "\n</schedule>";

    private static string ShiftXml(string email, string start, string end, string position = "Barista", string? notes = null) =>
        $"  <shift><employeeEmail>{email}</employeeEmail><start>{start}</start><end>{end}</end>" +
        $"<position>{position}</position>{(notes is null ? "" : $"<notes>{notes}</notes>")}</shift>";

    private static Stream Utf8(string s) => new MemoryStream(Encoding.UTF8.GetBytes(s));

    private Task<ImportResult> Import(string xml, bool dryRun = false) =>
        _importer.ImportAsync(TestData.As(_data.ManagerA), Utf8(xml), dryRun);

    [Fact]
    public async Task Valid_file_adds_every_shift()
    {
        var xml = Doc(
            ShiftXml("alice@test.dev", "2030-03-05T09:00:00", "2030-03-05T17:00:00", notes: "Opening"),
            ShiftXml("BOB@test.dev", "2030-03-05T12:00:00", "2030-03-05T20:00:00", "Cashier"),
            ShiftXml("alice@test.dev", "2030-03-05T17:00:00", "2030-03-05T21:00:00")); // back-to-back is fine

        var result = await Import(xml);

        Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => e.Message)));
        Assert.True(result.Applied);
        Assert.Equal(3, result.ShiftCount);

        var saved = await _data.Db.Shifts.OrderBy(s => s.StartsAt).ThenBy(s => s.EmployeeId).ToListAsync();
        Assert.Equal(3, saved.Count);
        Assert.Equal(2, saved.Count(s => s.EmployeeId == _data.Alice.Id));
        Assert.Equal("Cashier", saved.Single(s => s.EmployeeId == _data.Bob.Id).Position);
        Assert.Equal("Opening", saved.First(s => s.EmployeeId == _data.Alice.Id).Notes);
        Assert.All(saved, s => Assert.Equal(_data.ManagerA.CompanyId, s.CompanyId));
    }

    [Fact]
    public async Task Schema_errors_are_reported_with_line_numbers_and_nothing_is_saved()
    {
        var xml = Doc(
            ShiftXml("alice@test.dev", "2030-03-05T09:00:00", "2030-03-05T17:00:00"),
            "  <shift><employeeEmail>bob@test.dev</employeeEmail><start>2030-03-05T09:00:00</start><end>2030-03-05T17:00:00</end></shift>",
            ShiftXml("bob@test.dev", "next tuesday", "2030-03-06T17:00:00"));

        var result = await Import(xml);

        Assert.False(result.Applied);
        Assert.Contains(result.Errors, e => e.Line == 4 && e.Message.Contains("position"));
        Assert.Contains(result.Errors, e => e.Line == 5 && e.Message.Contains("start"));
        Assert.Empty(_data.Db.Shifts);
    }

    [Theory]
    [InlineData("2030-03-05T09:00:00Z")]
    [InlineData("2030-03-05T09:00:00-06:00")]
    [InlineData("2030-03-05T09:00")]
    public async Task Times_with_an_offset_or_without_seconds_are_rejected(string start)
    {
        var result = await Import(Doc(ShiftXml("alice@test.dev", start, "2030-03-05T17:00:00")));

        Assert.False(result.Ok);
        Assert.Equal(3, result.Errors.Single().Line);
        Assert.Empty(_data.Db.Shifts);
    }

    [Fact]
    public async Task Unknown_and_other_company_employees_are_rejected()
    {
        var xml = Doc(
            ShiftXml("nobody@test.dev", "2030-03-05T09:00:00", "2030-03-05T17:00:00"),
            ShiftXml("carol@test.dev", "2030-03-05T09:00:00", "2030-03-05T17:00:00"), // company B
            ShiftXml("alice@test.dev", "2030-03-05T09:00:00", "2030-03-05T17:00:00"));

        var result = await Import(xml);

        Assert.Equal([3, 4], result.Errors.Select(e => e.Line));
        Assert.All(result.Errors, e => Assert.Contains("No active employee", e.Message));
        Assert.Empty(_data.Db.Shifts); // the valid Alice row is not saved either
    }

    [Fact]
    public async Task Business_rules_the_schema_cannot_express_are_checked()
    {
        var xml = Doc(
            ShiftXml("alice@test.dev", "2030-03-05T17:00:00", "2030-03-05T09:00:00"),
            ShiftXml("bob@test.dev", "2030-03-05T00:00:00", "2030-03-05T18:00:00"));

        var result = await Import(xml);

        Assert.Contains(result.Errors, e => e.Line == 3 && e.Message.Contains("end after it starts"));
        Assert.Contains(result.Errors, e => e.Line == 4 && e.Message.Contains($"{ShiftService.MaxShiftLength.TotalHours} hours"));
    }

    [Fact]
    public async Task Overlaps_inside_the_file_point_at_both_lines()
    {
        var xml = Doc(
            ShiftXml("alice@test.dev", "2030-03-05T09:00:00", "2030-03-05T17:00:00"),
            ShiftXml("bob@test.dev", "2030-03-05T09:00:00", "2030-03-05T17:00:00"),
            ShiftXml("alice@test.dev", "2030-03-05T16:00:00", "2030-03-05T20:00:00"));

        var result = await Import(xml);

        var error = Assert.Single(result.Errors);
        Assert.Equal(5, error.Line);
        Assert.Contains("line 3", error.Message);
        Assert.Empty(_data.Db.Shifts);
    }

    [Fact]
    public async Task A_long_shift_hides_no_overlap_behind_a_short_one()
    {
        // 09-21, then 10-11 (overlaps), then 12-13 (still inside 09-21 even though it is after 10-11).
        var xml = Doc(
            ShiftXml("alice@test.dev", "2030-03-05T09:00:00", "2030-03-05T21:00:00"),
            ShiftXml("alice@test.dev", "2030-03-05T10:00:00", "2030-03-05T11:00:00"),
            ShiftXml("alice@test.dev", "2030-03-05T12:00:00", "2030-03-05T13:00:00"));

        var result = await Import(xml);

        Assert.Equal([4, 5], result.Errors.Select(e => e.Line));
    }

    [Fact]
    public async Task Overlaps_with_shifts_already_in_the_database_are_rejected()
    {
        _data.AddShift(_data.Alice, Day.AddHours(9), Day.AddHours(17));

        var result = await Import(Doc(ShiftXml("alice@test.dev", "2030-03-05T16:00:00", "2030-03-05T20:00:00")));

        var error = Assert.Single(result.Errors);
        Assert.Contains("already has a shift", error.Message);
        Assert.Single(_data.Db.Shifts);
    }

    [Fact]
    public async Task Dry_run_checks_everything_but_saves_nothing()
    {
        var result = await Import(Doc(ShiftXml("alice@test.dev", "2030-03-05T09:00:00", "2030-03-05T17:00:00")), dryRun: true);

        Assert.True(result.Ok);
        Assert.False(result.Applied);
        Assert.Equal(1, result.ShiftCount);
        Assert.Empty(_data.Db.Shifts);
    }

    [Fact]
    public async Task Doctype_and_external_entities_are_refused()
    {
        var secret = Path.GetTempFileName();
        await File.WriteAllTextAsync(secret, "TOP-SECRET");
        try
        {
            var xml =
                "<?xml version=\"1.0\"?>\n" +
                $"<!DOCTYPE schedule [<!ENTITY x SYSTEM \"file://{secret}\">]>\n" +
                "<schedule xmlns=\"urn:shiftwise:schedule:v1\">\n" +
                ShiftXml("alice@test.dev", "2030-03-05T09:00:00", "2030-03-05T17:00:00", notes: "&x;") +
                "\n</schedule>";

            var result = await Import(xml);

            var error = Assert.Single(result.Errors);
            Assert.Contains("DTD", error.Message);
            Assert.DoesNotContain(result.Errors, e => e.Message.Contains("TOP-SECRET"));
            Assert.Empty(_data.Db.Shifts);
        }
        finally
        {
            File.Delete(secret);
        }
    }

    [Fact]
    public async Task Malformed_xml_is_reported_not_thrown()
    {
        var result = await Import("<schedule xmlns=\"urn:shiftwise:schedule:v1\">\n  <shift>\n</schedule>");

        var error = Assert.Single(result.Errors);
        Assert.Equal(3, error.Line);
    }

    [Fact]
    public async Task Wrong_root_or_namespace_is_rejected()
    {
        var result = await Import("<schedule><shift/></schedule>");

        Assert.Contains("urn:shiftwise:schedule:v1", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task Employees_cannot_import()
    {
        var ex = await Assert.ThrowsAsync<AppException>(() =>
            _importer.ImportAsync(TestData.As(_data.Alice), Utf8(Doc()), dryRun: false));

        Assert.Equal(403, ex.StatusCode);
    }

    [Fact]
    public async Task Export_is_schema_valid_escapes_text_and_round_trips()
    {
        _data.AddShift(_data.Alice, Day.AddHours(9), Day.AddHours(17), "Front & back <bar>");
        var withNotes = _data.AddShift(_data.Bob, Day.AddHours(12), Day.AddHours(20).AddMinutes(30));
        withNotes.Notes = "Cover for \"Sam\" & close";
        await _data.Db.SaveChangesAsync();
        _data.AddShift(_data.Carol, Day.AddHours(9), Day.AddHours(17)); // other company, must not leak

        var shifts = await new ShiftService(_data.Db).ListAsync(TestData.As(_data.ManagerA), TestData.Today, TestData.Today.AddDays(7));
        var emails = await _data.Db.Users.ToDictionaryAsync(u => u.Id, u => u.Email);

        using var buffer = new MemoryStream();
        await ScheduleXmlExporter.WriteAsync(buffer, shifts, emails, TestData.Today, TestData.Today.AddDays(7));
        var xml = Encoding.UTF8.GetString(buffer.ToArray());

        // Valid against the same XSD the importer uses.
        var doc = XDocument.Parse(xml, LoadOptions.SetLineInfo);
        var schemaErrors = new List<string>();
        doc.Validate(ScheduleSchema.Schemas, (_, e) => schemaErrors.Add(e.Message));
        Assert.Empty(schemaErrors);

        Assert.Contains("Front &amp; back &lt;bar&gt;", xml);
        Assert.DoesNotContain("carol", xml);
        Assert.Contains("from=\"2030-03-04T00:00:00\"", xml);

        // Import the export into a fresh company database with the same people: same shifts come out.
        using var other = new TestData();
        var result = await new ScheduleXmlImporter(other.Db).ImportAsync(TestData.As(other.ManagerA), Utf8(xml), dryRun: false);
        Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => e.Message)));

        var imported = await other.Db.Shifts.Include(s => s.Employee).OrderBy(s => s.StartsAt).ToListAsync();
        Assert.Equal(
            shifts.Select(s => (s.EmployeeName, s.StartsAt, s.EndsAt, s.Position, s.Notes)),
            imported.Select(s => (s.Employee!.FullName, s.StartsAt, s.EndsAt, s.Position, s.Notes)));
    }

    [Fact]
    public async Task Large_file_streams_through()
    {
        var rows = Enumerable.Range(0, 2000).Select(i =>
        {
            var start = Day.AddDays(i / 2).AddHours(i % 2 == 0 ? 6 : 14);
            return ShiftXml(i % 2 == 0 ? "alice@test.dev" : "bob@test.dev",
                XmlConvert.ToString(start, "yyyy-MM-dd'T'HH:mm:ss"),
                XmlConvert.ToString(start.AddHours(8), "yyyy-MM-dd'T'HH:mm:ss"));
        });

        var result = await Import(Doc(rows.ToArray()));

        Assert.True(result.Ok, string.Join("; ", result.Errors.Take(3).Select(e => e.Message)));
        Assert.Equal(2000, await _data.Db.Shifts.CountAsync());
    }

    public void Dispose() => _data.Dispose();
}
