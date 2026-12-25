using System.Text.Json;

namespace Demotrack.Core.Reading;

// Lit un à un les objets du premier tableau d'un fichier JSON trop grand pour tenir en mémoire.
internal static class JsonArray
{
    internal static IEnumerable<JsonElement> Read(Stream content)
    {
        var buffer = new byte[1 << 20];
        var (start, end, opened) = (0, 0, false);
        while (true)
        {
            var kept = buffer.AsMemory(start, end - start);
            if (!opened && kept.Span.IndexOf((byte)'[') is >= 0 and var first)
                (start, opened) = (start + first + 1, true);
            else if (opened && Next(kept.Span, out var used, out var item))
            {
                if (item is null)
                    yield break;
                start += used;
                using (item)
                    yield return item.RootElement;
            }
            else
            {
                // Un objet plus grand que ce qui reste : le début est gardé, la suite est lue après lui.
                if (kept.Length == buffer.Length)
                    Array.Resize(ref buffer, buffer.Length * 2);
                kept.Span.CopyTo(buffer);
                (start, end) = (0, kept.Length);
                var read = content.Read(buffer, end, buffer.Length - end);
                if (read == 0)
                    throw new JsonException("Fichier JSON incomplet.");
                end += read;
            }
        }
    }

    // Faux : il manque la suite. Vrai sans objet : la fin du tableau.
    private static bool Next(ReadOnlySpan<byte> bytes, out int used, out JsonDocument? item)
    {
        item = null;
        used = bytes.IndexOfAnyExcept(" \r\n\t,"u8);
        if (used < 0)
            return false;
        if (bytes[used] == (byte)']')
            return true;
        var reader = new Utf8JsonReader(bytes[used..], isFinalBlock: false, default);
        if (!JsonDocument.TryParseValue(ref reader, out item))
            return false;
        used += (int)reader.BytesConsumed;
        return true;
    }
}
