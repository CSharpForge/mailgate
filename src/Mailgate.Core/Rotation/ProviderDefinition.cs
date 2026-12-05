namespace Mailgate.Core.Rotation;

/// <summary>A provider in the rotation: its unique name and its free-tier quota.</summary>
public sealed record ProviderDefinition(string Name, QuotaPolicy Quota);
