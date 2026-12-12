namespace Mailgate.Core.Rotation;

/// <summary>
/// The outcome of picking a provider. When every provider is used up, <see cref="Provider"/> is null and
/// <see cref="NextAvailableAt"/> says when the earliest quota resets. When there are no providers at all, both are null.
/// </summary>
public sealed record ProviderChoice(ProviderDefinition? Provider, DateTimeOffset? NextAvailableAt);
