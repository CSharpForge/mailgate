using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Mailgate.Core.Delivery;
using Mailgate.Core.Queue;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Infrastructure.Data;

/// <summary>The database. Also holds the owner account (ASP.NET Core Identity, users only: no roles) for the admin interface.</summary>
public sealed class MailgateDbContext(DbContextOptions<MailgateDbContext> options) : IdentityUserContext<IdentityUser>(options), IDataProtectionKeyContext
{
    public DbSet<QueuedMessage> Messages => Set<QueuedMessage>();

    public DbSet<ProviderUsage> ProviderUsage => Set<ProviderUsage>();

    public DbSet<ProviderExhaustion> ProviderExhaustions => Set<ProviderExhaustion>();

    public DbSet<SuppressionRecord> Suppressions => Set<SuppressionRecord>();

    public DbSet<SiteRow> Sites => Set<SiteRow>();

    public DbSet<AuditRow> AuditEntries => Set<AuditRow>();

    public DbSet<ProviderRow> Providers => Set<ProviderRow>();

    public DbSet<SettingRow> Settings => Set<SettingRow>();

    /// <summary>Every recipient of a message, with its own delivery state (queue.md QUE-033, delivery.md DLV-009).</summary>
    public DbSet<RecipientRow> MessageRecipients => Set<RecipientRow>();

    /// <summary>The files sent with a message, deleted when its content is erased (QUE-034).</summary>
    public DbSet<AttachmentRow> MessageAttachments => Set<AttachmentRow>();

    /// <summary>The sites' templates (templates.md TPL-001).</summary>
    public DbSet<TemplateRow> Templates => Set<TemplateRow>();

    /// <summary>Each domain's last health check (domains.md DOM-023).</summary>
    public DbSet<DomainHealthRow> DomainHealthReports => Set<DomainHealthRow>();

    /// <summary>Where alerts are posted, each target stored encrypted (alerts.md ALR-012).</summary>
    public DbSet<AlertChannelRow> AlertChannels => Set<AlertChannelRow>();

    /// <summary>The keys behind the admin session cookie and form tokens, each stored encrypted (admin.md ADM-074).</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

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

