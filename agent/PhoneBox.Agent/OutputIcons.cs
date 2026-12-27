using System.Security.Cryptography;
using System.Text.Json;

namespace PhoneBox.Agent;

// Only a content hash becomes a filename. Keep battery uploads in a subdirectory: older agents
// clean up unreferenced output icons in the parent and do not know about the battery option.
internal sealed class OutputIcons(string directory)
{
    private readonly ShortcutIconUploads _uploads = new(directory);

    private readonly ShortcutIconUploads _batteries = new(Path.Combine(directory, "batteries"));

    public string? Save(string? contentType, byte[]? bytes, out string id, bool battery = false)
    {
        id = bytes is null ? "" : Convert.ToHexStringLower(SHA256.HashData(bytes));
        return (battery ? _batteries : _uploads).Save(id, contentType, bytes);
    }

    // A draft upload becomes available to the panel only when the settings referencing it are saved.
    public (byte[] Bytes, string ContentType)? Read(string id, AgentConfig config)
    {
        if (!IsPicture(id)) return null;
        if (Pictures(config, battery: false).Contains(id) && _uploads.Read(id) is { } output) return output;
        return Pictures(config, battery: true).Contains(id) ? _batteries.Read(id) : null;
    }

    public void Cleanup(AgentConfig config)
    {
        _uploads.Cleanup(() => Pictures(config, battery: false));
        _batteries.Cleanup(() => Pictures(config, battery: true));
    }

    private static bool IsPicture(string? id) => id is { Length: 64 } && id.All(char.IsAsciiHexDigitLower);

    private static IEnumerable<string> Pictures(AgentConfig config, bool battery)
    {
        foreach (var widget in config.Widgets(includeDisabledCards: true))
        {
            if (widget.Options is null) continue;
            if (battery)
            {
                if (widget.Type == "batteries" && widget.Options.TryGetValue("picture", out var picture)
                    && picture.ValueKind == JsonValueKind.String && picture.GetString() is { } image && IsPicture(image))
                    yield return image;
                continue;
            }
            if (widget.Type != "audio-outputs" || !widget.Options.TryGetValue("outputIcons", out var icons)
                || icons.ValueKind != JsonValueKind.Object) continue;
            foreach (var entry in icons.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.String && entry.Value.GetString() is { } id && IsPicture(id))
                    yield return id;
        }
    }
}
