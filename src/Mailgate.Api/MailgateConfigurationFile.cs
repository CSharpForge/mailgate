using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;

namespace Mailgate.Api;

/// <summary>Reads the optional config file (default /config/mailgate.json). See docs/specs/operations.md.</summary>
internal static class MailgateConfigurationFile
{
    public const string Setting = "Mailgate:ConfigFile";
    public const string DefaultPath = "/config/mailgate.json";

    public static void Add(ConfigurationManager configuration)
    {
        var chosen = configuration[Setting];
        var explicitPath = !string.IsNullOrWhiteSpace(chosen);
        var path = Path.GetFullPath(explicitPath ? chosen! : DefaultPath);

        if (!File.Exists(path))
        {
            // A file that was asked for by name must exist; the default location may be empty.
            if (explicitPath)
            {
                throw new InvalidOperationException($"{Setting} points at '{path}', which does not exist.");
            }

            return;
        }

        var source = new JsonConfigurationSource
        {
            FileProvider = new PhysicalFileProvider(Path.GetDirectoryName(path)!),
            Path = Path.GetFileName(path),
            Optional = false,
            ReloadOnChange = false,
        };

        // Right after the last appsettings*.json, so user-secrets, environment variables and the command line (all later) override it.
        var sources = configuration.Sources;
        var lastAppSettings = sources
            .Select((s, i) => (Source: s, Index: i))
            .Where(x => x.Source is JsonConfigurationSource { Path: not null } json && Path.GetFileName(json.Path).StartsWith("appsettings", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Index)
            .DefaultIfEmpty(-1)
            .Max();
        sources.Insert(lastAppSettings + 1, source);
    }
}
