using System.Text;

namespace Mailgate.Core.Admin;

/// <summary>How the message log shows a recipient (ADM-022): the first character, three stars and the whole domain.</summary>
public static class RecipientMask
{
    public const string Stars = "***";

    public static string Mask(string? address)
    {
        if (string.IsNullOrEmpty(address))
        {
            return Stars;
        }

        var at = address.LastIndexOf('@');
        if (at < 0)
        {
            return Stars;
        }

        var first = at == 0 ? string.Empty : Rune.GetRuneAt(address, 0).ToString();
        return first + Stars + address[at..];
    }
}
