using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailgate.Core.Submission;

/// <summary>
/// The addresses of <c>to</c>, <c>cc</c> or <c>bcc</c> in a request (send-api.md API-017): one address or an array of them in JSON.
/// Entries are kept as given, nulls included, so the validator can report them.
/// </summary>
[JsonConverter(typeof(AddressListJsonConverter))]
public sealed class AddressList(IEnumerable<string?> addresses) : IReadOnlyList<string?>
{
    private readonly List<string?> _addresses = addresses.ToList();

    public int Count => _addresses.Count;

    public string? this[int index] => _addresses[index];

    public static implicit operator AddressList?(string? address) => address is null ? null : new AddressList([address]);

    public IEnumerator<string?> GetEnumerator() => _addresses.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Reads a string or an array of strings; anything else is invalid JSON for the field (400).</summary>
public sealed class AddressListJsonConverter : JsonConverter<AddressList>
{
    public override AddressList? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return new AddressList([reader.GetString()]);
            case JsonTokenType.StartArray:
                var items = new List<string?>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    items.Add(reader.TokenType switch
                    {
                        JsonTokenType.String => reader.GetString(),
                        JsonTokenType.Null => null,
                        _ => throw new JsonException("An address list holds only strings."),
                    });
                }

                return new AddressList(items);
            default:
                throw new JsonException("Expected an address or an array of addresses.");
        }
    }

    public override void Write(Utf8JsonWriter writer, AddressList value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var address in value)
        {
            writer.WriteStringValue(address);
        }

        writer.WriteEndArray();
    }
}
