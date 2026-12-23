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
dotnet test ShiftWise.slnx      # API (unit + SQL Server integration tests; needs Docker)
dotnet test tests/ShiftWise.Api.Tests   # unit tests only, no Docker
dotnet test tests/ShiftWise.Api.KafkaTests   # Kafka pipeline tests (Docker, runs fine on Apple Silicon)
cd client && npm test           # client
```

CI runs both on every push and pull request. The SQL Server tests start a real SQL Server 2022 container with Testcontainers. The image is x86-64 only, so on an Apple Silicon Mac it runs under emulation and is very slow. CI (Linux x86-64) is the reference run for those.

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

Errors come back as `ProblemDetails` JSON with the reason in `title`. The OpenAPI document is at `/openapi/v1.json` in Development.

## How it's put together

```
src/ShiftWise.Api
  Controllers/   thin: read the user from the token, call a service, return the result
  Services/      business rules (overlaps, who can do what, swap flow, report)
  Domain/        entities: Company, User, Shift, SwapRequest
  Data/          EF Core DbContext, shared queries, demo seeder
  Auth/          JWT creation, claim names, CurrentUser
  Common/        AppException and the handler that turns it into ProblemDetails
  Data/Sql/      T-SQL stored procedures, applied at start-up (CREATE OR ALTER)
tests/ShiftWise.Api.Tests             xUnit tests against the services with EF's in-memory provider
tests/ShiftWise.Api.SqlServerTests    integration tests on real SQL Server: procedures, concurrency, query plans
client/                     Angular app (standalone components, signals)
```

A few decisions worth explaining:

- **Keeping businesses separate.** Every table has a `CompanyId`, and every query filters on the company from the caller's token. A record from another business returns 404 rather than 403, so the API doesn't confirm it exists.
- **Rules live in services, not controllers.** Services take a `CurrentUser` record instead of `HttpContext`, so the tests call them directly without spinning up a web server. Role checks happen in both places: `[Authorize(Roles = ...)]` on the controller and `RequireManager()` in the service.
- **Checking the swap at approval time.** The coworker's availability is checked again when the manager approves, not just when the request is made, because the schedule can change in between.
- **Time handling.** Times are stored as the business's local time with no offset. That's simple and correct for a single-location business, but it would need to change for one spanning time zones.

## T-SQL stored procedures and query tuning

Two hot paths run as stored procedures on SQL Server (`src/ShiftWise.Api/Data/Sql`). They're thin-wrapped with ADO.NET in `Data/StoredProcedures.cs` with explicitly typed parameters (`datetime2`, `nvarchar(n)`) so SQL Server reuses one cached plan. The services call them when the provider is SQL Server and fall back to LINQ under the in-memory test provider.

**`dbo.usp_HoursReport`**: the hours report. The grouping, `DATEDIFF_BIG` and rounding happen on the server, so one row per employee comes back instead of every shift. A `LEFT JOIN` keeps active employees with zero hours in the result.

**`dbo.usp_CreateShift`**: fixes a race. The C# code checked for an overlapping shift and then inserted. Two managers booking the same person at the same moment could both pass the check. The procedure reads the employee's row `WITH (UPDLOCK, HOLDLOCK)` inside a transaction (with `SET XACT_ABORT ON`), which serializes bookings for that one employee without blocking anyone else. It then re-checks the overlap and inserts. Errors come back as `THROW 504xx` and are mapped to 400/404/409. A test fires 25 overlapping requests through `ShiftService` at once and checks that exactly one shift is saved. Shift *edits* still use the EF check-then-save path, so they aren't covered by this lock yet.

**Indexes** (defined in `AppDbContext`, SQL Server `INCLUDE` columns):

| Index | Used by | Why |
|---|---|---|
| `IX_Shifts_CompanyId_StartsAt` INCLUDE (`EmployeeId`, `EndsAt`) | hours report, schedule view | covering: a range seek with no key lookups |
| `IX_Shifts_EmployeeId_StartsAt` INCLUDE (`EndsAt`) | overlap check | seek per employee; also serves the FK |

The overlap check adds `StartsAt > @StartsAt - @MaxShiftHours`. That's always true for an overlapping shift (no shift is longer than 16 h), and it gives the seek a start bound, so it reads a few rows instead of the employee's whole history. A test with a 16-hour shift that started the day before confirms it doesn't miss real overlaps.

`QueryPlanTests` load 100,000 shifts and check the **actual execution plans** (`SET STATISTICS XML`): an Index Seek on the right index, both ends of the range in the seek keys, and no key lookups or scans on `Shifts`. They also compare `SET STATISTICS IO` logical reads for the report against the same aggregate forced onto the clustered index, and fail if the covering index isn't at least 10x cheaper. In CI, one company's month of the 100,000 rows takes 5 logical reads with the covering seek against 859 for the clustered scan. If a later schema change drops an index or adds a lookup, CI fails.

## Shift events on Kafka (transactional outbox)

Every shift change is also published as an event, and a consumer keeps a payroll read model (`PayrollShifts`) up to date from those events. Code is in `src/ShiftWise.Api/Events`. It's off by default; set `Kafka:BootstrapServers` to turn it on.

```
ShiftService / usp_CreateShift ──(same transaction)──> OutboxMessages
OutboxPublisher (background) ──> Kafka topic shiftwise.shift-events (key = shift id)
ShiftEventConsumer ──> SqlPayrollProjection ──> PayrollShifts + ProcessedEvents
                   └─ unparseable or keeps failing ──> shiftwise.shift-events.dlq
