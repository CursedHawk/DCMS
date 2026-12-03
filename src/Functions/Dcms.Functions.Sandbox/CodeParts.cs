using System.Text;
using System.Text.Json.Nodes;

namespace Dcms.Functions.Sandbox;

/// <summary>
/// A deployment's code on the wire (ADR 0041): one line, <c>{"type":"code","parts":{…}}</c>, naming
/// each part's size in bytes, then the parts' bytes back to back, in order: C#'s <c>assembly</c>,
/// <c>pdb</c> and <c>packages</c>; TypeScript's <c>bundle</c> (UTF-8). Raw bytes, not base64 in
/// JSON: a quarter fewer, and no hop parses megabytes of text (hr-system: 5.6 MB, was 7.4 MB).
/// </summary>
public static class CodeParts
{
    /// <summary>The parts' total size in bytes, or -1 when they are not a code header's.</summary>
    public static long Size(JsonNode? parts)
    {
        if (parts is not JsonObject named) return -1;
        long total = 0;
        foreach (var (name, value) in named)
        {
            if (name is "assembly" or "pdb" or "bundle" && Length(value) is >= 0 and var length)
            {
                total += length;
            }
            else if (name == "packages" && value is JsonArray packages)
            {
                foreach (var package in packages)
                {
                    if (Length(package) is not (>= 0 and var size)) return -1;
                    total += size;
                }
            }
            else
            {
                return -1;
            }
        }
        return total;
    }

    /// <summary>
    /// The message from code in JSON (<c>assembly</c>, <c>pdb</c>, <c>packages</c> in base64, or a
    /// <c>bundle</c>): how tests and the build's describe pass give it. Null when it names none.
    /// </summary>
    public static byte[]? FromJson(JsonObject code)
    {
        var parts = new JsonObject();
        var chunks = new List<byte[]>();
        void Add(byte[] bytes) => chunks.Add(bytes);
        if (code["bundle"] is JsonValue bundle && bundle.TryGetValue<string>(out var text))
        {
            Add(Encoding.UTF8.GetBytes(text));
            parts["bundle"] = chunks[^1].Length;
        }
        else if (code["assembly"] is JsonValue assembly && assembly.TryGetValue<string>(out var dll) && dll.Length > 0)
        {
            // In the order the worker reads them.
            Add(Convert.FromBase64String(dll));
            parts["assembly"] = chunks[^1].Length;
            Add(code["pdb"] is JsonValue pdb && pdb.TryGetValue<string>(out var symbols) ? Convert.FromBase64String(symbols) : []);
            parts["pdb"] = chunks[^1].Length;
            var packages = new JsonArray();
            foreach (var package in code["packages"] as JsonArray ?? [])
            {
                Add(Convert.FromBase64String(package!.GetValue<string>()));
                packages.Add(chunks[^1].Length);
            }
            parts["packages"] = packages;
        }
        else
        {
            return null;
        }
        var header = Encoding.UTF8.GetBytes(new JsonObject { ["type"] = "code", ["parts"] = parts }.ToJsonString() + "\n");
        var message = new byte[header.Length + chunks.Sum(c => c.Length)];
        header.CopyTo(message, 0);
        var at = header.Length;
        foreach (var chunk in chunks)
        {
            chunk.CopyTo(message, at);
            at += chunk.Length;
        }
        return message;
    }

    /// <summary>Whether a message is a code header line followed by exactly the bytes it names.</summary>
    public static bool Valid(ReadOnlySpan<byte> message)
    {
        var newline = message.IndexOf((byte)'\n');
        if (newline < 0) return false;
        try
        {
            return JsonNode.Parse(message[..newline]) is JsonObject header && header["type"] is JsonValue type
                   && type.TryGetValue<string>(out var name) && name == "code"
                   && Size(header["parts"]) == message.Length - newline - 1;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static long Length(JsonNode? value) =>
        value is JsonValue number && number.TryGetValue<long>(out var length) ? length : -1;
}
