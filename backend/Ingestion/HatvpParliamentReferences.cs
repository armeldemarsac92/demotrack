using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.VisualBasic.FileIO;

namespace Demotrack.Ingestion;

internal sealed record HatvpParliamentReferenceList(SourceDocument Document,
    IReadOnlyList<HatvpParliamentReference> References, IReadOnlyList<HatvpParliamentReference> IndexOnly);
internal sealed record HatvpParliamentReference(string ActorId, string DossierUrl, string XmlFilename, string Locator)
{
    public string Id { get; } = "hatvp:parliament-reference:" + Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { ActorId, DossierUrl, XmlFilename })));
}

internal sealed record HatvpParliamentDeclarationProof(Guid Uuid, string DeclarationVersion, string Sha256, string CollectedAt);

internal sealed class HatvpRateLimitedException(TimeSpan retryAfter)
    : HttpRequestException("La HATVP a demandé de différer les téléchargements.", null, HttpStatusCode.TooManyRequests)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

internal sealed class HatvpParliamentReferences(IHttpClientFactory clients, TimeProvider clock)
{
    public const string ClientName = "hatvp-parliament-references";
    public const string ListUrl = Origin + "/livraison/opendata/liste.csv";
    private const string Origin = "https://www.hatvp.fr";
    private const string DossierPrefix = "/pages_nominatives/";
    private const string XmlPrefix = Origin + "/livraison/dossiers/";
    private const int MaxListBytes = 16 * 1024 * 1024;
    private const int MaxXmlBytes = 4 * 1024 * 1024;

    private static readonly Regex DeputyId = new(@"\A[0-9]{1,6}\z", RegexOptions.CultureInvariant);
    private static readonly Regex SenatorId = new(@"\A[0-9]{5}[A-Z]\z", RegexOptions.CultureInvariant);
    private static readonly Regex DossierSlug = new(@"\A[\p{L}0-9][\p{L}0-9_()-]{0,199}\z", RegexOptions.CultureInvariant);
    private static readonly Regex XmlFilename = new(@"\A[\p{L}0-9][\p{L}0-9_.()-]{0,249}\.xml\z", RegexOptions.CultureInvariant);
    private static readonly Regex Version = new(@"\A[A-Za-z0-9._-]{1,32}\z", RegexOptions.CultureInvariant);

