using Mailgate.Core.Queue;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Data;

public sealed class MailgateDbContext(DbContextOptions<MailgateDbContext> options) : DbContext(options)
{
    public DbSet<QueuedMessage> Messages => Set<QueuedMessage>();

    public DbSet<ProviderUsage> ProviderUsage => Set<ProviderUsage>();

    public DbSet<ProviderExhaustion> ProviderExhaustions => Set<ProviderExhaustion>();

    public DbSet<SuppressionRecord> Suppressions => Set<SuppressionRecord>();

    /// <summary>Shadow column used for the worker lease: when the message was last claimed.</summary>
    internal const string ClaimedAt = nameof(ClaimedAt);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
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

/// <summary>The provider said it is out of quota; skip it until this time.</summary>
public sealed class ProviderExhaustion
{
    public string Provider { get; set; } = string.Empty;

    public DateTimeOffset Until { get; set; }
}
