using System.Text;

namespace Demotrack.Canonical.Knowledge;

// Shared limits of a public pg1 observation reference.
internal static class ObservationReference
{
    internal const int MaxEncodedKeyLength = 2048;

    internal static bool IsSourceKey(string source) =>
        source.Length is >= 1 and <= 64 && source.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    internal static bool CanEncode(string source, string observationKey) =>
        IsSourceKey(source) && observationKey.Length > 0 && Encoding.UTF8.GetByteCount(observationKey) <= MaxEncodedKeyLength * 3 / 4;
}
