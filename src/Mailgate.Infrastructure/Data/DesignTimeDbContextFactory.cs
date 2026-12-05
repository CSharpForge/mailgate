using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Mailgate.Infrastructure.Data;

/// <summary>Lets `dotnet ef migrations add` build the model. The connection string is a placeholder and is never used to connect.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<MailgateDbContext>
{
    public MailgateDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<MailgateDbContext>()
            .UseSqlServer("Server=design-time;Database=mailgate;")
            .Options);
}
