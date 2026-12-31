using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Microsoft.EntityFrameworkCore;
using ShiftWise.Api.Auth;
using ShiftWise.Api.Data;
using ShiftWise.Api.Domain;
using ShiftWise.Api.Services;

namespace ShiftWise.Api.Xml;

public record ImportError(int Line, int Column, string Message);

public record ImportResult(bool Applied, bool DryRun, int ShiftCount, IReadOnlyList<ImportError> Errors)
{
    public bool Ok => Errors.Count == 0;
}

// Reads a <schedule> document (see schedule.xsd) and adds its shifts in one go.
//
// Three passes, and nothing is written unless all of them pass:
//   1. Parse + XSD validation while streaming (XmlReader), collecting every error with its line number.
//   2. Business rules the schema can't express: known employee in this company, end after start,
//      max shift length, no overlaps inside the file or with shifts already in the database.
//   3. One SaveChanges for the whole batch, so a bad row never leaves half a schedule behind.
public class ScheduleXmlImporter(AppDbContext db)
{
    public const long MaxDocumentChars = 4_000_000;
    private const int MaxErrors = 100;

    private record Row(int Line, int Column, string Email, DateTime Start, DateTime End, string Position, string? Notes);

    public async Task<ImportResult> ImportAsync(CurrentUser me, Stream xml, bool dryRun, CancellationToken ct = default)
    {
        me.RequireManager();

        var errors = new List<ImportError>();
        var rows = Parse(xml, errors);

        if (errors.Count == 0)
        {
            await CheckRulesAsync(me, rows, errors, ct);
        }

        if (errors.Count > 0)
        {
            return new ImportResult(false, dryRun, rows.Count, errors.Take(MaxErrors).ToList());
        }

        if (!dryRun)
        {
            var employees = await EmployeesByEmailAsync(me, rows, ct);
            db.Shifts.AddRange(rows.Select(r => new Shift
            {
                CompanyId = me.CompanyId,
                EmployeeId = employees[Key(r.Email)].Id,
                StartsAt = r.Start,
                EndsAt = r.End,
                Position = r.Position.Trim(),
                Notes = string.IsNullOrWhiteSpace(r.Notes) ? null : r.Notes.Trim()
            }));
            await db.SaveChangesAsync(ct);
        }

        return new ImportResult(!dryRun, dryRun, rows.Count, []);
    }

