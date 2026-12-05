namespace Mailgate.Core.Submission;

/// <summary>A key a site attaches to a request so repeating the request (after a lost answer) cannot send the email twice.</summary>
public static class IdempotencyKeys
{
    public const int MaxLength = 128;

    /// <summary>1 to 128 visible ASCII characters (no spaces, control characters or non-ASCII).</summary>
    public static bool IsValid(string? key) =>
        !string.IsNullOrEmpty(key) && key.Length <= MaxLength && key.All(c => c is > ' ' and < '\u007f');
}
