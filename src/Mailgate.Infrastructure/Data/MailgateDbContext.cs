using Mailgate.Core.Queue;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Data;

/// <summary>The database. Also holds the owner account (ASP.NET Core Identity, users only: no roles) for the admin interface.</summary>
public sealed class MailgateDbContext(DbContextOptions<MailgateDbContext> options) : IdentityUserContext<IdentityUser>(options)
{
    public DbSet<QueuedMessage> Messages => Set<QueuedMessage>();

    public DbSet<ProviderUsage> ProviderUsage => Set<ProviderUsage>();

    public DbSet<ProviderExhaustion> ProviderExhaustions => Set<ProviderExhaustion>();

    public DbSet<SuppressionRecord> Suppressions => Set<SuppressionRecord>();

    public DbSet<SiteRow> Sites => Set<SiteRow>();

    public DbSet<AuditRow> AuditEntries => Set<AuditRow>();

    /// <summary>Shadow column used for the worker lease: when the message was last claimed.</summary>
    internal const string ClaimedAt = nameof(ClaimedAt);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<QueuedMessage>(message =>
        {
            message.ToTable("Messages");
            message.HasKey(m => m.Id);
            message.Property(m => m.Id).ValueGeneratedNever();
            message.Property(m => m.SiteId).HasMaxLength(100).IsRequired();
            message.Property(m => m.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            message.Property(m => m.Provider).HasMaxLength(64);
            message.Property(m => m.LastError).HasMaxLength(1000);
            message.Property(m => m.ProviderMessageId).HasMaxLength(200);
            message.Property(m => m.Delivery).HasConversion<string>().HasMaxLength(16);
            message.Property(m => m.DeliveryDetail).HasMaxLength(QueuedMessage.MaxDeliveryDetail);
            message.HasIndex(m => new { m.Provider, m.ProviderMessageId });
            message.Property(m => m.IdempotencyKey).HasMaxLength(128);
            message.HasIndex(m => new { m.SiteId, m.IdempotencyKey }).IsUnique().HasFilter("[IdempotencyKey] IS NOT NULL");
            message.Property<DateTimeOffset?>(ClaimedAt);
            message.HasIndex(m => new { m.Status, m.NextAttemptAt });
            message.HasIndex(m => m.FinishedAt);

            message.OwnsOne(m => m.Email, email =>
            {
                email.Property(e => e.To).HasColumnName("To").HasMaxLength(320).IsRequired();
                email.Property(e => e.FromName).HasColumnName("FromName").HasMaxLength(200).IsRequired();
                email.Property(e => e.ReplyTo).HasColumnName("ReplyTo").HasMaxLength(320);
                email.Property(e => e.Subject).HasColumnName("Subject").HasMaxLength(998).IsRequired();
                email.Property(e => e.HtmlBody).HasColumnName("HtmlBody");
                email.Property(e => e.TextBody).HasColumnName("TextBody");
            });
            message.Navigation(m => m.Email).IsRequired();
        });

        modelBuilder.Entity<ProviderUsage>(usage =>
        {
            usage.ToTable("ProviderUsage");
            usage.HasKey(u => new { u.Provider, u.WindowStart });
            usage.Property(u => u.Provider).HasMaxLength(64);
        });

        modelBuilder.Entity<SuppressionRecord>(suppression =>
        {
            suppression.ToTable("Suppressions");
            suppression.HasKey(s => s.Address);
            suppression.Property(s => s.Address).HasMaxLength(320);
            suppression.Property(s => s.Reason).HasConversion<string>().HasMaxLength(16).IsRequired();
            suppression.Property(s => s.Source).HasMaxLength(64);
        });

        modelBuilder.Entity<SiteRow>(site =>
        {
            site.ToTable("Sites");
            site.HasKey(s => s.Id);
            site.Property(s => s.Id).HasMaxLength(100);
            site.Property(s => s.DisplayName).HasMaxLength(200).IsRequired();
            site.Property(s => s.ReplyTo).HasMaxLength(320);
            site.Property(s => s.ApiKeySha256).HasMaxLength(64).IsRequired();
            site.HasIndex(s => s.ApiKeySha256).IsUnique();
            site.Property(s => s.AllowedNetworks).IsRequired();
        });

        modelBuilder.Entity<AuditRow>(audit =>
        {
            audit.ToTable("AuditEntries");
            audit.HasKey(a => a.Id);
            audit.Property(a => a.Action).HasMaxLength(Mailgate.Core.Admin.AuditEntry.MaxActionLength).IsRequired();
            audit.Property(a => a.Target).HasMaxLength(Mailgate.Core.Admin.AuditEntry.MaxTargetLength);
            audit.Property(a => a.Address).HasMaxLength(Mailgate.Core.Admin.AuditEntry.MaxAddressLength);
        });

        modelBuilder.Entity<ProviderExhaustion>(exhaustion =>
        {
            exhaustion.ToTable("ProviderExhaustions");
            exhaustion.HasKey(e => e.Provider);
            exhaustion.Property(e => e.Provider).HasMaxLength(64);
        });
    }
}

/// <summary>How many messages a provider has sent in one quota window.</summary>
public sealed class ProviderUsage
{
    public string Provider { get; set; } = string.Empty;

    public DateTimeOffset WindowStart { get; set; }

    public int Used { get; set; }
}

/// <summary>An address that must not be mailed (stored lower-case).</summary>
public sealed class SuppressionRecord
{
    public string Address { get; set; } = string.Empty;

    public Mailgate.Core.Suppression.SuppressionReason Reason { get; set; }

    public string? Source { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A site (one of the owner's websites). Holds the key's hash, never the key. Sites are never deleted.</summary>
public sealed class SiteRow
{
    public string Id { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? ReplyTo { get; set; }

    /// <summary>Lower-case hex SHA-256 of the site's key.</summary>
    public string ApiKeySha256 { get; set; } = string.Empty;

    public int RatePerMinute { get; set; }

    /// <summary>The networks the key works from, comma separated as the owner wrote them; empty means anywhere the global rules allow.</summary>
    public string AllowedNetworks { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset KeyCreatedAt { get; set; }
}

/// <summary>One line of the audit log. Written once, never changed.</summary>
public sealed class AuditRow
{
    public long Id { get; set; }

    public DateTimeOffset At { get; set; }

    public string Action { get; set; } = string.Empty;

    public string? Target { get; set; }

    public string? Address { get; set; }
}

/// <summary>The provider said it is out of quota; skip it until this time.</summary>
public sealed class ProviderExhaustion
{
    public string Provider { get; set; } = string.Empty;

    public DateTimeOffset Until { get; set; }
}
