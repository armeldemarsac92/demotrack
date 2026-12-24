using System.Security.Cryptography;
using System.Text;

namespace Demotrack.Core;

internal static class Ids
{
    // Un identifiant tiré du contenu : la même entrée redonne toujours le même.
    internal static Guid From(params ReadOnlySpan<string?> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
        {
            // La longueur sépare les parties : ("ab", "c") et ("a", "bc") diffèrent, une valeur absente aussi.
            hash.AppendData(BitConverter.GetBytes(part?.Length ?? -1));
            hash.AppendData(Encoding.UTF8.GetBytes(part ?? ""));
        }
        return new Guid(hash.GetHashAndReset().AsSpan(0, 16), bigEndian: true);
    }
}