```

**Why an outbox.** Writing to the database and then to Kafka is two systems with no shared transaction: a crash in between loses the event, or sends one for a change that rolled back. Instead the event row goes into `OutboxMessages` in the same transaction as the change: `usp_CreateShift` inserts it with `FOR JSON PATH` before `COMMIT`, and updates/deletes add it to the same EF `SaveChanges`. A rejected booking (overlap, 50409) rolls back both.

**Publisher.** Reads unpublished rows in id order and sends them with an idempotent producer (`enable.idempotence`, `acks=all`), so client retries can't duplicate or reorder messages in a partition. The key is the shift id, so all events for one shift go to one partition and arrive in order. A row is marked published only after Kafka acks it. If the process dies between the ack and that update, the row is sent again: **at-least-once** delivery.

**Consumer.**
- Auto-commit is off. The offset is committed only after the event is applied or parked in the dead-letter topic, so a crash means the message is read again, never skipped.
- **Idempotent apply.** `SqlPayrollProjection` inserts the event id into `ProcessedEvents` (primary key, `UPDLOCK, HOLDLOCK` check) and upserts the read-model row in one transaction. A redelivered event is a no-op (`Duplicate`).
- **Ordering guard.** Events carry the full shift state, and the outbox id doubles as a version. An event older than the one already applied to that shift is recorded but doesn't change the row (`Stale`).
- **Retries + DLQ.** A failure to apply (database down, deadlock) is retried with exponential backoff (3 attempts by default). After that, or straight away for a message that can't be parsed, the original message goes to the DLQ with `dlq-reason`, `dlq-error`, `dlq-attempts` and `dlq-source` (topic/partition/offset) headers, and the consumer moves on, so one bad message can't block its partition.

**Eventual consistency.** `PayrollShifts` lags `Shifts` by however long the pipeline takes, and it converges: the end-to-end test makes changes through `ShiftService`, publishes everything twice, consumes, and checks the read model matches the `Shifts` table row for row.

**Tests.**
- `tests/ShiftWise.Api.KafkaTests` (real Kafka broker via Testcontainers, runs on any machine with Docker): publisher keys and ordering, re-send after a simulated crash applied once, poison message to the DLQ with the next message still processed, transient failures retried then applied, permanent failure parked after max attempts, offsets resume after an uncommitted crash, late older event ignored.
- `tests/ShiftWise.Api.SqlServerTests/OutboxAndProjectionTests.cs` (SQL Server + Kafka, reference run in CI): the procedure writes a parseable event atomically, a rejected booking writes none, update/delete events, duplicate/stale handling in SQL, 10 concurrent redeliveries applied exactly once, and the end-to-end convergence test.

Not done: the outbox table isn't pruned yet, and there's no consumer lag metric.

## Not done yet

- **Migrations.** The API uses `EnsureCreated()` so first run is one command. The next step is `dotnet ef migrations add InitialCreate` and switching to `Database.Migrate()`.
- **Live updates** with SignalR, so a manager sees new swap requests without refreshing.
- **Deployment** to Azure App Service + Azure SQL.
- **Password reset**, and letting employees change their temporary password.
