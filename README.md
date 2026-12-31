# ShiftWise

[![CI](https://github.com/AilaNikrftr/shiftwise/actions/workflows/ci.yml/badge.svg)](https://github.com/AilaNikrftr/shiftwise/actions/workflows/ci.yml)

Shift scheduling for small businesses like cafés, clinics and shops. Managers build the weekly schedule, employees ask coworkers to take shifts they can't work, managers approve the swap, and the hours report exports straight to CSV for payroll.

Each business only ever sees its own staff, shifts and requests, even though they all share one database.

**Stack:** C# / ASP.NET Core 10 Web API · Entity Framework Core · SQL Server · Angular 21 · xUnit · Vitest · GitHub Actions

## Features

- **Accounts and roles.** A manager signs up and creates the business, then adds employees with a temporary password. Login uses JWT bearer tokens, and the role is checked on every request.
- **Weekly schedule.** A grid of staff × days. Managers click to add, edit or delete shifts. The API rejects shifts that overlap for the same person, end before they start, or run longer than 16 hours. Overnight shifts work.
- **Shift swaps.** An employee picks one of their upcoming shifts and a coworker. The manager approves or rejects it. On approval the shift moves to the coworker, unless that person has been booked into an overlapping shift since the request was made.
- **Hours report.** Total scheduled hours per person for any date range, with CSV export.
- **XML schedule import/export.** Managers can export a date range as XML and import a schedule file (for example, from another scheduling or payroll system). Files are validated against an XSD, and nothing is saved unless every row passes. See [XML schedule interchange](#xml-schedule-interchange).
- **Demo data.** On first run in Development, the API seeds a café with a manager, four staff and a week of shifts.

## Running it locally

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), Node 22+, and Docker.

```bash
# 1. Start SQL Server
docker compose up -d

# 2. Start the API (http://localhost:5080). It creates the database and demo data on first run.
cd src/ShiftWise.Api
dotnet run

# 3. In another terminal, start the Angular app (http://localhost:4200)
cd client
npm install
npm start
```

The Angular dev server proxies `/api` to the API, so there's no CORS setup.

**Demo logins** (password `shiftwise123`):

| Role     | Email                  |
|----------|------------------------|
| Manager  | manager@harbour.test   |
| Employee | sam@harbour.test       |
| Employee | priya@harbour.test     |

The sign-in page has buttons that fill these in.

### Tests

```bash
dotnet test ShiftWise.slnx      # API
cd client && npm test           # client
```

CI runs both on every push and pull request.

## API

All routes except register and login need `Authorization: Bearer <token>`.

| Method | Route                          | Who       | What |
|--------|--------------------------------|-----------|------|
| POST   | `/api/auth/register`           | anyone    | Create a business and its manager |
| POST   | `/api/auth/login`              | anyone    | Get a token |
| GET    | `/api/auth/me`                 | signed in | Current user |
| GET    | `/api/employees`               | signed in | Everyone at your business |
| POST   | `/api/employees`               | manager   | Add an employee |
| GET    | `/api/shifts?from=&to=`        | signed in | Shifts in a range (defaults to this week) |
| POST   | `/api/shifts`                  | manager   | Create a shift |
| PUT    | `/api/shifts/{id}`             | manager   | Update a shift |
| DELETE | `/api/shifts/{id}`             | manager   | Delete a shift |
| GET    | `/api/swaps`                   | signed in | Managers see all; employees see their own |
| POST   | `/api/swaps`                   | signed in | Ask a coworker to take your shift |
| POST   | `/api/swaps/{id}/approve`      | manager   | Approve and reassign the shift |
| POST   | `/api/swaps/{id}/reject`       | manager   | Reject |
| POST   | `/api/swaps/{id}/cancel`       | requester | Withdraw your request |
| GET    | `/api/reports/hours?from=&to=` | manager   | Hours per employee |
| GET    | `/api/reports/hours/export`    | manager   | Same, as CSV |
| GET    | `/api/shifts/export.xml?from=&to=` | manager | Shifts in a range as XML (`schedule.xsd`) |
| POST   | `/api/shifts/import[?dryRun=true]` | manager | Import an XML schedule (body: `application/xml`) |

Errors come back as `ProblemDetails` JSON with the reason in `title`. The OpenAPI document is at `/openapi/v1.json` in Development.

## XML schedule interchange

The format is defined in [`src/ShiftWise.Api/Xml/schedule.xsd`](src/ShiftWise.Api/Xml/schedule.xsd) (namespace `urn:shiftwise:schedule:v1`). Export and import use the same schema, so an exported week can be edited elsewhere and imported again.

```xml
<schedule xmlns="urn:shiftwise:schedule:v1" from="2030-03-04T00:00:00" to="2030-03-11T00:00:00">
  <shift>
    <employeeEmail>alice@example.com</employeeEmail>
    <start>2030-03-05T09:00:00</start>
    <end>2030-03-05T17:00:00</end>
    <position>Barista</position>
    <notes>Opening</notes>   <!-- optional -->
  </shift>
</schedule>
```

```bash
curl -X POST "http://localhost:5080/api/shifts/import?dryRun=true" \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/xml" --data-binary @week.xml
```

The importer works in three passes and saves nothing unless all of them pass:

1. **Parse and validate while streaming.** An `XmlReader` with the XSD attached reads one `<shift>` at a time (`XNode.ReadFrom`), so a 5,000-row file never has to sit in memory as one DOM. Every schema error is collected with its line and column instead of stopping at the first one.
2. **Rules the schema can't express:** the employee exists in *your* business and is active (matched by email, case-insensitive), the shift ends after it starts and is at most 16 hours, and it doesn't overlap another shift in the same file or one already in the database. Existing shifts are loaded in one query for the whole file, not one per row.
3. **One `SaveChanges`** for the batch, so a bad row never leaves half a schedule behind.

The response is `200` with `{ applied, dryRun, shiftCount, errors: [] }`, or `422` with every error as `{ line, column, message }`. `?dryRun=true` runs all the checks without saving.

Decisions worth explaining:

- **No DTDs.** `DtdProcessing.Prohibit` and a null `XmlResolver` block XXE (reading local files through external entities) and entity-expansion attacks. There's a test that tries to read a temp file through an entity.
- **Local times only.** The schema rejects `Z` and offsets like `-06:00`, because ShiftWise stores the business's local time. Silently converting an offset would move shifts by hours.
- **Emails, not ids.** Database ids mean nothing to another system, so files refer to people by email.
- **Known gap:** like the regular create endpoint, the overlap check and the insert aren't one locked operation, so two imports for the same person at the same moment could both pass. The fix is the same as for single shifts: a serializable check or `UPDLOCK` in SQL Server.

Tests are in `tests/ShiftWise.Api.Tests/ScheduleXmlTests.cs`. They cover a valid import, schema errors with line numbers, offset rejection, unknown or other-company employees, overlaps inside the file and against the database, dry runs, XXE, malformed XML, an export that validates against the XSD and round-trips into a fresh database, and a 2,000-shift file.

## How it's put together

```
src/ShiftWise.Api
  Controllers/   thin: read the user from the token, call a service, return the result
  Services/      business rules (overlaps, who can do what, swap flow, report)
  Domain/        entities: Company, User, Shift, SwapRequest
  Data/          EF Core DbContext, shared queries, demo seeder
  Auth/          JWT creation, claim names, CurrentUser
  Common/        AppException and the handler that turns it into ProblemDetails
  Xml/           schedule.xsd, streaming XML importer, XML exporter
tests/ShiftWise.Api.Tests   xUnit tests against the services with EF's in-memory provider
client/                     Angular app (standalone components, signals)
```

A few decisions worth explaining:

- **Keeping businesses separate.** Every table has a `CompanyId`, and every query filters on the company from the caller's token. A record from another business returns 404 rather than 403, so the API doesn't confirm it exists.
- **Rules live in services, not controllers.** Services take a `CurrentUser` record instead of `HttpContext`, so the tests call them directly without spinning up a web server. Role checks happen in both places: `[Authorize(Roles = ...)]` on the controller and `RequireManager()` in the service.
- **Checking the swap at approval time.** The coworker's availability is checked again when the manager approves, not just when the request is made, because the schedule can change in between.
- **Time handling.** Times are stored as the business's local time with no offset. That's simple and correct for a single-location business, but it would need to change for one spanning time zones.

## Not done yet

- **Migrations.** The API uses `EnsureCreated()` so first run is one command. The next step is `dotnet ef migrations add InitialCreate` and switching to `Database.Migrate()`.
- **Live updates** with SignalR, so a manager sees new swap requests without refreshing.
- **Deployment** to Azure App Service + Azure SQL.
- **Password reset**, and letting employees change their temporary password.
