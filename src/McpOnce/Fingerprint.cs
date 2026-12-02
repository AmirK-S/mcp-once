using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace McpOnce;

/// <summary>
/// A hash of (tool, arguments) that does not depend on property order or whitespace, so that a retry
/// re-serialized by another client library still matches, and a key reused with other arguments does not.
/// </summary>
public static class Fingerprint
{
    public static string Of(string tool, IDictionary<string, JsonElement>? arguments)
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("tool", tool);
            w.WritePropertyName("arguments");
            w.WriteStartObject();
            foreach (var (name, value) in (arguments ?? new Dictionary<string, JsonElement>()).OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                w.WritePropertyName(name);
                WriteCanonical(w, value);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }

    static void WriteCanonical(Utf8JsonWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    w.WritePropertyName(p.Name);
                    WriteCanonical(w, p.Value);
                }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in e.EnumerateArray()) WriteCanonical(w, item);
                w.WriteEndArray();
                break;
            case JsonValueKind.Number:
                // 1, 1.0 and 1e0 are the same argument.
                w.WriteRawValue(e.TryGetInt64(out var l) ? l.ToString(System.Globalization.CultureInfo.InvariantCulture)
                                                          : e.GetDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }

    /// <summary>Key forwarded downstream: stable across instances and retries, distinct per caller and tool.</summary>
    public static string Downstream(string scope, string key, string tool)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{scope}\n{key}\n{tool}"));
        return "mcponce-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }
}
