using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Mailgate.Api.Tests.Data;

/// <summary>One real SQL Server container for the run; each test gets its own empty database (the app migrates it).</summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
        .Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public Task<string> CreateDatabaseConnectionStringAsync()
    {
        var builder = new SqlConnectionStringBuilder(_container.GetConnectionString())
        {
            InitialCatalog = "t_" + Guid.NewGuid().ToString("N"),
        };
        return Task.FromResult(builder.ConnectionString);
    }
}

[CollectionDefinition(Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "sqlserver";
}
