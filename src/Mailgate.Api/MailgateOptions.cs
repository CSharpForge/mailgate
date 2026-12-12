using Mailgate.Core.Rotation;

namespace Mailgate.Api;

/// <summary>Everything under the "Mailgate" configuration section.</summary>
public sealed class MailgateOptions
{
    public bool ApplyMigrations { get; set; } = true;

    /// <summary>The shared From address used by every provider.</summary>
    public SenderOptions Sender { get; set; } = new();

    public BrevoSettings Brevo { get; set; } = new();

    public MailjetSettings Mailjet { get; set; } = new();

    public MailtrapSettings Mailtrap { get; set; } = new();

    public ResendSettings Resend { get; set; } = new();

    public Smtp2goSettings Smtp2go { get; set; } = new();

    public MailgunSettings Mailgun { get; set; } = new();

    public ElasticEmailSettings ElasticEmail { get; set; } = new();

    public MailerSendSettings MailerSend { get; set; } = new();

    public WebhookSettings Webhooks { get; set; } = new();

    public AccessSettings Access { get; set; } = new();

    public OpenApiSettings OpenApi { get; set; } = new();

    public AdminOptions Admin { get; set; } = new();

    public RotationOptions Rotation { get; set; } = new();

    public RetryOptions Retry { get; set; } = new();

    public WorkerOptions Worker { get; set; } = new();

    public RetentionOptions Retention { get; set; } = new();

    public List<SiteOptions> Sites { get; set; } = [];
}

/// <summary>The admin interface (docs/specs/admin.md). It is off unless Enabled is true.</summary>
public sealed class AdminOptions
{
    public bool Enabled { get; set; }

    /// <summary>A session ends after this many minutes without a request.</summary>
    public int SessionIdleMinutes { get; set; } = 20;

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

    /// <summary>Optional: the key only works from these addresses or ranges (this site's own server).</summary>
    public List<string> AllowedNetworks { get; set; } = [];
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

public sealed class MailjetSettings
{
    /// <summary>Secret. Environment variable Mailgate__Mailjet__ApiKey or user-secrets.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Secret. Environment variable Mailgate__Mailjet__SecretKey or user-secrets.</summary>
    public string SecretKey { get; set; } = string.Empty;
}

public sealed class MailtrapSettings
{
    /// <summary>Secret. Environment variable Mailgate__Mailtrap__ApiToken or user-secrets.</summary>
    public string ApiToken { get; set; } = string.Empty;
}

public sealed class ResendSettings
{
    /// <summary>Secret. Environment variable Mailgate__Resend__ApiKey or user-secrets.</summary>
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class Smtp2goSettings
{
    /// <summary>Secret. Environment variable Mailgate__Smtp2go__ApiKey or user-secrets.</summary>
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class MailgunSettings
{
    /// <summary>Secret. Environment variable Mailgate__Mailgun__ApiKey or user-secrets.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The sending domain as added in Mailgun, for example mail.example.com.</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>US (default) or EU: the region the domain was created in.</summary>
    public string Region { get; set; } = "US";
}

public sealed class ElasticEmailSettings
{
    /// <summary>Secret, with the SendHttp access level. Environment variable Mailgate__ElasticEmail__ApiKey or user-secrets.</summary>
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class MailerSendSettings
{
    /// <summary>Secret. Environment variable Mailgate__MailerSend__ApiToken or user-secrets.</summary>
    public string ApiToken { get; set; } = string.Empty;
}

/// <summary>Secrets that prove a webhook call really came from the provider. A provider without one has no webhook endpoint.</summary>
public sealed class WebhookSettings
{
    public SharedSecretSettings Brevo { get; set; } = new();

    public SharedSecretSettings Mailjet { get; set; } = new();

    public SigningSecretSettings Mailtrap { get; set; } = new();

    public SigningSecretSettings Resend { get; set; } = new();

    public SharedSecretSettings Smtp2go { get; set; } = new();

    public MailgunWebhookSettings Mailgun { get; set; } = new();

    public SigningSecretSettings MailerSend { get; set; } = new();
}

public sealed class MailgunWebhookSettings
{
    /// <summary>Secret. Mailgun's HTTP webhook signing key (Settings, API Security), which is not the API key.</summary>
    public string SigningKey { get; set; } = string.Empty;
}

public sealed class SharedSecretSettings
{
    /// <summary>Secret. Environment variable such as Mailgate__Webhooks__Brevo__Secret, or user-secrets.</summary>
    public string Secret { get; set; } = string.Empty;
}

public sealed class SigningSecretSettings
{
    /// <summary>Secret. The signing secret the provider shows for the webhook (Resend: whsec_...).</summary>
    public string SigningSecret { get; set; } = string.Empty;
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
