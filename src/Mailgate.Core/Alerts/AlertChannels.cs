namespace Mailgate.Core.Alerts;

/// <summary>
/// A stored alert channel, decrypted. <see cref="Target"/> (for Discord, the webhook URL) is null when it cannot be decrypted; then
/// <see cref="Readable"/> is false (ALR-012).
/// </summary>
public sealed record AlertChannel(int Id, string Type, string Name, bool Enabled, string? Target, bool Readable = true);

/// <summary>What is stored for a channel to be added or changed (plain values; the store encrypts the target).</summary>
public sealed record AlertChannelSettings(string Type, string Name, bool Enabled, string Target);

/// <summary>Where alert channels live (the database). Names are unique in any letter case.</summary>
public interface IAlertChannelStore
{
    Task<IReadOnlyList<AlertChannel>> ListAsync(CancellationToken ct = default);

    /// <summary>The new channel's id, or null when its name is taken.</summary>
    Task<int?> AddAsync(AlertChannelSettings channel, CancellationToken ct = default);

    /// <summary>False when there is no such channel or the new name is taken by another.</summary>
    Task<bool> UpdateAsync(int id, AlertChannelSettings channel, CancellationToken ct = default);

    Task RemoveAsync(int id, CancellationToken ct = default);
}

/// <summary>What a post to one channel came to.</summary>
public enum AlertPostOutcome
{
    Posted,

    /// <summary>The post was refused or did not get through; the alert is dropped for this channel.</summary>
    Failed,

    /// <summary>The channel no longer exists at the other end; posting to it stops until it is edited (ALR-009).</summary>
    Gone,
}

/// <summary>Posts alerts to one configured channel. Never throws, except when the caller cancels.</summary>
public interface IAlertSender
{
    Task<AlertPostOutcome> PostAsync(Alert alert, string? note, CancellationToken ct = default);
}

/// <summary>
/// A kind of channel (Discord webhook, ...). It describes itself so the Alerts page works for any type: adding a channel type means adding
/// one of these, never editing the page or the hub.
/// </summary>
public interface IAlertChannelType
{
    /// <summary>The stored type name, for example <c>discord</c>.</summary>
    string Type { get; }

    string DisplayName { get; }

    /// <summary>The label of the target field, for example "Webhook URL".</summary>
    string TargetLabel { get; }

    string TargetHint { get; }

    /// <summary>Null when the target is acceptable, else a message for the owner that does not quote it.</summary>
    string? Validate(string target);

    IAlertSender CreateSender(string target);
}
