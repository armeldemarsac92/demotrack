using System.Globalization;
using Demotrack.Ingestion;
using Neo4j.Driver;

namespace Demotrack.Graph;

internal sealed record DilaJorfIdentityCandidate(
    string DilaPersonId, string DilaPositionId, string DilaOrganizationId, string DilaDocumentId,
    string DilaLocator, string DilaName, string DilaRole, string DilaOrganization, string DilaEvidenceDate,
    string JorfPersonId, string JorfDecisionId, string JorfTextId, string JorfArticleId, string JorfDocumentId,
    string JorfLocator, string JorfName, string JorfRole, string JorfExcerpt, string JorfEffectiveDate,
    string JorfPublicationDate, string OfficialReference);

internal sealed record DilaJorfIdentityReview(string[] AffectedPeople, DilaJorfIdentityCandidate[] Corroborated);

internal sealed partial class GraphStore
{
    private const string DilaJorfOfficialReference = @"https?://(?:www\.)?legifrance\.gouv\.fr/(?:" +
        @"(?:jorf/id/|loda/id/|jorf/texte_jo/)JORFTEXT[0-9]{12}/?(?:#[^\s]*)?|" +
        @"affichTexte\.do\?cidTexte=JORFTEXT[0-9]{12}(?:&(?:dateTexte|categorieLien|oldAction|fastReqId|fastPos)=[a-zA-Z0-9_%-]*)*(?:#[^\s]*)?)";

    private static string DilaJorfName(string name) => $$"""
        reduce(full = '', part IN split(normalize(toLower(
            replace(replace(replace(replace(replace({{name}}, '’', "'"), '‐', '-'), '‑', '-'), '\t', ' '), '\u00a0', ' ')
        )), ' ') | CASE WHEN part = '' THEN full WHEN full = '' THEN part ELSE full + ' ' + part END)
        """;

