using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authentication;
using System.Security.Claims;
using Mailgate.Core.Admin;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api;

/// <summary>Makes the steps that create the owner account run one at a time, so two setups at the same moment cannot both finish.</summary>
public sealed class OwnerSetupGate
{
    public SemaphoreSlim Lock { get; } = new(1, 1);
}

public enum SetupOutcome
{
    /// <summary>An owner already exists: the setup page does not exist any more.</summary>
    Closed,

    /// <summary>The setup code was wrong, or too many wrong ones came from this address.</summary>
    Refused,

    /// <summary>The form was not acceptable (password too short, names that do not match, ...).</summary>
    Invalid,

    /// <summary>The owner account exists and can sign in.</summary>
    Done,
}

public sealed record SetupResult(SetupOutcome Outcome, string? Message = null);

/// <summary>
/// The one owner account of the admin interface: first-run setup, sign-in with a name and password, and sign-out. There is no second
/// factor (docs/specs/admin.md, Decisions, 2026-12-12). Built on ASP.NET Core Identity (password hashing, lockout). Never logs or audits a
/// password or a name typed into a failed sign-in. See docs/specs/admin.md (ADM-004 to ADM-007, ADM-050 to ADM-057, ADM-071).
/// </summary>
public sealed class OwnerService(
    UserManager<IdentityUser> users,
    SignInManager<IdentityUser> signIn,
    SetupCodeVault setupCode,
    AttemptLimiter limiter,
    OwnerSetupGate gate,
    IAuditLog audit,
    TimeProvider time,
    ILogger<OwnerService> logger,
    IOptions<AdminOptions>? adminOptions = null)
{
    public const int MinimumPasswordLength = 14;
    private const string SignInFailed = "signin.failed";
    private const string SetupFailed = "setup.failed";
    private const string TooManyAttempts = "Too many attempts from this address. Try again later.";

    /// <summary>True once the owner account exists.</summary>
    public Task<bool> HasOwnerAsync(CancellationToken ct = default) => users.Users.AnyAsync(ct);

    /// <summary>The whole setup: the setup code, the name and the password make the owner account, which can sign in at once.</summary>
    public async Task<SetupResult> SetupAsync(
        string? code, string? userName, string? password, string? confirmPassword, string address, CancellationToken ct = default)
    {
        await gate.Lock.WaitAsync(ct);
        try
        {
            if (await HasOwnerAsync(ct))
            {
                return new SetupResult(SetupOutcome.Closed);
            }

            var refused = await CheckSetupCodeAsync(code, address, ct);
            if (refused is not null)
            {
                return refused;
            }

            var name = userName?.Trim() ?? string.Empty;
            if (name.Length is < 3 or > 64)
            {
                return Invalid("Choose a name of 3 to 64 characters.");
            }

            if ((password ?? string.Empty).Length < MinimumPasswordLength)
            {
                return Invalid($"The password must be at least {MinimumPasswordLength} characters.");
            }

            if (password != confirmPassword)
            {
                return Invalid("The passwords do not match.");
            }

            var user = new IdentityUser(name);
            var created = await users.CreateAsync(user, password!);
            if (!created.Succeeded)
            {
                return Invalid(string.Join(" ", created.Errors.Select(e => e.Description)));
            }

            setupCode.Revoke();
            limiter.Clear("setup:" + address);
            await audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), "owner.created", user.UserName, address), ct);
            logger.LogInformation("The owner account was created (caller {Address})", address);
            return new SetupResult(SetupOutcome.Done);
        }
        finally
        {
            gate.Lock.Release();
        }
    }

    /// <summary>True only when the name and the password are right and neither the account nor the address is blocked. Every failure looks the same.</summary>
    public async Task<bool> SignInAsync(string? userName, string? password, string address, CancellationToken ct = default) =>
        await SignInAsync(userName, password, address, keepSignedIn: false, ct);

    /// <summary>
    /// As above; with <paramref name="keepSignedIn"/> the cookie is persistent and lasts RememberDays without a request instead of the idle
    /// time (ADM-007).
    /// </summary>
    public async Task<bool> SignInAsync(string? userName, string? password, string address, bool keepSignedIn, CancellationToken ct = default)
    {
        var limiterKey = "signin:" + address;
        if (limiter.IsBlocked(limiterKey))
        {
            logger.LogWarning("Sign-in refused: too many failures from {Address}", address);
            return await FailAsync(address, countAgainstAddress: false, ct);
        }

        var name = userName?.Trim();
        var user = string.IsNullOrEmpty(name) ? null : await users.FindByNameAsync(name);
        if (user is null)
        {
            // Do the same slow work as for a real account, so the time taken does not tell whether the name exists.
            users.PasswordHasher.HashPassword(new IdentityUser(), password ?? string.Empty);
            return await FailAsync(address, countAgainstAddress: true, ct);
        }

        if (await users.IsLockedOutAsync(user))
        {
            logger.LogWarning("Sign-in refused: the owner account is locked after too many failures (caller {Address})", address);
            return await FailAsync(address, countAgainstAddress: true, ct);
        }

        if (!await users.CheckPasswordAsync(user, password ?? string.Empty))
        {
            await users.AccessFailedAsync(user);
            return await FailAsync(address, countAgainstAddress: true, ct);
        }

        await users.ResetAccessFailedCountAsync(user);
        limiter.Clear(limiterKey);
        var properties = keepSignedIn
            ? new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = time.GetUtcNow().AddDays((adminOptions?.Value ?? new AdminOptions()).RememberDays),
            }
            : new AuthenticationProperties { IsPersistent = false };
        await signIn.SignInAsync(user, properties);
        await audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), "signin.succeeded", user.UserName, address), ct);
        return true;
    }

    /// <summary>Ends the session for good: the security stamp changes, so even a copy of the cookie stops working.</summary>
    public async Task SignOutAsync(ClaimsPrincipal principal, string address, CancellationToken ct = default)
    {
        var user = await users.GetUserAsync(principal);
        if (user is not null)
        {
            await users.UpdateSecurityStampAsync(user);
        }

        await signIn.SignOutAsync();
        await audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), "signout", user?.UserName, address), ct);
    }

    private async Task<SetupResult?> CheckSetupCodeAsync(string? code, string address, CancellationToken ct)
    {
        var limiterKey = "setup:" + address;
        if (limiter.IsBlocked(limiterKey))
        {
            await RecordSetupFailureAsync(address, "too many attempts from this address", ct);
            return new SetupResult(SetupOutcome.Refused, TooManyAttempts);
        }

        if (!setupCode.Verify(code))
        {
            limiter.RecordFailure(limiterKey);
            await RecordSetupFailureAsync(address, "the setup code was not correct", ct);
            return new SetupResult(SetupOutcome.Refused, "The setup code is not correct. Find it in mailgate's log (docker compose logs mailgate).");
        }

        return null;
    }

    private async Task RecordSetupFailureAsync(string address, string reason, CancellationToken ct)
    {
        // The reason and the address only: never the code or password that was typed.
        logger.LogWarning("Setup refused: {Reason} (caller {Address})", reason, address);
        await audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), SetupFailed, null, address), ct);
    }

    private async Task<bool> FailAsync(string address, bool countAgainstAddress, CancellationToken ct)
    {
        if (countAgainstAddress)
        {
            limiter.RecordFailure("signin:" + address);
        }

        logger.LogWarning("Sign-in failed (caller {Address})", address);
        await audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), SignInFailed, null, address), ct);
        return false;
    }

    private static SetupResult Invalid(string message) => new(SetupOutcome.Invalid, message);
}

/// <summary>The address of the caller as it is written in logs and the audit log.</summary>
public static class Caller
{
    public static string Address(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "local";
}
