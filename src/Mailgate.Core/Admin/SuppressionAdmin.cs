using Mailgate.Core.Submission;
using Mailgate.Core.Suppression;

namespace Mailgate.Core.Admin;

public enum SuppressionAddOutcome
{
    Added,

    /// <summary>The address was already on the list; its entry is unchanged.</summary>
    AlreadyListed,

    /// <summary>Not one plain email address (the rules API-004 applies to <c>to</c>).</summary>
    Invalid,
}

/// <summary>The suppression changes the owner makes by hand. Each real change is audited; a refused or empty one is not (ADM-031, ADM-032).</summary>
public sealed class SuppressionAdmin(ISuppressionStore store, IAuditLog audit, TimeProvider time)
{
    public const string ManualSource = "admin";

    public async Task<SuppressionAddOutcome> AddAsync(string? address, string callerAddress, CancellationToken ct = default)
    {
        var trimmed = address?.Trim();
        if (!EmailAddressRules.IsPlainAddress(trimmed))
        {
            return SuppressionAddOutcome.Invalid;
        }

        var key = SuppressionAddress.Normalize(trimmed)!;
        if (await store.FindAsync(key, ct) is not null)
        {
            return SuppressionAddOutcome.AlreadyListed;
        }

        var now = time.GetUtcNow();
        await store.AddAsync(key, SuppressionReason.Manual, ManualSource, now, ct);
        await audit.AppendAsync(AuditEntry.Create(now, "suppression.added", key, callerAddress), ct);
        return SuppressionAddOutcome.Added;
    }

    /// <summary>False when the address is not on the list.</summary>
    public async Task<bool> RemoveAsync(string? address, string callerAddress, CancellationToken ct = default)
    {
        var key = SuppressionAddress.Normalize(address);
        if (key is null || !await store.RemoveAsync(key, ct))
        {
            return false;
        }

        await audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), "suppression.removed", key, callerAddress), ct);
        return true;
    }
}
