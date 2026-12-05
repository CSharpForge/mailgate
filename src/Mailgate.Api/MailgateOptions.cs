using Mailgate.Core.Rotation;

namespace Mailgate.Api;

/// <summary>Everything under the "Mailgate" configuration section.</summary>
public sealed class MailgateOptions
{
    public bool ApplyMigrations { get; set; } = true;

    /// <summary>The shared From address used by every provider.</summary>
    public SenderOptions Sender { get; set; } = new();

    public BrevoSettings Brevo { get; set; } = new();

    public RotationOptions Rotation { get; set; } = new();

    public RetryOptions Retry { get; set; } = new();

    public WorkerOptions Worker { get; set; } = new();

    public List<SiteOptions> Sites { get; set; } = [];
}

public sealed class RotationOptions
{
    /// <summary>In priority order: the first provider with free quota left is used.</summary>
    public List<ProviderOptions> Providers { get; set; } = [];
}

public sealed class ProviderOptions
{
    public string Name { get; set; } = string.Empty;

    public int Limit { get; set; }

    public QuotaWindow Window { get; set; } = QuotaWindow.Daily;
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

    public string ApiKeySha256 { get; set; } = string.Empty;

    public int RatePerMinute { get; set; } = 60;
}

public sealed class SenderOptions
{
    public string Address { get; set; } = string.Empty;
}

public sealed class BrevoSettings
{
    /// <summary>Secret. Set it with the environment variable Mailgate__Brevo__ApiKey or user-secrets, never in a file in the repository.</summary>
    public string ApiKey { get; set; } = string.Empty;
}
