namespace Mailgate.Core.Rotation;

/// <summary>
/// The outcome of picking a provider. When every provider is used up, <see cref="Provider"/> is null and
/// <see cref="NextAvailableAt"/> says when the earliest quota resets.
/// </summary>
public sealed record ProviderChoice(ProviderDefinition? Provider, DateTimeOffset? NextAvailableAt);
