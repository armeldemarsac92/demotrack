using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static partial class BodaccAdministration
{
    internal const string Authorizations = "Canonical:BodaccAdministrationReading:Authorizations";
    private const string Producer = "Direction de l’information légale et administrative (DILA), BODACC";
    private const string License = "Licence ouverte Etalab 2.0";
    private const string Departure = @"partant(?:e)?|sortant(?:e)?|démissionnaire";
    private const string Start = @"en fonction le|depuis|à partir d[ue]";
    private const string End = @"jusqu['’]au|fin des fonctions le";
    private const string Effect = @"à compter du|(?:avec|à) effet (?:au|du|le)|prend effet le|date d['’]effet\s*:";
    private const string Modification = "modification le";
    private const string DatePrefix = $"{Start}|{End}|{Effect}|{Modification}";

    internal static string Fingerprint(BodaccNotice notice) => DocumentExtraction.Digest(JsonSerializer.Serialize(notice));

    internal static async Task<BodaccAdministrationFact[]> ReadAsync(IServiceProvider services, BodaccNotice notice,
        BodaccCompany company, CancellationToken token)
    {
        if (notice is not { Id: { Length: >= 10 and <= 32 } id, PublishedAt: { } date, Type: "annonce", Registry.Length: > 0 } ||
            id[0] is not ('A' or 'B' or 'C') || !id.Skip(1).All(char.IsAsciiDigit) ||
            notice.Family is not ("creation" or "modification") ||
            company is not { Type: "pm", Registration.Identifier: { } registration, Administration: { } excerpt } ||
            string.IsNullOrWhiteSpace(excerpt) || PrivateDetails().IsMatch(excerpt))
            return [];

        var configuration = services.GetRequiredService<IConfiguration>();
        var sha256 = Fingerprint(notice);
        var siren = registration.Replace(" ", "");
        if (Find(configuration, id, sha256) is not { } authorization ||
            !EntrepriseConnector.IsSiren(siren) || notice.Registry.Any(value => value?.Replace(" ", "") != siren) ||
            BodaccNotices.ReadEmbedded<BodaccPeople>(notice.People)?.Company is not
            { Type: "pm", Registration.Identifier: { } noticeRegistration, Administration: { } noticeExcerpt } ||
            noticeRegistration.Replace(" ", "") != siren || noticeExcerpt != excerpt ||
            services.GetService<DocumentExtraction>() is not { } extraction)
            return [];

        bool Permitted() => Find(configuration, id, sha256) == authorization;
        var sourceUrl = BodaccNotices.EvidenceUrl(id, includesModification: false);
        var input = JsonSerializer.Serialize(new
        {
            Contract = "document-v1",
            RequiresPermission = true,
            Authorization = authorization.Reference,
            authorization.Destination,
            Passages = new[] { excerpt },
            Notice = new DocumentNotice(Producer, License + ", https://www.etalab.gouv.fr/licence-ouverte-open-licence/"),
            Groups = Array.Empty<object>(),
            Aliases = new[] { $"document:{id}", $"document:bodacc:{id}", $"document:bodacc:{id}:{sha256}" }
        });
        var version = "administration:" + DocumentExtraction.Digest(input);
        await using var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token);
        DocumentApproval? approval;
        await using (var tx = await db.BeginTransactionAsync(token))
        {
            await SnapshotStore.LockSourceAsync(db, tx, "bodacc", token);
            if (!Permitted())
                return [];
            var args = new { id, date = date.ToDateTime(TimeOnly.MinValue), sha256, version, input, sourceUrl, Producer, License };
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                    collected_at, published_on, sha256, analysis_input)
                SELECT 'bodacc', @id, @version, @Producer, 'Administration d’un avis BODACC', @sourceUrl, @License,
                    statement_timestamp(), @date, @sha256, @input::jsonb
                WHERE NOT ingestion.bodacc_notice_withdrawn(@id)
                ON CONFLICT (source, external_id, version, sha256) DO NOTHING
                """, args, tx, cancellationToken: token));
            approval = await db.QuerySingleOrDefaultAsync<DocumentApproval>(new CommandDefinition("""
                SELECT d.id AS "DocumentId", d.sha256 AS "Sha256", d.input_sha256 AS "InputSha256"
                FROM ingestion.available_document_reading d JOIN ingestion.document doc USING (id)
                WHERE (d.source, doc.external_id, doc.version, d.sha256) = ('bodacc', @id, @version, @sha256)
                  AND NOT ingestion.bodacc_notice_withdrawn(@id)
                """, args, tx, cancellationToken: token));
            if (approval is null)
                return [];
            await tx.CommitAsync(token);
        }
        // The common stages use their own connections and take the withdrawal lock at binding.
        await db.CloseAsync();
        string? request;
        try
        {
            var reading = await extraction.ReadAsync(approval, Permitted, token, requireCurrentEdition: false);
            request = reading.Outcome == "normalized" ? reading.Request : null;
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            return [];
        }
        if (request is null || !Permitted())
            return [];

        var answer = await db.QuerySingleOrDefaultAsync<(Guid Attempt, string Facts, string Raw)>(new CommandDefinition("""
            SELECT normalized.attempt_id, normalized.facts::text, raw.anchored_facts::text
            FROM knowledge.document_normalized_facts normalized
            JOIN knowledge.document_raw_facts raw ON (raw.input_document_id, raw.id) =
                (normalized.document_id, normalized.raw_attempt_id)
            WHERE (normalized.document_id, normalized.sha256, normalized.input_sha256, normalized.request_key) =
                (@DocumentId, @Sha256, @InputSha256, @request) AND NOT ingestion.bodacc_notice_withdrawn(@id)
            """, new { approval.DocumentId, approval.Sha256, approval.InputSha256, request, id }, cancellationToken: token));
        if (answer.Facts is null || !Permitted())
            return [];

        var raw = JsonSerializer.Deserialize<RawFact[]>(answer.Raw)!;
        var fingerprint = DocumentExtraction.Digest(answer.Facts);
        return JsonSerializer.Deserialize<NormalizedFact[]>(answer.Facts, JsonSerializerOptions.Web)!
            .Select(fact => VerifiedFact(fact, raw, excerpt))
            .OfType<BodaccAdministrationFact>()
            .DistinctBy(fact => (fact.Holder, fact.Role, fact.Status, fact.ModificationDate, fact.StartDate, fact.EndDate, fact.EffectiveDate))
            .Select(fact => fact with
            {
                ReadingDocumentId = approval.DocumentId,
                ReadingAttemptId = answer.Attempt,
                ReadingInputSha256 = approval.InputSha256,
                ReadingFactsSha256 = fingerprint
            }).ToArray();
    }

    private static Transfer? Find(IConfiguration configuration, string id, string sha256)
    {
        var settings = configuration.GetSection("Canonical:DocumentAnalysis");
        if (settings["Region"] is not ("Europe" or "Global") ||
            string.IsNullOrWhiteSpace(settings["ProjectId"]))
            return null;

        var destination = DocumentExtraction.Digest(settings["Region"] + ":" + settings["ProjectId"]);
        var matches = configuration.GetSection(Authorizations).GetChildren()
            .Where(item => item["Id"] == id && item["Sha256"] == sha256).Take(2).ToArray();
        string[] fields = ["Id", "Sha256", "Destination", "Reference"];
        if (matches is not [var approval] || approval["Destination"] != destination ||
            approval["Reference"] is not { } reference || string.IsNullOrWhiteSpace(reference) ||
            approval.GetChildren().Any(item => !fields.Contains(item.Key, StringComparer.OrdinalIgnoreCase)))
            return null;

        return new Transfer(reference, destination);
    }

    private static BodaccAdministrationFact? VerifiedFact(NormalizedFact fact, RawFact[] raw, string excerpt)
    {
        if (fact is not { Modalite: "affirme", Titulaire: { } holder, Fonction: { } role } ||
            fact.N <= 0 || fact.N > raw.Length)
            return null;

        var status = fact.Nature switch
        {
            "nomination" => "appointment",
            "fin_fonctions" => "departure",
            "exercice" or "autre" => "mentioned",
            _ => null
        };
        if (status is null)
            return null;

        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var timeout = TimeSpan.FromSeconds(1);
        if (status == "departure")
            role = Regex.Replace(role, $@"\s+(?:\(\s*(?:{Departure})\s*\)|(?:{Departure}))\z", "", options, timeout);

        // Check the proposed relation in its source clause and in a direct citation.
        var name = LiteralPattern(holder);
        var title = LiteralPattern(role);
        var qualifier = $@"(?:\s*\(\s*(?<departure>{Departure})\s*\)|\s+(?<departure>{Departure}))";
        const string civil = @"(?:(?:M\.|Mme|Monsieur|Madame)\s+)?";
        const string action = @"(?<departure>n['’]est plus|cesse ses fonctions de)|(?<appointment>devient|est nommé(?:e)?|a été nommé(?:e)?)|est";
        var field = $@"(?:(?<departure>départ|démission|révocation)|(?<appointment>nomination))\s+(?:de\s+)?";
        var pair = $@"(?:(?:{field})?{title}{qualifier}?\s*:\s*{civil}{name}{qualifier}?|{civil}{name}\s+(?:{action})\s+{title})";
        var relation = new Regex($@"(?:\A|(?<=[;.,\n]))\s*(?<pair>{pair})(?=\s*(?:\z|[;,\.\n]|{DatePrefix}))", options, timeout);
        var source = relation.Matches(excerpt);
        foreach (var citation in raw[fact.N - 1].Citations)
        {
            var offset = excerpt.IndexOf(citation.Quote, StringComparison.Ordinal);
            if (citation.Passage != 1 || offset < 0)
                continue;
            foreach (Match match in source)
            {
                var evidenced = match.Groups["departure"].Success ? "departure" :
                    match.Groups["appointment"].Success ? "appointment" : "mentioned";
                var linked = match.Groups["pair"];
                var end = linked.Index + linked.Length - offset;
                if (evidenced != status || linked.Index < offset || end > citation.Quote.Length)
                    continue;

                var tail = citation.Quote[end..];
                DateOnly? Explicit(CitedDate? candidate, string prefix)
                {
                    if (DocumentNormalization.CheckDate([citation], candidate) is not { Texte: { } text, Valeur.Length: 10 } date)
                        return null;

                    var firstDigit = text.AsSpan().IndexOfAnyInRange('0', '9');
                    var literal = firstDigit >= 0 ? LiteralPattern(text[firstDigit..]) : "";
                    return literal.Length > 0 && Regex.IsMatch(tail, $@"\A\s*,?\s*(?:{prefix})\s+{literal}(?!\d)", options, timeout)
                        ? DateOnly.ParseExact(date.Valeur!, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
                }

                return new BodaccAdministrationFact(holder, role, evidenced, Explicit(fact.Date, Modification),
                    Explicit(fact.Debut, Start), Explicit(fact.Fin, End),
                    evidenced is "appointment" or "departure" ? Explicit(fact.Date, Effect) : null, citation.Quote);
            }
        }
        return null;
    }

    private static string LiteralPattern(string value) =>
        string.Join(@"\s+", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape));

    private sealed record Transfer(string Reference, string Destination);

    [GeneratedRegex(@"@|https?://|\b(?:né(?:e)?\s+(?:le|à|en|de)|date de naissance|demeurant|domicilié(?:e)?|domicile personnel|résidant|habitant|adresse personnelle|numéro de sécurité sociale|téléphone|courriel|condamnation|condamné(?:e)?|incarcéré(?:e)?|état de santé)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PrivateDetails();
}