    private static string DilaJorfCandidateProofs => $$"""
        CALL () {
            MATCH (archive:SourceDocument {connector: 'jorf', imported: true})
            WHERE archive.id IN coalesce($jorfDocumentIds, [])
                AND NOT EXISTS { MATCH (:Withdrawal {id: archive.id}) }
            MATCH (archive)<-[:SUPPORTED_BY]-(fact:Decision)-[:ESTABLISHED_BY]->(target:LegalText)
            MATCH (name:Person)-[:SUBJECT_OF]->(fact)
            WHERE fact.kind IN ['nomination', 'fin_fonctions'] AND name.name IS NOT NULL
            RETURN collect(DISTINCT target.id) AS targetedTexts,
                collect(DISTINCT CASE WHEN fact.kind = 'fin_fonctions' THEN {{DilaJorfName("name.name")}} END) AS targetedNames
        }
        MATCH (directory:SourceState {id: 'dila'})
        MATCH (dilaDocument:SourceDocument {id: directory.currentDocumentId, connector: 'dila', imported: true})
        MATCH (dilaPerson:Person)-[:HELD]->(position:Position)-[assignment:SUPPORTED_BY]->(dilaDocument)
        MATCH (position)-[:AT]->(organization:Organization)
            -[:DESCRIBED_BY]->(service:OrganizationRecord {documentId: dilaDocument.id})-[:SUPPORTED_BY]->(dilaDocument)
        WHERE assignment.locator IS NOT NULL AND position.title IS NOT NULL AND service.name IS NOT NULL
            AND dilaPerson.givenName IS NOT NULL AND dilaPerson.familyName IS NOT NULL
            AND none(id IN [dilaPerson.id, position.id, organization.id, dilaDocument.id, service.id]
                WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
        WITH *, [ref IN assignment.references WHERE ref =~ $officialReference |
            { url: ref, textId: 'JORFTEXT' + substring(split(ref, 'JORFTEXT')[1], 0, 12) }] AS references,
            dilaPerson.givenName + ' ' + dilaPerson.familyName AS dilaName
        UNWIND references AS reference
        MATCH (:LegalText {id: reference.textId})
        WITH dilaDocument, targetedTexts, targetedNames, dilaPerson, dilaName, position, organization, service, assignment,
            collect(DISTINCT reference) AS references
        WITH dilaDocument, targetedTexts, targetedNames,
            collect({ personId: dilaPerson.id, name: dilaName, positionId: position.id, organizationId: organization.id,
                role: position.title, organization: service.name, locator: assignment.locator, references: references,
                normalizedName: {{DilaJorfName("dilaName")}} }) AS assignments
        WITH dilaDocument, assignments, [a IN assignments
            WHERE ($dilaPersonId IS NULL OR a.personId = $dilaPersonId)
                AND ($jorfDocumentIds IS NULL OR a.normalizedName IN targetedNames
                    OR any(ref IN a.references WHERE ref.textId IN targetedTexts))] AS affected
        WITH dilaDocument, assignments, [a IN affected | a.personId] AS affectedIds,
            [a IN affected | a.normalizedName] AS affectedNames,
            reduce(ids = [], a IN affected | ids + [ref IN a.references | ref.textId]) AS relatedTexts
        CALL (affectedNames) {
            MATCH (jorfPerson:Person)-[:SUBJECT_OF]->(decision:Decision {kind: 'fin_fonctions'})
                -[:ESTABLISHED_BY]->(text:LegalText)
            WITH text, decision, jorfPerson, {{DilaJorfName("jorfPerson.name")}} AS normalizedName
            WHERE normalizedName IN affectedNames
            RETURN collect({ text: text, decision: decision, person: jorfPerson, normalizedName: normalizedName }) AS cessations
        }
        UNWIND assignments AS a
        WITH dilaDocument, a, cessations, a.personId IN affectedIds AS isAffected,
            [ref IN a.references WHERE ref.textId IN relatedTexts] AS relevantReferences
        WHERE isAffected OR size(relevantReferences) > 0
        OPTIONAL CALL (a, isAffected, relevantReferences, cessations) {
            CALL (a, isAffected, relevantReferences, cessations) {
                UNWIND relevantReferences AS reference
                MATCH (text:LegalText {id: reference.textId})<-[:ESTABLISHED_BY]-(decision:Decision)
                    <-[:SUBJECT_OF]-(jorfPerson:Person)
                RETURN text, decision, jorfPerson, reference.url AS reference
                UNION ALL
                UNWIND cessations AS cessation
                WITH a, cessation WHERE isAffected AND cessation.normalizedName = a.normalizedName
                    AND none(ref IN a.references WHERE ref.textId = cessation.text.id)
                RETURN cessation.text AS text, cessation.decision AS decision, cessation.person AS jorfPerson, null AS reference
            }
            MATCH (decision)-[proof:SUPPORTED_BY]->(jorfDocument:SourceDocument {connector: 'jorf', imported: true})
            WHERE decision.kind IN ['nomination', 'fin_fonctions'] AND proof.excerpt IS NOT NULL
                AND proof.locator IS NOT NULL AND proof.articleId IS NOT NULL AND jorfPerson.name IS NOT NULL
                AND none(id IN [jorfPerson.id, decision.id, text.id, proof.articleId, jorfDocument.id]
                    WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
            RETURN text, decision, jorfPerson, reference, proof, jorfDocument
        }
        RETURN DISTINCT a.personId AS dilaPersonId, a.positionId AS positionId, a.organizationId AS organizationId,
            dilaDocument.id AS dilaDocumentId, a.locator AS dilaLocator, a.name AS dilaName, a.role AS role,
            a.organization AS organization, dilaDocument.publishedAt AS evidenceDate, reference, isAffected,
            jorfPerson.id AS jorfPersonId, decision.id AS decisionId, text.id AS textId,
            proof.articleId AS articleId, jorfDocument.id AS jorfDocumentId, proof.locator AS jorfLocator,
            jorfPerson.name AS jorfName, proof.excerpt AS excerpt, proof.effectiveAt AS effectiveDate,
            proof.publishedAt AS publicationDate, decision.kind AS kind
        ORDER BY jorfDocumentId, reference
        """;

    internal async Task<DilaJorfIdentityReview> ReviewDilaJorfIdentitiesAsync(
        CancellationToken cancellationToken, string? dilaPersonId = null, IReadOnlyList<string>? jorfDocumentIds = null)
    {
        using var activity = Telemetry.Activities.StartActivity("identity.candidate.discovery");
        var rows = await ExecuteAsync(DilaJorfCandidateProofs,
            new { officialReference = DilaJorfOfficialReference, jorfDocumentIds, dilaPersonId }, write: false, cancellationToken);
        var review = QualifyDilaJorfProofs(rows);
        activity?.SetTag("identity.affected", review.AffectedPeople.Length);
        activity?.SetTag("identity.corroborated", review.Corroborated.Length);
        return review;
    }

