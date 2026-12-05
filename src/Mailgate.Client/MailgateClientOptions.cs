using System.Net;
using Microsoft.Extensions.Options;

namespace Mailgate.Client;

public sealed class MailgateClientOptions
{
    /// <summary>Where mailgate runs, for example https://mail.example.com/ (a path is allowed).</summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>This site's API key. A secret: use an environment variable or user-secrets, not a file in your repository.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>How long one HTTP attempt may take.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How many extra attempts after a temporary failure (0 to 10).</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>The wait before the first retry; it doubles each time.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(300);
}

public sealed class MailgateClientOptionsValidator(string sectionName = "Mailgate") : IValidateOptions<MailgateClientOptions>
{
    public ValidateOptionsResult Validate(string? name, MailgateClientOptions options)
    {
        var failures = new List<string>();

        if (options.BaseAddress is null)
        {
            failures.Add($"{sectionName}:BaseAddress is not set. Use the address where mailgate runs, for example https://mail.example.com/.");
        }
        else if (!options.BaseAddress.IsAbsoluteUri || options.BaseAddress.Scheme is not ("http" or "https"))
        {
            failures.Add($"{sectionName}:BaseAddress must be a full http(s) address.");
        }
        else if (options.BaseAddress.Scheme == "http" && !IsLocal(options.BaseAddress))
        {
            failures.Add($"{sectionName}:BaseAddress must use https (plain http is only allowed for localhost), so the API key is not sent in clear text.");
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            failures.Add($"{sectionName}:ApiKey is not set. Use this site's mailgate API key.");
        }

        if (options.MaxRetries is < 0 or > 10)
        {
            failures.Add($"{sectionName}:MaxRetries must be between 0 and 10.");
        }

        if (options.Timeout <= TimeSpan.Zero)
        {
            failures.Add($"{sectionName}:Timeout must be longer than zero.");
        }

        if (options.RetryDelay <= TimeSpan.Zero)
        {
            failures.Add($"{sectionName}:RetryDelay must be longer than zero.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static bool IsLocal(Uri address)
    {
        var host = address.Host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
    }
}