    public async Task<HatvpParliamentReferenceList> ReadListAsync(CancellationToken cancellationToken)
    {
        using var requestTimeout = CreateTimeout(cancellationToken);
        var token = requestTimeout.Token;
        using var client = clients.CreateClient(ClientName);
        try
        {
            using var response = await ReadResponseAsync(client, ListUrl, token);
            EnsureComplete(response, MaxListBytes);
            await using var content = await response.Content.ReadAsStreamAsync(token);
            using var stream = new ReferenceStream(content, MaxListBytes, token);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, token);
            stream.VerifyLength(response.Content.Headers.ContentLength);
            buffer.Position = 0;
            var (references, indexOnly) = ParseList(buffer, token);
            var hash = stream.FinishHash();
            var document = new SourceDocument($"hatvp:parliament-references:liste.csv:{hash}",
                "Haute Autorité pour la transparence de la vie publique",
                "Références des déclarations publiées des responsables publics", "liste.csv", ListUrl,
                "Index des déclarations publiées", clock.GetUtcNow().ToString("O"), null,
                "liste.csv", "Licence ouverte Etalab", hash);
            return new HatvpParliamentReferenceList(document, references, indexOnly);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Le téléchargement de l’index HATVP a expiré.");
        }
    }

    public async Task<HatvpParliamentDeclarationProof?> ReadProofAsync(HatvpParliamentReference reference,
        CancellationToken cancellationToken, bool signalWithdrawal = false)
    {
        if (!IsXmlFilename(reference.XmlFilename))
        {
            throw new InvalidDataException("Le fichier XML déclaré par la HATVP est hors périmètre.");
        }

        var url = XmlPrefix + Uri.EscapeDataString(reference.XmlFilename);
        using var requestTimeout = CreateTimeout(cancellationToken);
        var token = requestTimeout.Token;
        using var client = clients.CreateClient(ClientName);
        try
        {
            using var response = await ReadResponseAsync(client, url, token);
            if (response.StatusCode == HttpStatusCode.NotFound || (!signalWithdrawal && response.StatusCode == HttpStatusCode.Gone))
            {
                return null;
            }

            EnsureComplete(response, MaxXmlBytes);
            await using var content = await response.Content.ReadAsStreamAsync(token);
            using var stream = new ReferenceStream(content, MaxXmlBytes, token);
            var (uuid, version) = await ParseProofAsync(stream);
            stream.VerifyLength(response.Content.Headers.ContentLength);
            return new HatvpParliamentDeclarationProof(uuid, version, stream.FinishHash(), clock.GetUtcNow().ToString("O"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Le téléchargement de la déclaration HATVP a expiré.");
        }
    }

    private static CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return timeout;
    }

    private async Task<HttpResponseMessage> ReadResponseAsync(HttpClient client, string url, CancellationToken token)
    {
        var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.RequestMessage?.RequestUri is { } address && address.AbsoluteUri != url)
        {
            response.Dispose();
            throw new InvalidDataException("La réponse HATVP provient d’une adresse inattendue.");
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? retryAfter?.Date - clock.GetUtcNow();
            response.Dispose();
            throw new HatvpRateLimitedException(delay is { } retry && retry > TimeSpan.Zero ? retry : TimeSpan.FromMinutes(5));
        }

        return response;
    }

    private static void EnsureComplete(HttpResponseMessage response, int maximumBytes)
    {
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is 0
            || response.Content.Headers.ContentLength > maximumBytes)
        {
            throw new InvalidDataException("Le document HATVP est incomplet ou sa taille est hors limites.");
        }
    }

    private sealed record ListRow(string Mandate, string OriginId, string Dossier, string Filename, string Type,
        string? PublicationStatus, int Row)
    {
        public string? ActorId => Mandate switch
        {
            "depute" when DeputyId.IsMatch(OriginId) => $"assemblee:person:PA{OriginId}",
            "senateur" when SenatorId.IsMatch(OriginId) => $"senat:person:{OriginId}",
            _ => null
        };
    }

    internal static (HatvpParliamentReference[] Available, HatvpParliamentReference[] IndexOnly) ParseList(
        Stream stream, CancellationToken token)
    {
        using var parser = new TextFieldParser(stream, new UTF8Encoding(false, true), detectEncoding: false)
        {
            Delimiters = [";"],
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false
        };
        var rows = new List<ListRow>();
        try
        {
            var header = parser.ReadFields() ?? [];
            if (header.Length > 0)
            {
                header[0] = header[0].TrimStart('\ufeff');
            }

            var columns = new[] { "type_mandat", "id_origine", "url_dossier", "open_data", "type_document" }
                .Select(name => Array.IndexOf(header, name)).ToArray();
            var publicationColumn = Array.IndexOf(header, "statut_publication");
            if (columns.Contains(-1) || header.Distinct(StringComparer.Ordinal).Count() != header.Length)
            {
                throw new InvalidDataException("Les colonnes d’identification de l’index HATVP ont changé.");
            }

            while (!parser.EndOfData)
            {
                token.ThrowIfCancellationRequested();
                var values = parser.ReadFields();
                if (values is null || values.Length != header.Length)
                {
                    throw new InvalidDataException("L’index HATVP contient une ligne incomplète.");
                }

                rows.Add(new ListRow(values[columns[0]], values[columns[1]], values[columns[2]],
                    values[columns[3]], values[columns[4]], publicationColumn < 0 ? null : values[publicationColumn],
                    rows.Count + 2));
            }
        }
        catch (MalformedLineException exception)
        {
            throw new InvalidDataException($"L’index CSV HATVP est invalide à la ligne {exception.LineNumber}.");
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("L’index CSV HATVP n’est pas encodé en UTF-8.");
        }

        // File eligibility controls acquisition only. Keep the other documented
        // attributions so they can contradict an owner even without a usable XML.
        var filedBy = rows.ToLookup(row => row.Filename, StringComparer.Ordinal);
        var institutionalRows = rows.Where(row => row.ActorId is not null && row.Dossier.Length > 0).ToArray();
        var available = institutionalRows
            .Where(row => row.Type is "di" or "dim" or "dia" or "diam"
                && row.PublicationStatus is null or "Livrée"
                && IsXmlFilename(row.Filename) && IsDossierPath(row.Dossier)
                && filedBy[row.Filename]
                    .Select(file => (file.Mandate, file.OriginId, file.Dossier, file.Type, file.PublicationStatus))
                    .Distinct().Count() == 1)
            .DistinctBy(row => row.Filename, StringComparer.Ordinal)
            .ToArray();
        if (available.Length == 0)
            throw new InvalidDataException("L’index HATVP ne contient aucune référence parlementaire exploitable.");

        var documented = available.Select(row => (row.ActorId, row.Dossier)).ToHashSet();
        var indexOnly = institutionalRows
            .Where(row => !documented.Contains((row.ActorId, row.Dossier)))
            .DistinctBy(row => (row.ActorId, row.Dossier))
            .Select(row => Entry(row, string.Empty)).ToArray();
        return (available.Select(row => Entry(row, row.Filename)).ToArray(), indexOnly);

        static HatvpParliamentReference Entry(ListRow row, string filename)
        {
            var dossier = IsDossierPath(row.Dossier)
                ? Origin + DossierPrefix + Uri.EscapeDataString(row.Dossier[DossierPrefix.Length..])
                : "urn:sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(row.Dossier)));
            return new HatvpParliamentReference(row.ActorId!, dossier, filename, FormattableString.Invariant($"csv:row:{row.Row}"));
        }
    }

    private static bool IsDossierPath(string path) => path.StartsWith(DossierPrefix, StringComparison.Ordinal)
        && DossierSlug.IsMatch(path.AsSpan(DossierPrefix.Length));

    private static bool IsXmlFilename(string name) => XmlFilename.IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);

    private static async Task<(Guid Uuid, string Version)> ParseProofAsync(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersInDocument = MaxXmlBytes
        });
        try
        {
            if (await reader.MoveToContentAsync() != XmlNodeType.Element || !IsElement(reader, "declaration"))
            {
                throw new InvalidDataException("La racine XML de la déclaration HATVP est inattendue.");
            }

            string? uuid = null;
            string? version = null;
            string? type = null;
            await foreach (var child in ChildrenAsync(reader))
            {
                switch (child.NamespaceURI, child.LocalName)
                {
                    case ("", "uuid") when uuid is null:
                        uuid = await ReadValueAsync(child);
                        break;
                    case ("", "declarationVersion") when version is null:
                        version = await ReadValueAsync(child);
                        break;
                    case ("", "general") when type is null:
                        type = await ReadDeclarationTypeAsync(child);
                        break;
                    case ("", "uuid" or "declarationVersion" or "general"):
                        throw new InvalidDataException("La déclaration XML HATVP contient un champ d’identification en double.");
                }
            }

            while (await reader.ReadAsync())
            {
                // Validate and fingerprint the complete source document before exposing a proof.
            }

            if (type is not ("DI" or "DIA") || !Guid.TryParseExact(uuid, "D", out var declarationId)
                || declarationId == Guid.Empty || version is null || !Version.IsMatch(version))
            {
                throw new InvalidDataException("La déclaration XML HATVP ne contient pas une référence d’intérêts exploitable.");
            }

            return (declarationId, version);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException(
                $"La déclaration XML HATVP est invalide à la ligne {exception.LineNumber}, colonne {exception.LinePosition}.");
        }
    }

    private static async Task<string> ReadDeclarationTypeAsync(XmlReader general)
    {
        string? value = null;
        await foreach (var child in ChildrenAsync(general))
        {
            if (!IsElement(child, "typeDeclaration"))
            {
                continue;
            }

            await foreach (var element in ChildrenAsync(child))
            {
                if (IsElement(element, "id"))
                {
                    if (value is not null)
                    {
                        throw new InvalidDataException("La déclaration XML HATVP contient plusieurs types de déclaration.");
                    }

                    value = await ReadValueAsync(element);
                }
            }
        }

        return value ?? "";
    }

    private static bool IsElement(XmlReader reader, string name) => reader.NamespaceURI.Length == 0 && reader.LocalName == name;

    private static async IAsyncEnumerable<XmlReader> ChildrenAsync(XmlReader parent)
    {
        using var subtree = parent.ReadSubtree();
        await subtree.ReadAsync();
        while (await subtree.ReadAsync())
        {
            if (subtree.NodeType == XmlNodeType.Element && subtree.Depth == 1)
            {
                yield return subtree;
            }
        }
    }

    private static async Task<string> ReadValueAsync(XmlReader element)
    {
        using var subtree = element.ReadSubtree();
        await subtree.ReadAsync();
        return (await subtree.ReadElementContentAsStringAsync()).Trim();
    }

    private sealed class ReferenceStream(Stream input, int maximumBytes, CancellationToken token) : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long bytesRead;

        public string FinishHash() => Convert.ToHexStringLower(hash.GetHashAndReset());

        public void VerifyLength(long? expectedBytes)
        {
            if (expectedBytes is { } expected && bytesRead != expected)
            {
                throw new IOException("La taille reçue du document HATVP diffère de la taille annoncée.");
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await input.ReadAsync(buffer, token);
            bytesRead += read;
            if (bytesRead > maximumBytes)
            {
                throw new InvalidDataException("Le flux HATVP dépasse la limite de taille.");
            }

            hash.AppendData(buffer.Span[..read]);
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                hash.Dispose();
            }

            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
