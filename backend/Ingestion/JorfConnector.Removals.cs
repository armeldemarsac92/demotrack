using System.Buffers.Binary;
using System.Formats.Tar;
using System.Text;

namespace Demotrack.Ingestion;

internal enum JorfNominalObjectKind
{
    TextStructure,
    TextVersion,
    Article
}

internal sealed record JorfRemovedNominalObject(JorfNominalObjectKind Kind, string Id);

internal sealed partial class JorfConnector
{
    private const string GlobalPath = "jorf/global/";
    private const string RemovalManifestName = "liste_suppression_jorf.dat";
    private const int RemovalIdLength = 20;
    private const int MaxRemovalManifestBytes = 2 * 1024 * 1024;
    private const int TarBlockBytes = 512;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static void ValidateDailyGzip(MemoryStream archive, long tarLength)
    {
        // The gzip reader can return the full payload when the trailer is truncated.
        var compressed = archive.GetBuffer().AsSpan(0, (int)archive.Length);
        if (compressed.Length < 18 || BinaryPrimitives.ReadUInt32LittleEndian(compressed[^4..]) != tarLength)
        {
            throw new InvalidDataException("L’archive quotidienne JORF a une fin gzip invalide.");
        }
    }

    private static void ValidateDailyTar(MemoryStream tar, long endOfEntries)
    {
        // TarReader can stop at input exhaustion or after the first zero block.
        var paddingLength = tar.Length - endOfEntries;
        if (paddingLength < 2 * TarBlockBytes || paddingLength % TarBlockBytes != 0 ||
            tar.GetBuffer().AsSpan((int)endOfEntries, (int)paddingLength).ContainsAnyExcept((byte)0))
        {
            throw new InvalidDataException("L’archive quotidienne JORF a une fin tar invalide.");
        }
    }

    private static async Task<HashSet<JorfRemovedNominalObject>> ReadRemovalManifestAsync(
        TarEntry entry, CancellationToken cancellationToken)
    {
        if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
            entry.Length > MaxRemovalManifestBytes)
        {
            throw new InvalidDataException("Le manifeste de suppression JORF a un type ou une taille invalide.");
        }

        var removals = new HashSet<JorfRemovedNominalObject>();
        if (entry.Length == 0)
        {
            return removals;
        }

        if (entry.DataStream is not { } entryData)
        {
            throw new InvalidDataException("Le manifeste de suppression JORF est incomplet.");
        }

        var bytes = new byte[(int)entry.Length];
        await entryData.ReadExactlyAsync(bytes, cancellationToken);
        string manifest;
        try
        {
            manifest = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("Le manifeste de suppression JORF n’est pas encodé en UTF-8.", error);
        }

        using var lines = new StringReader(manifest);
        var lineNumber = 0;
        while (lines.ReadLine() is { } path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++lineNumber > MaxEntries)
            {
                throw new InvalidDataException("Le manifeste de suppression JORF dépasse la limite de lignes.");
            }

            var removal = ReadRemoval(path, lineNumber);
            if (removal is not null)
            {
                removals.Add(removal);
            }
        }

        return removals;
    }

    private static JorfRemovedNominalObject? ReadRemoval(string path, int lineNumber)
    {
        const string structure = GlobalPath + "texte/struct/JORF/TEXT/";
        const string version = GlobalPath + "texte/version/JORF/TEXT/";
        const string article = GlobalPath + "article/JORF/ARTI/";
        const string container = GlobalPath + "conteneur/JORF/CONT/";

        if (path.StartsWith(structure, StringComparison.Ordinal) && IsCanonicalRemovalSuffix(path.AsSpan(structure.Length), "JORFTEXT"))
        {
            return new JorfRemovedNominalObject(JorfNominalObjectKind.TextStructure, path[^RemovalIdLength..]);
        }

        if (path.StartsWith(version, StringComparison.Ordinal) && IsCanonicalRemovalSuffix(path.AsSpan(version.Length), "JORFTEXT"))
        {
            return new JorfRemovedNominalObject(JorfNominalObjectKind.TextVersion, path[^RemovalIdLength..]);
        }

        if (path.StartsWith(article, StringComparison.Ordinal) && IsCanonicalRemovalSuffix(path.AsSpan(article.Length), "JORFARTI"))
        {
            return new JorfRemovedNominalObject(JorfNominalObjectKind.Article, path[^RemovalIdLength..]);
        }

        if (path.StartsWith(container, StringComparison.Ordinal) && IsCanonicalRemovalSuffix(path.AsSpan(container.Length), "JORFCONT"))
        {
            return null;
        }

        throw new InvalidDataException($"Chemin de suppression JORF invalide à la ligne {lineNumber}.");
    }

    private static bool IsCanonicalRemovalSuffix(ReadOnlySpan<char> path, ReadOnlySpan<char> idPrefix)
    {
        const int directoryCount = 5;
        const int directoryLength = directoryCount * 3;
        if (path.Length != directoryLength + RemovalIdLength ||
            !path[directoryLength..].StartsWith(idPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var digits = path[(directoryLength + idPrefix.Length)..];
        if (digits.ContainsAnyExceptInRange('0', '9'))
        {
            return false;
        }

        for (var pair = 0; pair < directoryCount; pair++)
        {
            var directoryOffset = pair * 3;
            if (path[directoryOffset + 2] != '/' || !path.Slice(directoryOffset, 2).SequenceEqual(digits.Slice(pair * 2, 2)))
            {
                return false;
            }
        }

        return true;
    }
}
