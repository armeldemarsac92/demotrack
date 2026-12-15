using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Demotrack.Ingestion;

internal sealed partial class HatvpConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "hatvp";
    public const string ExportUrl = "https://www.hatvp.fr/livraison/merge/declarations.xml";
    private const int MaxAttempts = 3;
    private const int MaxExportBytes = 256 * 1024 * 1024;
    private const string IntegerFormat = @"(?:[0-9]+|[0-9]{1,3}(?:[ \u00A0\u202F][0-9]{3})+)";
    private const string QuantityFormat = IntegerFormat + @"(?:[.,][0-9]+)?";
    private static readonly KeyValuePair<string, object?> SourceTag = new("source", Source);

    public async Task<HatvpSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var delay = TimeSpan.FromSeconds(attempt * 2);
            try
            {
                using var activity = Telemetry.Activities.StartActivity("ingestion.download");
                activity?.SetTag("source", Source);
                using var response = await client.GetAsync(ExportUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return await ParseResponseAsync(response.Content, timeout.Token);
                }

                if (attempt == MaxAttempts || !IsTransient(response.StatusCode))
                {
                    response.EnsureSuccessStatusCode();
                    throw new InvalidDataException("La HATVP n’a pas renvoyé un export complet.");
                }

                var retryAfter = response.Headers.RetryAfter;
                delay = retryAfter?.Delta ?? (retryAfter?.Date - clock.GetUtcNow()) ?? delay;
                if (delay > TimeSpan.FromSeconds(30))
                {
                    response.EnsureSuccessStatusCode();
                }
            }
            catch (HttpRequestException exception) when (attempt < MaxAttempts && exception.StatusCode is null)
            {
                // A failed transfer can be restarted without publishing a partial snapshot.
            }
            catch (IOException) when (attempt < MaxAttempts && !cancellationToken.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == MaxAttempts)
                {
                    throw new TimeoutException("Le téléchargement de l’export HATVP a expiré.");
                }
            }

            await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, clock, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private async Task<HatvpSnapshot> ParseResponseAsync(HttpContent content, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        activity?.SetTag("source", Source);
        if (content.Headers.ContentLength is 0 or > MaxExportBytes)
        {
            throw new InvalidDataException("La taille de l’export HATVP est hors limites.");
        }

        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var stream = new ExportStream(input, cancellationToken);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
            MaxCharactersInDocument = MaxExportBytes
        });

        var declarations = new Dictionary<(Guid Uuid, string Version), HatvpDeclaration>();
        var received = 0;
        var excluded = 0;
        var rejected = 0;
        var duplicates = 0;
        try
        {
            if (await reader.MoveToContentAsync() != XmlNodeType.Element || !IsElement(reader, "declarations"))
            {
                throw new InvalidDataException("La racine XML de l’export HATVP a changé.");
            }

            await foreach (var child in ChildrenAsync(reader))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsElement(child, "declaration"))
                {
                    throw new InvalidDataException("L’export HATVP contient un élément de déclaration inattendu.");
                }

                var (type, declaration) = await ReadDeclarationAsync(child, ++received);
                if (type is "DSP" or "DSPFM")
                {
                    excluded++;
                }
                else if (type is not ("DI" or "DIA"))
                {
                    throw new InvalidDataException("L’export HATVP contient un type de déclaration inconnu.");
                }
                else if (declaration is null)
                {
                    rejected++;
                }
                else
                {
                    var key = (Guid.Parse(declaration.Uuid.Value), declaration.Version.Value);
                    if (!declarations.TryAdd(key, declaration))
                    {
                        if (!SameDeclaration(declarations[key], declaration))
                        {
                            throw new InvalidDataException("L’export HATVP contient deux versions de déclaration contradictoires.");
                        }

                        duplicates++;
                    }
                }
            }

            while (await reader.ReadAsync())
            {
                // Validate the document through EOF before returning a snapshot.
            }
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException(
                $"L’export XML HATVP est invalide à la ligne {exception.LineNumber}, colonne {exception.LinePosition}.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (content.Headers.ContentLength is { } reportedLength && reportedLength != stream.BytesRead)
        {
            throw new IOException("La taille reçue de l’export HATVP diffère de la taille annoncée.");
        }

        if (declarations.Count == 0)
        {
            throw new InvalidDataException("L’export HATVP ne contient aucune déclaration d’intérêts exploitable.");
        }

        var hash = stream.FinishHash();
        Telemetry.DownloadBytes.Add(stream.BytesRead, SourceTag);
        var document = new SourceDocument(
            $"hatvp:{hash}", "Haute Autorité pour la transparence de la vie publique",
            "Contenu des déclarations publiées des responsables publics", "declarations.xml", ExportUrl,
            "Export XML des déclarations publiées", clock.GetUtcNow().ToString("O"), null,
            "declarations.xml", "Licence ouverte Etalab", hash);
        return new HatvpSnapshot(
            document, content.Headers.LastModified, declarations.Values.ToArray(), received, excluded, rejected, duplicates);
    }

    private static bool SameDeclaration(HatvpDeclaration first, HatvpDeclaration second) =>
        DeclarationValues(first).SequenceEqual(DeclarationValues(second))
        && first.Activities.Select(ActivityValues).SequenceEqual(second.Activities.Select(ActivityValues))
        && first.FinancialParticipations.Select(ParticipationValues)
            .SequenceEqual(second.FinancialParticipations.Select(ParticipationValues));

    private static string?[] DeclarationValues(HatvpDeclaration declaration) =>
    [
        declaration.Type.Value, declaration.TypeLabel?.Value, declaration.FiledAt?.SourceText,
        declaration.GivenName.Value, declaration.FamilyName.Value, declaration.Mandate?.Value,
        declaration.PublicTitle?.Value, declaration.PublishedPublicTitle?.Value, declaration.MandateType?.Value,
        declaration.MandateOrganizationValue?.Value, declaration.MandateOrganizationCode?.Value,
        declaration.MandateOrganizationFieldLabel?.Value,
        declaration.MandateStart?.SourceText, declaration.MandateEnd?.SourceText
    ];

    private static (string Kind, string? Title, string? Organization, string? Start, string? End, string? Retained)
        ActivityValues(HatvpActivity activity) =>
        (activity.Kind, activity.Title?.Value, activity.Organization?.Value,
            activity.StartsAt?.SourceText, activity.EndsAt?.SourceText, activity.Retained?.Value);

    private static (string Issuer, decimal? CapitalPercentage, decimal? ShareCount, decimal? ValuationEuro)
        ParticipationValues(HatvpFinancialParticipation participation) =>
        (participation.Issuer.Value, participation.CapitalPercentage, participation.ShareCount, participation.ValuationEuro);

    private static async Task<(string? Type, HatvpDeclaration? Declaration)> ReadDeclarationAsync(
        XmlReader declaration, int index)
    {
        var locator = $"/declarations/declaration[{index}]";
        var fields = new Dictionary<string, HatvpField>(StringComparer.Ordinal);
        var activities = new List<HatvpActivity>();
        IReadOnlyList<HatvpFinancialParticipation>? financialParticipations = null;
        string? financialError = null;
        await foreach (var child in ChildrenAsync(declaration))
        {
            if (child.NamespaceURI.Length != 0)
            {
                continue;
            }

            var name = child.LocalName;
            switch (name)
            {
                case "uuid" or "declarationVersion" or "dateDepot":
                    await ReadFieldAsync(child, fields, name, $"{locator}/{name}");
                    break;
                case "general":
                    await ReadGeneralAsync(child, fields, $"{locator}/general");
                    break;
                case "activProfCinqDerniereDto":
                    await ReadActivitiesAsync(child, activities, locator, "professional", "employeur", "description");
                    break;
                case "activConsultantDto":
                    await ReadActivitiesAsync(child, activities, locator, "consulting", "nomEmployeur", "description");
                    break;
                case "participationDirigeantDto":
                    await ReadActivitiesAsync(child, activities, locator, "management", "nomSociete", "activite");
                    break;
                case "participationFinanciereDto" when fields.GetValueOrDefault("typeDeclaration/id")?.Value
                    is null or "DI" or "DIA":
                    if (financialParticipations is null)
                    {
                        (financialParticipations, financialError) = await ReadFinancialParticipationsAsync(
                            child, $"{locator}/participationFinanciereDto");
                    }
                    else
                    {
                        financialError = "L’export HATVP contient une rubrique de participations financières en double.";
                    }
                    break;
                case "mandatElectifDto":
                    await ReadActivitiesAsync(child, activities, locator, "elected_mandate", null, "descriptionMandat");
                    break;
            }
        }

        var type = fields.GetValueOrDefault("typeDeclaration/id");
        if (type?.Value is not ("DI" or "DIA")
            || !fields.TryGetValue("uuid", out var uuid) || !Guid.TryParseExact(uuid.Value, "D", out _)
            || !fields.TryGetValue("declarationVersion", out var version)
            || !fields.TryGetValue("declarant/prenom", out var givenName)
            || !fields.TryGetValue("declarant/nom", out var familyName))
        {
            return (type?.Value, null);
        }

        // The declaration type may follow its financial section in the export.
        if (financialError is not null)
        {
            throw new InvalidDataException(financialError);
        }

        return (type.Value, new HatvpDeclaration(
            uuid, version, type, fields.GetValueOrDefault("typeDeclaration/label"),
            ParseDate(fields.GetValueOrDefault("dateDepot")), givenName, familyName,
            fields.GetValueOrDefault("mandat/label"), fields.GetValueOrDefault("qualiteDeclarant"),
            fields.GetValueOrDefault("qualiteDeclarantForPDF"), fields.GetValueOrDefault("qualiteMandat/labelTypeMandat"),
            fields.GetValueOrDefault("organe/labelOrgane"), fields.GetValueOrDefault("organe/codeOrgane"),
            fields.GetValueOrDefault("qualiteMandat/labelOrgane"),
            ParseDate(fields.GetValueOrDefault("dateDebutMandat")),
            ParseDate(fields.GetValueOrDefault("dateFinMandat")), locator, activities)
        {
            FinancialParticipations = financialParticipations ?? []
        });
    }

    private static async Task ReadGeneralAsync(
        XmlReader general, Dictionary<string, HatvpField> fields, string locator)
    {
        await foreach (var child in ChildrenAsync(general))
        {
            if (child.NamespaceURI.Length != 0)
            {
                continue;
            }

            var name = child.LocalName;
            if (name != "typeDeclaration" && fields.GetValueOrDefault("typeDeclaration/id")?.Value is "DSP" or "DSPFM")
            {
                continue;
            }

            if (name is "dateDebutMandat" or "dateFinMandat" or "qualiteDeclarant" or "qualiteDeclarantForPDF")
            {
                await ReadFieldAsync(child, fields, name, $"{locator}/{name}");
                continue;
            }

            if (name is not ("typeDeclaration" or "mandat" or "qualiteMandat" or "organe" or "declarant"))
            {
                continue;
            }

            await foreach (var element in ChildrenAsync(child))
            {
                if (element.NamespaceURI.Length == 0 && (name, element.LocalName) is
                    ("typeDeclaration", "id" or "label") or ("mandat", "label")
                    or ("qualiteMandat", "labelTypeMandat" or "labelOrgane")
                    or ("organe", "labelOrgane" or "codeOrgane") or ("declarant", "nom" or "prenom"))
                {
                    var path = $"{name}/{element.LocalName}";
                    await ReadFieldAsync(element, fields, path, $"{locator}/{path}");
                }
            }
        }
    }

    private static async Task ReadActivitiesAsync(
        XmlReader section, List<HatvpActivity> activities, string declarationLocator, string kind,
        string? organizationElement, string titleElement)
    {
        var sectionLocator = $"{declarationLocator}/{section.LocalName}";
        var groupIndex = 0;
        await foreach (var group in ChildrenAsync(section))
        {
            if (!IsElement(group, "items"))
            {
                continue;
            }

            var groupLocator = $"{sectionLocator}/items[{++groupIndex}]";
            var itemIndex = 0;
            await foreach (var item in ChildrenAsync(group))
            {
                if (!IsElement(item, "items"))
                {
                    continue;
                }

                var locator = $"{groupLocator}/items[{++itemIndex}]";
                var fields = new Dictionary<string, HatvpField>(StringComparer.Ordinal);
                await foreach (var field in ChildrenAsync(item))
                {
                    var name = field.LocalName;
                    if (field.NamespaceURI.Length == 0 && (name == organizationElement || name == titleElement
                        || name is "dateDebut" or "dateFin" or "conservee"))
                    {
                        await ReadFieldAsync(field, fields, name, $"{locator}/{name}");
                    }
                }

                var title = fields.GetValueOrDefault(titleElement);
                var organization = organizationElement is null ? null : fields.GetValueOrDefault(organizationElement);
                if (title is not null || organization is not null)
                {
                    activities.Add(new HatvpActivity(kind, title, organization, ParseDate(fields.GetValueOrDefault("dateDebut")),
                        ParseDate(fields.GetValueOrDefault("dateFin")), fields.GetValueOrDefault("conservee"), locator));
                }
            }
        }
    }

    private static async Task<(IReadOnlyList<HatvpFinancialParticipation> Rows, string? Error)>
        ReadFinancialParticipationsAsync(XmlReader section, string sectionLocator)
    {
        const string unexpectedStructure = "La structure de la rubrique des participations financières HATVP a changé.";
        var participations = new List<HatvpFinancialParticipation>();
        string? empty = null;
        var invalidEmpty = false;
        string? error = null;
        var groupIndex = 0;
        await foreach (var group in ChildrenAsync(section))
        {
            if (IsElement(group, "neant"))
            {
                var value = await ReadLeafTextAsync(group);
                invalidEmpty |= empty is not null || value is not ("" or "false" or "0" or "true" or "1");
                empty = value;
                continue;
            }

            if (error is not null || empty is "true" or "1")
            {
                continue;
            }

            if (!IsElement(group, "items"))
            {
                error = unexpectedStructure;
                continue;
            }

            var groupLocator = $"{sectionLocator}/items[{++groupIndex}]";
            var itemIndex = 0;
            await foreach (var item in ChildrenAsync(group))
            {
                if (error is not null)
                {
                    continue;
                }

                if (!IsElement(item, "items"))
                {
                    error = unexpectedStructure;
                    continue;
                }

                var locator = $"{groupLocator}/items[{++itemIndex}]";
                var fields = new Dictionary<string, HatvpField>(StringComparer.Ordinal);
                await foreach (var field in ChildrenAsync(item))
                {
                    var name = field.LocalName;
                    if (error is null && field.NamespaceURI.Length == 0
                        && name is ("nomSociete" or "capitalDetenu" or "nombreParts" or "evaluation")
                        && await ReadLeafTextAsync(field) is { Length: > 0 } value
                        && !fields.TryAdd(name, new HatvpField(value, $"{locator}/{name}")))
                    {
                        error = "L’export HATVP contient un champ de déclaration en double.";
                    }
                }

                if (error is not null || !fields.TryGetValue("nomSociete", out var issuer)
                    || UnavailableIssuerPattern().IsMatch(issuer.Value))
                {
                    continue;
                }

                var percentText = fields.GetValueOrDefault("capitalDetenu")?.Value;
                if (percentText is not null && percentText.EndsWith('%'))
                {
                    percentText = percentText[..^1].TrimEnd();
                }

                var percentage = ParseExactQuantity(percentText);
                participations.Add(new HatvpFinancialParticipation(issuer, percentage is <= 100 ? percentage : null,
                    ParseExactQuantity(fields.GetValueOrDefault("nombreParts")?.Value, integral: true),
                    ParseEuroValuation(fields.GetValueOrDefault("evaluation")?.Value), locator));
            }
        }

        // An explicit empty section takes precedence over any rows, even when the flag comes last.
        if (invalidEmpty)
        {
            return ([], "L’export HATVP contient un indicateur néant inattendu pour les participations financières.");
        }

        if (empty is "true" or "1")
        {
            return ([], null);
        }

        return (participations, error);
    }

    private static async Task<string?> ReadLeafTextAsync(XmlReader element)
    {
        using var subtree = element.ReadSubtree();
        await subtree.ReadAsync();
        var text = new StringBuilder();
        var leaf = true;
        while (await subtree.ReadAsync())
        {
            if (subtree.NodeType == XmlNodeType.Element)
            {
                leaf = false;
            }
            else if (leaf && subtree.HasValue)
            {
                text.Append(await subtree.GetValueAsync());
            }
        }

        return leaf ? text.ToString().Trim() : null;
    }

    private static decimal? ParseEuroValuation(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var match = EuroValuationPattern().Match(value);
        return match.Success ? ParseExactQuantity(match.Groups["amount"].Value) : null;
    }

    private static decimal? ParseExactQuantity(string? value, bool integral = false)
    {
        if (value is null || !(integral ? IntegerPattern() : QuantityPattern()).IsMatch(value))
        {
            return null;
        }

        var normalized = value.Replace(" ", "").Replace("\u00A0", "").Replace("\u202F", "").Replace(',', '.');
        var separator = normalized.IndexOf('.');
        var whole = (separator < 0 ? normalized : normalized[..separator]).TrimStart('0');
        var fraction = separator < 0 ? "" : normalized[(separator + 1)..].TrimEnd('0');
        var canonical = whole.Length == 0 ? "0" : whole;
        if (fraction.Length > 0)
        {
            canonical += "." + fraction;
        }

        // Decimal.TryParse may round input with more precision than decimal can represent.
        return decimal.TryParse(canonical, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quantity)
            && quantity.ToString("0.############################", CultureInfo.InvariantCulture) == canonical
            ? quantity : null;
    }

    [GeneratedRegex(@"\A" + QuantityFormat + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex QuantityPattern();

    [GeneratedRegex(@"\A" + IntegerFormat + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex IntegerPattern();

    [GeneratedRegex(@"\A(?:(?:€|EUR)\s*(?<amount>" + QuantityFormat + @")|(?<amount>" + QuantityFormat + @")\s*(?:€|EUR|euros?))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EuroValuationPattern();

    // The publication marker may follow a visible legal form.
    [GeneratedRegex(@"\[\s*donn[ée]es?\s+non\s+publi[ée]es?\s*\]|\A(?:n[ée]ant|aucune?|n/?a|sans objet|non\s+(?:renseign[ée]|communiqu[ée])e?s?|(?:donn[ée]es?\s+)?non\s+publi[ée]e?s?|occult[ée]e?s?)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnavailableIssuerPattern();

    private static bool IsElement(XmlReader reader, string name) =>
        reader.LocalName == name && reader.NamespaceURI.Length == 0;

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

    private static async Task ReadFieldAsync(
        XmlReader element, Dictionary<string, HatvpField> fields, string key, string locator)
    {
        using var subtree = element.ReadSubtree();
        await subtree.ReadAsync();
        var value = (await subtree.ReadElementContentAsStringAsync()).Trim();
        if (value.Length > 0 && !fields.TryAdd(key, new HatvpField(value, locator)))
        {
            throw new InvalidDataException("L’export HATVP contient un champ de déclaration en double.");
        }
    }

    private static HatvpDate? ParseDate(HatvpField? field)
    {
        if (field is null)
        {
            return null;
        }

        var culture = CultureInfo.InvariantCulture;
        if (DateTime.TryParseExact(field.Value, "dd/MM/yyyy HH:mm:ss", culture, DateTimeStyles.None, out var time))
        {
            return new HatvpDate(field.Value, time.ToString("yyyy-MM-dd'T'HH:mm:ss", culture), "second", time, time);
        }

        if (DateOnly.TryParseExact(field.Value, "dd/MM/yyyy", culture, DateTimeStyles.None, out var day))
        {
            return new HatvpDate(field.Value, day.ToString("yyyy-MM-dd", culture), "day",
                day.ToDateTime(TimeOnly.MinValue), day.ToDateTime(TimeOnly.MaxValue));
        }

        if (DateTime.TryParseExact(field.Value, "MM/yyyy", culture, DateTimeStyles.None, out var month))
        {
            var lastDay = new DateOnly(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));
            return new HatvpDate(field.Value, month.ToString("yyyy-MM", culture), "month",
                month, lastDay.ToDateTime(TimeOnly.MaxValue));
        }

        if (DateTime.TryParseExact(field.Value, "yyyy", culture, DateTimeStyles.None, out var year))
        {
            return new HatvpDate(field.Value, year.ToString("yyyy", culture), "year", year,
                new DateOnly(year.Year, 12, 31).ToDateTime(TimeOnly.MaxValue));
        }

        return new HatvpDate(field.Value, null, null, null, null);
    }

    // XmlReader has no cancellation token for asynchronous reads. Supply it at the
    // stream boundary and fingerprint the bytes as they pass through.
    private sealed class ExportStream(Stream input, CancellationToken cancellationToken) : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long BytesRead { get; private set; }
        public string FinishHash() => Convert.ToHexStringLower(hash.GetHashAndReset());
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken _) =>
            await ReadAsync(buffer.AsMemory(offset, count), default);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken _)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            if (BytesRead > MaxExportBytes)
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

internal sealed record HatvpSnapshot(
    SourceDocument Document, DateTimeOffset? ExportLastModified, IReadOnlyList<HatvpDeclaration> Declarations,
    int Received, int Excluded, int Rejected, int Duplicates);

internal sealed record HatvpDeclaration(
    HatvpField Uuid, HatvpField Version, HatvpField Type, HatvpField? TypeLabel, HatvpDate? FiledAt,
    HatvpField GivenName, HatvpField FamilyName, HatvpField? Mandate, HatvpField? PublicTitle,
    HatvpField? PublishedPublicTitle, HatvpField? MandateType, HatvpField? MandateOrganizationValue,
    HatvpField? MandateOrganizationCode, HatvpField? MandateOrganizationFieldLabel,
    HatvpDate? MandateStart, HatvpDate? MandateEnd, string Locator,
    IReadOnlyList<HatvpActivity> Activities)
{
    public IReadOnlyList<HatvpFinancialParticipation> FinancialParticipations { get; init; } = [];
}

internal sealed record HatvpFinancialParticipation(
    HatvpField Issuer, decimal? CapitalPercentage, decimal? ShareCount, decimal? ValuationEuro, string Locator);

internal sealed record HatvpActivity(
    string Kind, HatvpField? Title, HatvpField? Organization, HatvpDate? StartsAt, HatvpDate? EndsAt,
    HatvpField? Retained, string Locator);

internal sealed record HatvpField(string Value, string Locator);
internal sealed record HatvpDate(string SourceText, string? Value, string? Precision, DateTime? Earliest, DateTime? Latest);
