using System.Security.Claims;
using Mailgate.Core.Admin;
using Microsoft.AspNetCore.DataProtection;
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

    /// <summary>The first step is done and the authenticator app must now prove itself.</summary>
    Begun,

    /// <summary>The owner account is complete.</summary>
    Done,
}

/// <summary>What a setup step answers. Key and Step are set while the authenticator code is still to be entered; RecoveryCodes when done.</summary>
public sealed record SetupResult(
    SetupOutcome Outcome,
    string? Message = null,
    string? Key = null,
    string? Step = null,
    IReadOnlyList<string>? RecoveryCodes = null);

/// <summary>
/// The one owner account of the admin interface: first-run setup, sign-in with a password and an authenticator code, and sign-out.
/// Built on ASP.NET Core Identity (password hashing, lockout, one-time codes, recovery codes). Never logs or audits a password, a code
/// or a name typed into a failed sign-in. See docs/specs/admin.md (ADM-004 to ADM-007, ADM-050 to ADM-057, ADM-071).
/// </summary>
public sealed class OwnerService(
    UserManager<IdentityUser> users,
    SignInManager<IdentityUser> signIn,
    SetupCodeVault setupCode,
    AttemptLimiter limiter,
    OwnerSetupGate gate,
    IAuditLog audit,
    IDataProtectionProvider dataProtection,
    TimeProvider time,
    ILogger<OwnerService> logger)
{
    public const int MinimumPasswordLength = 14;
    public const int RecoveryCodeCount = 10;
    private static readonly TimeSpan StepLifetime = TimeSpan.FromMinutes(20);
    private const string SignInFailed = "signin.failed";
    private const string SetupFailed = "setup.failed";

    private readonly ITimeLimitedDataProtector _stepProtector = dataProtection.CreateProtector("Mailgate.Admin.Setup").ToTimeLimitedDataProtector();

    /// <summary>True once an owner account has been finished (two-factor on). An account left half-made does not count.</summary>
    public Task<bool> HasOwnerAsync(CancellationToken ct = default) => users.Users.AnyAsync(u => u.TwoFactorEnabled, ct);

    /// <summary>Step one: the setup code, the name and the password. Makes an account that cannot sign in yet and a fresh authenticator key.</summary>
    public async Task<SetupResult> BeginSetupAsync(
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

            // Anything left from an earlier unfinished setup is replaced: only the newest attempt can finish.
            foreach (var leftover in await users.Users.Where(u => !u.TwoFactorEnabled).ToListAsync(ct))
            {
                await users.DeleteAsync(leftover);
            }

            var user = new IdentityUser(name);
            var created = await users.CreateAsync(user, password!);
            if (!created.Succeeded)
            {
                return Invalid(string.Join(" ", created.Errors.Select(e => e.Description)));
            }

            await users.ResetAuthenticatorKeyAsync(user);
            var key = await users.GetAuthenticatorKeyAsync(user) ?? throw new InvalidOperationException("No authenticator key was made.");
            return new SetupResult(SetupOutcome.Begun, Key: FormatKey(key), Step: _stepProtector.Protect(user.Id, StepLifetime));
        }
        finally
        {
            gate.Lock.Release();
        }
    }

    /// <summary>Step two: a valid code from the authenticator app finishes the account and shows the recovery codes, once.</summary>
    public async Task<SetupResult> CompleteSetupAsync(string? step, string? code, string address, CancellationToken ct = default)
    {
        await gate.Lock.WaitAsync(ct);
        try
        {
            if (await HasOwnerAsync(ct))
            {
                return new SetupResult(SetupOutcome.Closed);
            }

            var limiterKey = "setup:" + address;
            if (limiter.IsBlocked(limiterKey))
            {
                await RecordSetupFailureAsync(address, "too many attempts from this address", ct);
                return new SetupResult(SetupOutcome.Refused, TooManyAttempts);
            }

            var user = await FindStepUserAsync(step, ct);
            if (user is null)
            {
                return Invalid("This setup step has expired. Start again with the setup code.");
            }

            var typed = (code ?? string.Empty).Replace(" ", string.Empty);
            if (!await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, typed))
            {
                limiter.RecordFailure(limiterKey);
                await RecordSetupFailureAsync(address, "the authenticator code was not correct", ct);
                var key = await users.GetAuthenticatorKeyAsync(user);
                return new SetupResult(
                    SetupOutcome.Invalid,
                    "The code is not correct. Check the key in your authenticator app and the time on your phone.",
                    FormatKey(key ?? string.Empty),
                    step);
            }

            await users.SetTwoFactorEnabledAsync(user, true);
            var recovery = await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount) ?? [];
            setupCode.Revoke();
            limiter.Clear(limiterKey);
            await audit.AppendAsync(AuditEntry.Create(time.GetUtcNow(), "owner.created", user.UserName, address), ct);
            logger.LogInformation("The owner account was created (caller {Address})", address);
            return new SetupResult(SetupOutcome.Done, RecoveryCodes: recovery.ToList());
        }
        finally
        {
            gate.Lock.Release();
        }
    }

    /// <summary>True only when the name, the password and the code (authenticator or recovery) are all right. Every failure looks the same.</summary>
    public async Task<bool> SignInAsync(string? userName, string? password, string? code, string address, CancellationToken ct = default)
    {
        var limiterKey = "signin:" + address;
        if (limiter.IsBlocked(limiterKey))
        {
            logger.LogWarning("Sign-in refused: too many failures from {Address}", address);
            return await FailAsync(address, countAgainstAddress: false, ct);
        }

        var name = userName?.Trim();
        var user = string.IsNullOrEmpty(name) ? null : await users.FindByNameAsync(name);
        if (user is null || !user.TwoFactorEnabled)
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

        if (!await users.CheckPasswordAsync(user, password ?? string.Empty) || !await CheckSecondFactorAsync(user, code))
        {
            await users.AccessFailedAsync(user);
            return await FailAsync(address, countAgainstAddress: true, ct);
        }

        await users.ResetAccessFailedCountAsync(user);
        limiter.Clear(limiterKey);
        await signIn.SignInAsync(user, isPersistent: false);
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

    private const string TooManyAttempts = "Too many attempts from this address. Try again later.";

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

    /// <summary>A six-digit code is checked as an authenticator code; anything else as a recovery code (each works once).</summary>
    private async Task<bool> CheckSecondFactorAsync(IdentityUser user, string? code)
    {
        var typed = (code ?? string.Empty).Replace(" ", string.Empty);
        if (typed.Length == 0)
        {
            return false;
        }

        if (typed.Length == 6 && typed.All(char.IsAsciiDigit))
        {
            return await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, typed);
        }

        return (await users.RedeemTwoFactorRecoveryCodeAsync(user, typed)).Succeeded;
    }

    private async Task<IdentityUser?> FindStepUserAsync(string? step, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(step))
        {
            return null;
        }

        try
        {
            var id = _stepProtector.Unprotect(step);
            var user = await users.FindByIdAsync(id);
            return user is { TwoFactorEnabled: false } ? user : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static SetupResult Invalid(string message) => new(SetupOutcome.Invalid, message);

    /// <summary>The key in groups of four for reading, like ABCD EFGH IJKL. Authenticator apps accept it typed with or without spaces.</summary>
    private static string FormatKey(string key) =>
        string.Join(' ', Enumerable.Range(0, (key.Length + 3) / 4).Select(i => key.Substring(i * 4, Math.Min(4, key.Length - (i * 4)))));
}

/// <summary>The address of the caller as it is written in logs and the audit log.</summary>
public static class Caller
{
    public static string Address(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "local";
}
