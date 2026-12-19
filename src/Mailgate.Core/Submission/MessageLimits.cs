using System.Text.RegularExpressions;

namespace Mailgate.Core.Submission;

/// <summary>
/// The recipient and attachment limits of send-api.md API-017 and API-018: the smallest of the five providers', so every provider can send
/// every message (checked in their API documentation on 2026-12-18).
/// </summary>
public static partial class MessageLimits
{
    /// <summary>To, CC and BCC together (Resend's <c>to</c> and AhaSend's conversation messages allow 50).</summary>
    public const int MaxRecipients = 50;

    /// <summary>Maileroo allows 32 files.</summary>
    public const int MaxAttachments = 32;

    /// <summary>The files together, decoded (Mailjet allows 15 MB for the whole request, base64 included).</summary>
    public const int MaxAttachmentBytes = 10 * 1024 * 1024;

    public const int MaxFileNameLength = 255;

    public const int MaxContentTypeLength = 127;

    /// <summary>A request body may be this large on <c>POST /v1/emails</c> (API-019).</summary>
    public const long MaxRequestBytes = 15L * 1024 * 1024;

    public const string DefaultContentType = "application/octet-stream";

    /// <summary>Brevo's list of accepted extensions, the strictest of the providers; Resend blocks none of them.</summary>
    public static readonly IReadOnlySet<string> AllowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "xlsx", "xls", "ods", "docx", "docm", "doc", "csv", "pdf", "txt", "gif", "jpg", "jpeg", "png", "tif", "tiff", "rtf", "bmp", "cgm",
        "css", "shtml", "html", "htm", "zip", "xml", "ppt", "pptx", "tar", "ez", "ics", "mobi", "msg", "pub", "eps", "odt", "mp3", "m4a",
        "m4v", "wma", "ogg", "flac", "wav", "aif", "aifc", "aiff", "mp4", "mov", "avi", "mkv", "mpeg", "mpg", "wmv", "pkpass", "xlsm",
    };

    // RFC 6838 type and subtype names: letters, digits and ! # $ & - ^ _ . +
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9!#$&\-^_.+]{0,62}/[A-Za-z0-9][A-Za-z0-9!#$&\-^_.+]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex MediaType();

    public static bool IsFileName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.Length <= MaxFileNameLength
        && name == name.Trim()
        && !name.StartsWith('.')
        && !name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':')
        && Path.GetExtension(name) is { Length: > 1 } extension
        && AllowedExtensions.Contains(extension[1..]);

    public static bool IsContentType(string? type) => type is not null && type.Length <= MaxContentTypeLength && MediaType().IsMatch(type);
}
