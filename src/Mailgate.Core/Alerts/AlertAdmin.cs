using Mailgate.Core.Admin;

namespace Mailgate.Core.Alerts;

/// <summary>What the owner typed into a channel form. An empty target on an edit keeps the stored one (ALR-012).</summary>
public sealed record AlertChannelForm(string? Type, string? Name, string? Target, bool Enabled);

/// <summary>The outcome of a change on the Alerts page: errors by field (nothing changed then), or a note for the owner.</summary>
public sealed record AlertChange(IReadOnlyDictionary<string, string> Errors, string? Note = null, bool NotFound = false)
{
    private static readonly IReadOnlyDictionary<string, string> NoErrors = new Dictionary<string, string>();

    public bool Succeeded => Errors.Count == 0 && !NotFound;

    public static AlertChange Ok(string? note = null) => new(NoErrors, note);

    public static AlertChange Refused(string field, string message) => new(new Dictionary<string, string> { [field] = message });

    public static AlertChange Missing() => new(NoErrors, NotFound: true);
}

/// <summary>
/// The rules behind the Alerts page (alerts.md ALR-001, ALR-010 to ALR-013): channels are checked, stored, applied at once through the hub,
/// tested on demand, and every change is audited with the channel name and never the target.
/// </summary>
public sealed class AlertAdmin(IAlertChannelStore store, AlertHub hub, IAuditLog audit, TimeProvider time)
{
    public const int MaxNameLength = 100;
    public const int MaxTargetLength = 1000;

    public IReadOnlyList<IAlertChannelType> Types => hub.Types.Values.OrderBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyDictionary<int, string> Problems => hub.Problems;

    public Task<IReadOnlyList<AlertChannel>> ListAsync(CancellationToken ct = default) => store.ListAsync(ct);

    public async Task<AlertChannel?> FindAsync(int id, CancellationToken ct = default) =>
        (await store.ListAsync(ct)).FirstOrDefault(c => c.Id == id);

    public async Task<AlertChange> AddAsync(AlertChannelForm form, string caller, CancellationToken ct = default)
    {
        if (!hub.Types.TryGetValue((form.Type ?? string.Empty).Trim(), out var type))
        {
            return AlertChange.Refused("Type", "Choose a channel type from the list.");
        }

        var errors = Check(type, form, requireTarget: true, out var name, out var target);
        if (errors is not null)
        {
            return errors;
        }

        if (await store.AddAsync(new AlertChannelSettings(type.Type, name, form.Enabled, target!), ct) is null)
        {
            return AlertChange.Refused("Name", "A channel with this name exists already.");
        }

        await hub.RefreshAsync(ct);
        await Record("alerts.channel.added", name, caller, ct);
        return AlertChange.Ok("The channel is added. Use Test to check it.");
    }

    public async Task<AlertChange> UpdateAsync(int id, AlertChannelForm form, string caller, CancellationToken ct = default)
    {
        var stored = await FindAsync(id, ct);
        if (stored is null || !hub.Types.TryGetValue(stored.Type, out var type))
        {
            return AlertChange.Missing();
        }

        var errors = Check(type, form, requireTarget: !stored.Readable, out var name, out var target);
        if (errors is not null)
        {
            return errors;
        }

        var keep = target ?? stored.Target!;
        if (!await store.UpdateAsync(id, new AlertChannelSettings(type.Type, name, form.Enabled, keep), ct))
        {
            return AlertChange.Refused("Name", "A channel with this name exists already.");
        }

        await hub.RefreshAsync(ct);
        await Record("alerts.channel.updated", name, caller, ct);
        return AlertChange.Ok("Saved.");
    }

    public async Task<AlertChange> RemoveAsync(int id, bool confirmed, string caller, CancellationToken ct = default)
    {
        var stored = await FindAsync(id, ct);
        if (stored is null)
        {
            return AlertChange.Missing();
        }

        if (!confirmed)
        {
            return AlertChange.Refused("Confirm", $"Tick the box to confirm that {stored.Name} should be removed.");
        }

        await store.RemoveAsync(id, ct);
        await hub.RefreshAsync(ct);
        await Record("alerts.channel.removed", stored.Name, caller, ct);
        return AlertChange.Ok("The channel is removed.");
    }

    public async Task<AlertChange> TestAsync(int id, string caller, CancellationToken ct = default)
    {
        var stored = await FindAsync(id, ct);
        if (stored is null)
        {
            return AlertChange.Missing();
        }

        var outcome = await hub.TestAsync(stored, ct);
        await Record("alerts.tested", stored.Name, caller, ct);
        return outcome switch
        {
            AlertPostOutcome.Posted => AlertChange.Ok($"A test alert was posted to {stored.Name}."),
            AlertPostOutcome.Gone => AlertChange.Refused("Target", $"{stored.Name}: the other end says this channel no longer exists. Enter a new target."),
            AlertPostOutcome.Failed => AlertChange.Refused("Target", $"{stored.Name}: the test alert was not accepted. The log says why."),
            _ => AlertChange.Refused("Target", $"{stored.Name} cannot be tested: its target cannot be read. Enter it again."),
        };
    }

    /// <summary>Null when the form is acceptable; the name trimmed, and the target trimmed or null when left empty.</summary>
    private static AlertChange? Check(IAlertChannelType type, AlertChannelForm form, bool requireTarget, out string name, out string? target)
    {
        name = (form.Name ?? string.Empty).Trim();
        target = string.IsNullOrWhiteSpace(form.Target) ? null : form.Target.Trim();

        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl))
        {
            return AlertChange.Refused("Name", $"Required: 1 to {MaxNameLength} characters, no line breaks.");
        }

        if (target is null)
        {
            return requireTarget ? AlertChange.Refused("Target", "Required.") : null;
        }

        if (target.Length > MaxTargetLength || target.Any(char.IsControl))
        {
            return AlertChange.Refused("Target", $"At most {MaxTargetLength} characters, with no control characters.");
        }

        return type.Validate(target) is { } problem ? AlertChange.Refused("Target", problem) : null;
    }

    private Task Record(string action, string target, string caller, CancellationToken ct) =>
        audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), action, target, caller), ct);
}
