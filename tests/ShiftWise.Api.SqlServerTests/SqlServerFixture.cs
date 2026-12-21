using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using ShiftWise.Api.Auth;
using ShiftWise.Api.Data;
using ShiftWise.Api.Domain;
using Testcontainers.MsSql;

namespace ShiftWise.Api.SqlServerTests;

// One real SQL Server 2022 container for the whole test run. Each test class gets
// its own database, so tests can't see each other's rows.
public sealed class SqlServerContainer : IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public string ConnectionStringFor(string database) =>
        new SqlConnectionStringBuilder(_container.GetConnectionString()) { InitialCatalog = database }.ConnectionString;
}

[CollectionDefinition(Name)]
public class SqlServerCollection : ICollectionFixture<SqlServerContainer>
{
    public const string Name = "sqlserver";
}

public abstract class SqlServerTestBase(SqlServerContainer server) : IAsyncLifetime
{
    public static readonly DateTime Monday = new(2030, 3, 4);

    protected string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        ConnectionString = server.ConnectionStringFor("sw_" + Guid.NewGuid().ToString("N")[..12]);
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync();
        await SqlScripts.ApplyAsync(db);
        await SeedAsync(db);
    }

    public async Task DisposeAsync()
    {
        await using var db = NewDb();
        await db.Database.EnsureDeletedAsync();
    }

    protected virtual Task SeedAsync(AppDbContext db) => Task.CompletedTask;

    protected AppDbContext NewDb() => new(
        new DbContextOptionsBuilder<AppDbContext>().UseSqlServer(ConnectionString).Options);

    protected static User NewUser(Company company, string name, UserRole role = UserRole.Employee) => new()
    {
        Company = company,
        FullName = name,
        Email = $"{name.Replace(" ", ".").ToLowerInvariant()}.{Guid.NewGuid():N}@test.dev",
        PasswordHash = "not-used",
        Role = role
    };

    protected static CurrentUser As(User user) => new(user.Id, user.CompanyId, user.Role);
}