    private static List<Row> Parse(Stream xml, List<ImportError> errors)
    {
        var rows = new List<Row>();

        var settings = new XmlReaderSettings
        {
            // No DTDs means no entity expansion (billion laughs) and no external entities (XXE).
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxDocumentChars,
            ValidationType = ValidationType.Schema,
            Schemas = ScheduleSchema.Schemas,
            ValidationFlags = XmlSchemaValidationFlags.ReportValidationWarnings,
            IgnoreComments = true,
            IgnoreWhitespace = true
        };
        settings.ValidationEventHandler += (_, e) =>
        {
            if (errors.Count < MaxErrors)
            {
                errors.Add(new ImportError(e.Exception.LineNumber, e.Exception.LinePosition, e.Message));
            }
        };

        XNamespace ns = ScheduleSchema.Namespace;

        try
        {
            using var reader = XmlReader.Create(xml, settings);
            var lineInfo = (IXmlLineInfo)reader;

            reader.MoveToContent();
            if (reader.NamespaceURI != ScheduleSchema.Namespace || reader.LocalName != "schedule")
            {
                // The validator also warns that the element isn't declared; one clear message is enough.
                errors.Clear();
                errors.Add(new ImportError(lineInfo.LineNumber, lineInfo.LinePosition,
                    $"Root element must be <schedule xmlns=\"{ScheduleSchema.Namespace}\">."));
                return rows;
            }

            reader.Read();
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "shift" && reader.NamespaceURI == ScheduleSchema.Namespace)
                {
                    int line = lineInfo.LineNumber, column = lineInfo.LinePosition;
                    // ReadFrom consumes just this <shift> element, so memory stays flat for big files.
                    var el = (XElement)XNode.ReadFrom(reader);

                    if (errors.Count == 0 && TryRow(el, ns, line, column, out var row))
                    {
                        rows.Add(row);
                    }
                }
                else
                {
                    reader.Read();
                }
            }
        }
        catch (XmlException ex)
        {
            errors.Add(new ImportError(ex.LineNumber, ex.LinePosition, ex.Message));
        }

        return rows;
    }

    private static bool TryRow(XElement el, XNamespace ns, int line, int column, out Row row)
    {
        row = null!;
        var email = (string?)el.Element(ns + "employeeEmail");
        var start = (string?)el.Element(ns + "start");
        var end = (string?)el.Element(ns + "end");
        var position = (string?)el.Element(ns + "position");
        if (email is null || start is null || end is null || position is null)
        {
            return false; // the schema already reported it
        }

        row = new Row(line, column, email.Trim(),
            XmlConvert.ToDateTime(start, XmlDateTimeSerializationMode.Unspecified),
            XmlConvert.ToDateTime(end, XmlDateTimeSerializationMode.Unspecified),
            position, (string?)el.Element(ns + "notes"));
        return true;
    }

    private async Task CheckRulesAsync(CurrentUser me, List<Row> rows, List<ImportError> errors, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var employees = await EmployeesByEmailAsync(me, rows, ct);
        var valid = new List<(Row Row, User Employee)>();

        foreach (var r in rows)
        {
            var problem = r switch
            {
                _ when !employees.ContainsKey(Key(r.Email)) => $"No active employee with email '{r.Email}' in this company.",
                _ when r.End <= r.Start => "A shift has to end after it starts.",
                _ when r.End - r.Start > ShiftService.MaxShiftLength =>
                    $"Shifts can't be longer than {ShiftService.MaxShiftLength.TotalHours} hours.",
                _ => null
            };

            if (problem is null)
            {
                valid.Add((r, employees[Key(r.Email)]));
            }
            else
            {
                errors.Add(new ImportError(r.Line, r.Column, problem));
            }
        }

        if (valid.Count == 0)
        {
            return;
        }

        // One query for every existing shift that could clash, instead of one query per row.
        var ids = valid.Select(v => v.Employee.Id).Distinct().ToList();
        var minStart = valid.Min(v => v.Row.Start);
        var maxEnd = valid.Max(v => v.Row.End);
        var existing = await db.Shifts
            .Where(s => s.CompanyId == me.CompanyId && ids.Contains(s.EmployeeId) && s.StartsAt < maxEnd && s.EndsAt > minStart)
            .Select(s => new { s.EmployeeId, s.StartsAt, s.EndsAt })
            .ToListAsync(ct);

        foreach (var group in valid.GroupBy(v => v.Employee.Id))
        {
            var name = group.First().Employee.FullName;
            Row? previous = null;

            // Sorted by start, a row overlaps another row in the file exactly when it starts before the latest end so far.
            foreach (var (r, _) in group.OrderBy(v => v.Row.Start).ThenBy(v => v.Row.Line))
            {
                if (previous is not null && r.Start < previous.End)
                {
                    errors.Add(new ImportError(r.Line, r.Column,
                        $"{name} has two shifts in this file that overlap (the other one is on line {previous.Line})."));
                }
                else if (existing.Any(s => s.EmployeeId == group.Key && s.StartsAt < r.End && s.EndsAt > r.Start))
                {
                    errors.Add(new ImportError(r.Line, r.Column, $"{name} already has a shift during that time."));
                }

                if (previous is null || r.End > previous.End)
                {
                    previous = r;
                }
            }
        }

        errors.Sort((a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Column.CompareTo(b.Column));
    }

    private async Task<Dictionary<string, User>> EmployeesByEmailAsync(CurrentUser me, List<Row> rows, CancellationToken ct)
    {
        var emails = rows.Select(r => Key(r.Email)).Distinct().ToList();
        var users = await db.Users
            .Where(u => u.CompanyId == me.CompanyId && u.IsActive && emails.Contains(u.Email.ToLower()))
            .ToListAsync(ct);
        return users.ToDictionary(u => Key(u.Email));
    }

    private static string Key(string email) => email.Trim().ToLowerInvariant();
}
