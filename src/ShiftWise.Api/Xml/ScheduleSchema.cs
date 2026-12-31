using System.Xml;
using System.Xml.Schema;

namespace ShiftWise.Api.Xml;

public static class ScheduleSchema
{
    public const string Namespace = "urn:shiftwise:schedule:v1";

    private static readonly Lazy<XmlSchemaSet> Set = new(Load);

    public static XmlSchemaSet Schemas => Set.Value;

    private static XmlSchemaSet Load()
    {
        using var stream = typeof(ScheduleSchema).Assembly
            .GetManifestResourceStream("ShiftWise.Api.Xml.schedule.xsd")
            ?? throw new InvalidOperationException("schedule.xsd is not embedded in the assembly.");

        // The schema is our own file, but there is still no reason to let it pull in anything external.
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });

        var set = new XmlSchemaSet { XmlResolver = null };
        set.Add(Namespace, reader);
        set.Compile();
        return set;
    }
}
