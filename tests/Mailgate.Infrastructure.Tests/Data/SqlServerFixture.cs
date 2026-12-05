using Mailgate.Infrastructure.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;

namespace Mailgate.Infrastructure.Tests.Data;

/// <summary>One real SQL Server container for the whole run; every test gets its own migrated database.</summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
        .Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<TestDatabase> CreateDatabaseAsync()
    {
        var name = "t_" + Guid.NewGuid().ToString("N");
        var builder = new SqlConnectionStringBuilder(_container.GetConnectionString()) { InitialCatalog = name };
        var db = new TestDatabase(builder.ConnectionString);
        await using var ctx = db.CreateDbContext();
        await ctx.Database.MigrateAsync();
        return db;
    }
}

/// <summary>A freshly migrated database. Acts as the context factory the stores use.</summary>
public sealed class TestDatabase(string connectionString) : IDbContextFactory<MailgateDbContext>
{
    public MailgateDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<MailgateDbContext>().UseSqlServer(connectionString).Options);
}

[CollectionDefinition(Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "sqlserver";
}
