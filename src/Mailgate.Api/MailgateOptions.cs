namespace Mailgate.Api;

/// <summary>Everything under the "Mailgate" configuration section.</summary>
public sealed class MailgateOptions
{
    public bool ApplyMigrations { get; set; } = true;

    /// <summary>The key that encrypts provider credentials in the database (docs/specs/provider-setup.md, PRV-012, PRV-013).</summary>
    public SecretsSettings Secrets { get; set; } = new();

    public AccessSettings Access { get; set; } = new();

    public OpenApiSettings OpenApi { get; set; } = new();

    public AdminOptions Admin { get; set; } = new();

    public RetryOptions Retry { get; set; } = new();

    public WorkerOptions Worker { get; set; } = new();

    public RetentionOptions Retention { get; set; } = new();

    public DomainHealthOptions DomainHealth { get; set; } = new();

    public List<SiteOptions> Sites { get; set; } = [];
}

/// <summary>The admin interface (docs/specs/admin.md). It is on unless Enabled is false (ADM-001).</summary>
public sealed class AdminOptions
{
    public const bool EnabledByDefault = true;

    public bool Enabled { get; set; } = EnabledByDefault;

    /// <summary>Serve the admin pages over plain HTTP to callers on private networks and this machine (ADM-072). On by default.</summary>
    public bool AllowPlainHttpOnPrivateNetworks { get; set; } = true;

    /// <summary>A session ends after this many minutes without a request.</summary>
    public int SessionIdleMinutes { get; set; } = 20;

    /// <summary>With "Keep me signed in", a session ends after this many days without a request (ADM-007).</summary>
    public int RememberDays { get; set; } = 30;

    /// <summary>Wrong password or code this many times in a row locks the owner account for LockoutMinutes.</summary>
    public int MaxFailedSignIns { get; set; } = 5;

    public int LockoutMinutes { get; set; } = 15;

    /// <summary>A caller address that fails this many times within FailureWindowMinutes is refused until the window passes.</summary>
    public int MaxFailuresPerAddress { get; set; } = 10;

    public int FailureWindowMinutes { get; set; } = 15;

    /// <summary>Stops the start, naming the setting, when one of the numbers is below 1.</summary>
    public void Validate()
    {
        Check(SessionIdleMinutes, nameof(SessionIdleMinutes));
        Check(RememberDays, nameof(RememberDays));
        Check(MaxFailedSignIns, nameof(MaxFailedSignIns));
        Check(LockoutMinutes, nameof(LockoutMinutes));
        Check(MaxFailuresPerAddress, nameof(MaxFailuresPerAddress));
        Check(FailureWindowMinutes, nameof(FailureWindowMinutes));
    }

    private static void Check(int value, string name)
    {
        if (value < 1)
        {
            throw new InvalidOperationException($"Mailgate:Admin:{name} must be at least 1.");
        }
    }
}

/// <summary>The timed domain health check (docs/specs/domains.md DOM-023).</summary>
public sealed class DomainHealthOptions
{
    /// <summary>Run the check on a timer. Check now on a domain's page works either way.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Hours between timed checks.</summary>
    public int IntervalHours { get; set; } = 24;

    /// <summary>Stops the start, naming the setting, when the interval is below 1 hour.</summary>
    public void Validate()
    {
        if (IntervalHours < 1)
        {
            throw new InvalidOperationException("Mailgate:DomainHealth:IntervalHours must be at least 1.");
        }
    }
}

/// <summary>How long finished messages are kept (docs/specs/admin.md, ADM-061, ADM-062, ADM-064).</summary>
public sealed class RetentionOptions
{
    /// <summary>Days after a message finishes (Sent, Failed or Suppressed) before its subject and bodies are erased.</summary>
    public int ContentDays { get; set; } = 7;

    /// <summary>Days after a message finishes before the whole message is deleted.</summary>
    public int RowDays { get; set; } = 90;

    /// <summary>Stops the start, naming the setting, when a period is below 1 or the message is kept for less time than its content.</summary>
    public void Validate()
    {
        if (ContentDays < 1)
        {
            throw new InvalidOperationException("Mailgate:Retention:ContentDays must be at least 1.");
        }

        if (RowDays < 1)
        {
            throw new InvalidOperationException("Mailgate:Retention:RowDays must be at least 1.");
        }

        if (RowDays < ContentDays)
        {
            throw new InvalidOperationException("Mailgate:Retention:RowDays must not be less than Mailgate:Retention:ContentDays.");
        }
    }
}

public sealed class RetryOptions
{
    public double BaseDelaySeconds { get; set; } = 60;

    public double MaxDelaySeconds { get; set; } = 3600;

    public int MaxAttempts { get; set; } = 8;
}

public sealed class WorkerOptions
{
    public bool Enabled { get; set; } = true;

    public double IdleDelaySeconds { get; set; } = 5;

    public double ErrorDelaySeconds { get; set; } = 10;

    public double LeaseTimeoutMinutes { get; set; } = 5;
}

public sealed class SiteOptions
{
    public string Id { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? ReplyTo { get; set; }

    /// <summary>Optional: the site's own From address (SIT-010); empty means the shared one.</summary>
    public string? FromAddress { get; set; }

    public string ApiKeySha256 { get; set; } = string.Empty;

    public int RatePerMinute { get; set; } = 60;

    /// <summary>Optional: the key only works from these addresses or ranges (this site's own server).</summary>
    public List<string> AllowedNetworks { get; set; } = [];
}

/// <summary>The secrets key: 64 hex characters (openssl rand -hex 32). Environment variable Mailgate__Secrets__Key; never in a file in the repository.</summary>
public sealed class SecretsSettings
{
    public string Key { get; set; } = string.Empty;
}

/// <summary>Who may reach the site API. Read by <see cref="AccessPolicy"/> at start-up; see docs/specs/access.md.</summary>
public sealed class AccessSettings
{
    /// <summary>CIDR ranges or addresses. Empty means loopback, link-local and private networks only.</summary>
    public List<string> AllowedNetworks { get; set; } = [];

    /// <summary>The reverse proxy in front of mailgate (addresses or ranges). Empty means forwarding headers are refused.</summary>
    public List<string> TrustedProxies { get; set; } = [];
}

public sealed class OpenApiSettings
{
    /// <summary>Publish the OpenAPI description at /openapi/v1.json. Off by default.</summary>
    public bool Enabled { get; set; }
}