    private static DilaJorfIdentityReview QualifyDilaJorfProofs(IReadOnlyList<IRecord> rows)
    {
        var affected = rows.Where(row => Equals(row["isAffected"], true))
            .Select(row => (string)row["dilaPersonId"]).ToHashSet(StringComparer.Ordinal);
        var proofs = rows.Where(row => row["decisionId"] is not null).ToArray();
        // A corrected archive can replace a role with one the directory cannot corroborate.
        // Compare each article's source facts before filtering by the directory role.
        var revisedArticles = proofs.GroupBy(row => (Text: (string)row["textId"], Article: (string)row["articleId"]))
            .Where(article =>
            {
                var revisions = article.GroupBy(row => (string)row["jorfDocumentId"])
                    .Select(archive => archive.Select(row => new
                    {
                        Decision = (string)row["decisionId"], Excerpt = (string)row["excerpt"],
                        EffectiveDate = row["effectiveDate"], PublicationDate = row["publicationDate"]
                    }).ToHashSet()).ToArray();
                return revisions.Skip(1).Any(revision => !revisions[0].SetEquals(revision));
            }).Select(article => article.Key).ToHashSet();
        var corroborations = proofs
            .Select(row => (Row: row, Appointment: JorfAppointmentEvidence.Read(
                (string)row["excerpt"], (string)row["jorfName"], (string)row["kind"],
                (string)row["role"], (string)row["organization"])))
            .Where(entry => entry.Appointment is not null).ToArray();

        var decisionsWithMultipleAssignments = corroborations.GroupBy(entry => (string)entry.Row["decisionId"])
            .Where(group => group.Select(entry => (string)entry.Row["positionId"]).Distinct().Skip(1).Any())
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var result = new List<DilaJorfIdentityCandidate>();
        foreach (var assignment in corroborations.Where(entry => affected.Contains((string)entry.Row["dilaPersonId"]))
            .GroupBy(entry => (string)entry.Row["positionId"]))
        {
            var appointments = assignment.Where(entry => Equals(entry.Row["kind"], "nomination")).ToArray();
            if (appointments.Length == 0)
            {
                continue;
            }

            var (row, appointment) = appointments[0];
            var decisionId = (string)row["decisionId"];
            if (decisionsWithMultipleAssignments.Contains(decisionId)
                || revisedArticles.Contains(((string)row["textId"], (string)row["articleId"]))
                || appointments.Any(other => !Equals(other.Row["decisionId"], decisionId)
                    || !Equals(other.Row["jorfPersonId"], row["jorfPersonId"])
                    || !Equals(other.Row["organizationId"], row["organizationId"])
                    || !Equals(other.Row["articleId"], row["articleId"]) || !Equals(other.Row["textId"], row["textId"])
                    || !Equals(other.Row["excerpt"], row["excerpt"]) || !Equals(other.Row["effectiveDate"], row["effectiveDate"])
                    || !Equals(other.Row["publicationDate"], row["publicationDate"]))
                || !JorfAppointmentEvidence.SameName((string)row["dilaName"], (string)row["jorfName"])
                || !TryReadEvidenceDate(row["evidenceDate"], out var observed)
                || !TryReadEvidenceDate(row["effectiveDate"], out var effective) || appointment!.EffectiveDate != effective
                || effective > observed
                || !TryReadEvidenceDate(row["publicationDate"], out var published) || published > observed
                || assignment.Any(other => Equals(other.Row["kind"], "fin_fonctions")
                    && JorfAppointmentEvidence.SameName((string)row["dilaName"], (string)other.Row["jorfName"])
                    && (other.Appointment!.EffectiveDate is { } ended
                        ? ended >= effective && ended <= observed
                        : other.Row["reference"] is string)))
            {
                continue;
            }

            result.Add(new DilaJorfIdentityCandidate(
                (string)row["dilaPersonId"], assignment.Key, (string)row["organizationId"], (string)row["dilaDocumentId"],
                (string)row["dilaLocator"], (string)row["dilaName"], (string)row["role"], (string)row["organization"],
                (string)row["evidenceDate"], (string)row["jorfPersonId"], decisionId, (string)row["textId"],
                (string)row["articleId"], (string)row["jorfDocumentId"], (string)row["jorfLocator"], (string)row["jorfName"],
                appointment!.Role, (string)row["excerpt"], (string)row["effectiveDate"], (string)row["publicationDate"],
                (string)row["reference"]));
        }

        return new DilaJorfIdentityReview(affected.ToArray(), result.ToArray());
    }

    private static bool TryReadEvidenceDate(object? value, out DateOnly date) =>
        DateOnly.TryParseExact(value as string, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