            message.Ignore(m => m.Recipients);
            message.OwnsOne(m => m.Email, email =>
            {
                email.Ignore(e => e.Others);
                email.Ignore(e => e.Attachments);
                email.Ignore(e => e.AllRecipients);
                email.Ignore(e => e.Files);
                email.Property(e => e.To).HasColumnName("To").HasMaxLength(320).IsRequired();
                email.Property(e => e.FromName).HasColumnName("FromName").HasMaxLength(200).IsRequired();
                email.Property(e => e.ReplyTo).HasColumnName("ReplyTo").HasMaxLength(320);
                email.Property(e => e.FromAddress).HasColumnName("FromAddress").HasMaxLength(320);
                email.Property(e => e.Subject).HasColumnName("Subject").HasMaxLength(998).IsRequired();
                email.Property(e => e.HtmlBody).HasColumnName("HtmlBody");
                email.Property(e => e.TextBody).HasColumnName("TextBody");
            });
            message.Navigation(m => m.Email).IsRequired();
        });

        modelBuilder.Entity<RecipientRow>(recipient =>
        {
            recipient.ToTable("MessageRecipients");
            recipient.HasKey(r => new { r.MessageId, r.Position });
            recipient.Property(r => r.Address).HasMaxLength(320).IsRequired();
            recipient.Property(r => r.Kind).HasConversion<string>().HasMaxLength(8).IsRequired();
            recipient.Property(r => r.ProviderMessageId).HasMaxLength(200);
            recipient.Property(r => r.Delivery).HasConversion<string>().HasMaxLength(16);
            recipient.Property(r => r.DeliveryDetail).HasMaxLength(QueuedMessage.MaxDeliveryDetail);
            recipient.HasIndex(r => r.ProviderMessageId);
            recipient.HasIndex(r => r.Address);
            recipient.HasOne<QueuedMessage>().WithMany().HasForeignKey(r => r.MessageId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AttachmentRow>(attachment =>
        {
            attachment.ToTable("MessageAttachments");
            attachment.HasKey(a => new { a.MessageId, a.Position });
            attachment.Property(a => a.FileName).HasMaxLength(255).IsRequired();
            attachment.Property(a => a.ContentType).HasMaxLength(127).IsRequired();
            attachment.Property(a => a.Content).IsRequired();
            attachment.HasOne<QueuedMessage>().WithMany().HasForeignKey(a => a.MessageId).OnDelete(DeleteBehavior.Cascade);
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
            site.Property(s => s.FromAddress).HasMaxLength(320);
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

        modelBuilder.Entity<ProviderRow>(provider =>
        {
            provider.ToTable("Providers");
            provider.HasKey(p => p.Name);
            provider.Property(p => p.Name).HasMaxLength(64);
            provider.Property(p => p.Window).HasMaxLength(16).IsRequired();
            provider.Property(p => p.Secrets).IsRequired();
        });

        modelBuilder.Entity<SettingRow>(setting =>
        {
            setting.ToTable("Settings");
            setting.HasKey(s => s.Name);
            setting.Property(s => s.Name).HasMaxLength(100);
            setting.Property(s => s.Value).HasMaxLength(1000).IsRequired();
        });

        modelBuilder.Entity<TemplateRow>(template =>
        {
            template.ToTable("Templates");
            template.HasKey(t => t.Id);
            template.Property(t => t.SiteId).HasMaxLength(100).IsRequired();
            template.Property(t => t.Name).HasMaxLength(64).IsRequired();
            template.Property(t => t.Subject).HasMaxLength(255).IsRequired();
            template.HasIndex(t => new { t.SiteId, t.Name }).IsUnique();
        });

        modelBuilder.Entity<DomainHealthRow>(health =>
        {
            health.ToTable("DomainHealthReports");
            health.HasKey(h => h.Domain);
            health.Property(h => h.Domain).HasMaxLength(253);
            health.Property(h => h.Findings).IsRequired();
        });

        modelBuilder.Entity<AlertChannelRow>(channel =>
        {
            channel.ToTable("AlertChannels");
            channel.HasKey(c => c.Id);
            channel.Property(c => c.Type).HasMaxLength(32).IsRequired();
            channel.Property(c => c.Name).HasMaxLength(100).IsRequired();
            channel.HasIndex(c => c.Name).IsUnique();
            channel.Property(c => c.Target).HasMaxLength(4000).IsRequired();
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

    /// <summary>The site's own From address (SIT-010); null means the shared one.</summary>
    public string? FromAddress { get; set; }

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

/// <summary>
/// A provider set up in the admin interface (docs/specs/provider-setup.md). Its values and webhook secret are stored only encrypted
/// (Infrastructure/Secrets/SecretBox). Rotation order is <see cref="Position"/>, lowest first.
/// </summary>
public sealed class ProviderRow
{
    public string Name { get; set; } = string.Empty;

    public int Position { get; set; }

    /// <summary>Null means no limit (ROT-014).</summary>
    public int? Limit { get; set; }

    /// <summary>Hourly, Daily or Monthly.</summary>
    public string Window { get; set; } = string.Empty;

    /// <summary>The adapter's fields as JSON, encrypted.</summary>
    public string Secrets { get; set; } = string.Empty;

    /// <summary>The webhook secret, encrypted; null when none is set.</summary>
    public string? WebhookSecret { get; set; }

    /// <summary>The sending domains (PRV-017), comma separated, lower case; null or empty means any domain. Not secret.</summary>
    public string? Domains { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One named setting kept in the database, such as the DNS host token, which is stored only encrypted (DOM-013).</summary>
public sealed class SettingRow
{
    public string Name { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;
}

/// <summary>One recipient of a message (QUE-033) with its own provider id and delivery state (DLV-009).</summary>
public sealed class RecipientRow
{
    public Guid MessageId { get; set; }

    public int Position { get; set; }

    public string Address { get; set; } = string.Empty;

    public RecipientKind Kind { get; set; }

    public bool Suppressed { get; set; }

    public string? ProviderMessageId { get; set; }

    public DeliveryState? Delivery { get; set; }

    public string? DeliveryDetail { get; set; }

    public DateTimeOffset? DeliveryUpdatedAt { get; set; }
}

/// <summary>One file of a message (QUE-033), deleted with its content (QUE-034).</summary>
public sealed class AttachmentRow
{
    public Guid MessageId { get; set; }

    public int Position { get; set; }

    public string FileName { get; set; } = string.Empty;

    public string ContentType { get; set; } = string.Empty;

    public byte[] Content { get; set; } = [];
}

/// <summary>A site's template; the subject and bodies hold {{name}} placeholders.</summary>
public sealed class TemplateRow
{
    public Guid Id { get; set; }

    public string SiteId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Subject { get; set; } = string.Empty;

    public string? HtmlBody { get; set; }

    public string? TextBody { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A domain's last health check; <see cref="Findings"/> is a JSON array of code, severity and text.</summary>
public sealed class DomainHealthRow
{
    public string Domain { get; set; } = string.Empty;

    public DateTimeOffset CheckedAt { get; set; }

    public string Findings { get; set; } = "[]";
}

/// <summary>One alert channel. <see cref="Target"/> (for Discord the webhook URL) is stored only encrypted.</summary>
public sealed class AlertChannelRow
{
    public int Id { get; set; }

    public string Type { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public string Target { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
