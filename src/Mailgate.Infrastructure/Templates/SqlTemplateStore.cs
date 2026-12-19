using Mailgate.Core.Templates;
using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Templates;

/// <summary>Templates in the Templates table (templates.md TPL-001); a unique index on (SiteId, Name) keeps names unique per site.</summary>
public sealed class SqlTemplateStore(IDbContextFactory<MailgateDbContext> factory) : ITemplateStore
{
    public async Task<IReadOnlyList<MessageTemplate>> ListAsync(CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var rows = await ctx.Templates.AsNoTracking().OrderBy(t => t.SiteId).ThenBy(t => t.Name).ToListAsync(ct);
        return rows.Select(ToTemplate).ToList();
    }

    public async Task<MessageTemplate?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var row = await ctx.Templates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
        return row is null ? null : ToTemplate(row);
    }

    public async Task<MessageTemplate?> FindAsync(string siteId, string name, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var row = await ctx.Templates.AsNoTracking().FirstOrDefaultAsync(t => t.SiteId == siteId && t.Name == name, ct);
        return row is null ? null : ToTemplate(row);
    }

    public async Task<bool> AddAsync(MessageTemplate template, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        ctx.Templates.Add(new TemplateRow
        {
            Id = template.Id,
            SiteId = template.SiteId,
            Name = template.Name,
            Subject = template.Subject,
            HtmlBody = template.HtmlBody,
            TextBody = template.TextBody,
            UpdatedAt = template.UpdatedAt,
        });
        try
        {
            await ctx.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            return false;
        }
    }

    public async Task<bool> UpdateAsync(MessageTemplate template, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        var row = await ctx.Templates.FirstOrDefaultAsync(t => t.Id == template.Id, ct);
        if (row is null)
        {
            return false;
        }

        row.Name = template.Name;
        row.Subject = template.Subject;
        row.HtmlBody = template.HtmlBody;
        row.TextBody = template.TextBody;
        row.UpdatedAt = template.UpdatedAt;
        try
        {
            await ctx.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            return false;
        }
    }

    public async Task<bool> RemoveAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = factory.CreateDbContext();
        return await ctx.Templates.Where(t => t.Id == id).ExecuteDeleteAsync(ct) == 1;
    }

    private static MessageTemplate ToTemplate(TemplateRow row) =>
        new(row.Id, row.SiteId, row.Name, row.Subject, row.HtmlBody, row.TextBody, row.UpdatedAt);

    // SQL Server error numbers for a duplicate key in a unique index (2601) or unique constraint (2627).
    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 };
}
