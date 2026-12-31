using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ShiftWise.Api.Auth;
using ShiftWise.Api.Data;
using ShiftWise.Api.Domain;
using ShiftWise.Api.Services;
using ShiftWise.Api.Xml;

namespace ShiftWise.Api.Controllers;

[ApiController]
[Authorize(Roles = nameof(UserRole.Manager))]
[Route("api/shifts")]
public class ScheduleXmlController(ShiftService shifts, ScheduleXmlImporter importer, AppDbContext db) : ControllerBase
{
    // Body is the raw XML document (Content-Type: application/xml).
    // ?dryRun=true runs every check and reports errors without saving anything.
    [HttpPost("import")]
    [RequestSizeLimit(8_000_000)]
    public async Task<ActionResult<ImportResult>> Import([FromQuery] bool dryRun, CancellationToken ct)
    {
        var contentType = Request.ContentType ?? "";
        if (!contentType.StartsWith("application/xml", StringComparison.OrdinalIgnoreCase) &&
            !contentType.StartsWith("text/xml", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        var result = await importer.ImportAsync(User.ToCurrentUser(), Request.Body, dryRun, ct);
        return result.Ok ? Ok(result) : UnprocessableEntity(result);
    }

    [HttpGet("export.xml")]
    public async Task<IActionResult> Export([FromQuery] DateTime from, [FromQuery] DateTime to, CancellationToken ct)
    {
        var me = User.ToCurrentUser();
        var list = await shifts.ListAsync(me, from, to);
        var emails = await db.Users
            .Where(u => u.CompanyId == me.CompanyId)
            .ToDictionaryAsync(u => u.Id, u => u.Email, ct);

        var buffer = new MemoryStream();
        await ScheduleXmlExporter.WriteAsync(buffer, list, emails, from, to, ct);
        buffer.Position = 0;
        return File(buffer, "application/xml", $"schedule_{from:yyyy-MM-dd}_to_{to:yyyy-MM-dd}.xml");
    }
}
