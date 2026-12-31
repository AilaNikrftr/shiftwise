using System.Text;
using System.Xml;
using ShiftWise.Api.Contracts;

namespace ShiftWise.Api.Xml;

// Writes shifts in the same format the importer reads (schedule.xsd), so a week can be
// exported, edited in another tool and imported again.
public static class ScheduleXmlExporter
{
    public static async Task WriteAsync(Stream output, IEnumerable<ShiftDto> shifts, IReadOnlyDictionary<int, string> emails,
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        var settings = new XmlWriterSettings
        {
            Async = true,
            Indent = true,
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };

        await using var w = XmlWriter.Create(output, settings);
        await w.WriteStartDocumentAsync();
        await w.WriteStartElementAsync(null, "schedule", ScheduleSchema.Namespace);
        await w.WriteAttributeStringAsync(null, "from", null, Local(from));
        await w.WriteAttributeStringAsync(null, "to", null, Local(to));

        foreach (var s in shifts)
        {
            ct.ThrowIfCancellationRequested();
            await w.WriteStartElementAsync(null, "shift", ScheduleSchema.Namespace);
            // XmlWriter escapes &, < and > in element text, so free-text notes are safe to write as-is.
            await w.WriteElementStringAsync(null, "employeeEmail", ScheduleSchema.Namespace, emails[s.EmployeeId]);
            await w.WriteElementStringAsync(null, "start", ScheduleSchema.Namespace, Local(s.StartsAt));
            await w.WriteElementStringAsync(null, "end", ScheduleSchema.Namespace, Local(s.EndsAt));
            await w.WriteElementStringAsync(null, "position", ScheduleSchema.Namespace, s.Position);
            if (s.Notes is not null)
            {
                await w.WriteElementStringAsync(null, "notes", ScheduleSchema.Namespace, s.Notes);
            }
            await w.WriteEndElementAsync();
        }

        await w.WriteEndElementAsync();
        await w.WriteEndDocumentAsync();
        await w.FlushAsync();
    }

    // Seconds precision with no offset, matching the localDateTime type in the schema.
    private static string Local(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
}
