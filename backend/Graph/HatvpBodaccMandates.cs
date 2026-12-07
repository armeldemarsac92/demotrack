using System.Globalization;
using Demotrack.Ingestion;
using Neo4j.Driver;

namespace Demotrack.Graph;

internal sealed record HatvpBodaccMandate(string PositionId, string GivenName, string FamilyName, string OrganizationName,
    string DeclaredTitle, DateOnly From, DateOnly Through);

internal sealed partial class GraphStore
{
    internal const string HatvpBodaccSource = "hatvp-bodacc";
    private const int HatvpBodaccMaxUnconfirmedAttempts = 3;

    private static string CurrentHatvpCorporateMandate => $$"""
        MATCH (hatvp:SourceState {id: 'hatvp'})
        MATCH (candidatePosition:Position {kind: 'management', status: 'declared'})-[declarationRole:SUPPORTED_BY]->
            (candidateDocument:SourceDocument {id: hatvp.currentDocumentId, connector: 'hatvp', imported: true})
        WHERE NOT coalesce(hatvp.internalOnly, false) AND NOT coalesce(candidateDocument.internalOnly, false)
            AND candidatePosition.sector IS NULL AND NOT coalesce(candidatePosition.dateConflict, false)
            AND declarationRole.nature = 'declaration' AND NOT coalesce(declarationRole.dateConflict, false)
            AND declarationRole.locator CONTAINS '/participationDirigeantDto/items['
            AND candidatePosition.startDate IS NOT NULL AND candidatePosition.endDate IS NOT NULL
            AND declarationRole.filedAt IS NOT NULL
            AND NOT EXISTS { MATCH (:Withdrawal {id: candidateDocument.id}) }
        MATCH (declarant:Person)-[:HELD]->(candidatePosition)-[candidateRelation:AT]->(candidateOrganization:Organization)
        MATCH (candidatePosition)-[:DECLARED_IN]->(declaration:Declaration)-[filing:SUPPORTED_BY]->(candidateDocument)
        MATCH (declarant)-[:DECLARED]->(declaration)
        MATCH (candidateOrganization)-[:DESCRIBED_BY]->(candidateRecord:OrganizationRecord)
            -[candidateProof:SUPPORTED_BY {positionId: candidatePosition.id}]->(candidateDocument)
        WHERE filing.mandateNameKey IS NOT NULL AND declaration.externalId = declarationRole.externalId
            AND declaration.version = declarationRole.version AND candidateRecord.documentId = candidateDocument.id
            AND candidateRecord.siret IS NULL AND candidateRecord.siren IS NULL
            AND candidateProof.locator = declarationRole.locator AND candidateProof.nature = 'declaration'
            AND candidateProof.externalId = declarationRole.externalId AND candidateProof.version = declarationRole.version
            AND (candidateRelation.documentId IS NULL OR candidateRelation.documentId = candidateDocument.id)
            AND {{PositionNotWithdrawn("candidatePosition")}}
            AND none(id IN [candidateRecord.id, declarant.id, candidateOrganization.id, declaration.id,
                '{{HatvpParliamentTuplePrefix}}' + declaration.externalId + ':' + declaration.version]
                WHERE EXISTS { MATCH (:Withdrawal {id: id}) })
        """;

    private static string HatvpBodaccDue => $$"""
        {{CurrentHatvpCorporateMandate}}
        WITH * WHERE toLower(trim(candidatePosition.title)) IN $titles
        WITH *, {{LatestPossibleDay("candidatePosition.startDate")}} AS fromDay,
            {{EarliestPossibleDay("candidatePosition.endDate")}} AS endDay,
            date(left(declarationRole.filedAt, 10)) AS filedDay
        WITH *, CASE WHEN endDay < filedDay THEN endDay ELSE filedDay END AS throughDay
        WHERE fromDay < throughDay
        OPTIONAL MATCH (check:SyncCheck {source: '{{HatvpBodaccSource}}:' + candidatePosition.id})
        WITH * WHERE check IS NULL OR check.mandateNameKey <> filing.mandateNameKey
            OR check.through <> toString(throughDay) OR check.filedAt <> filing.filedAt
            OR (datetime(check.nextCheckAt) <= datetime($now)
                AND (check.siren IS NOT NULL OR check.attempts < $maxAttempts))
        """;

    public async Task<HatvpBodaccMandate[]> HatvpBodaccMandatesDueAsync(string[] titles, int limit, DateTimeOffset now,
        CancellationToken token)
    {
        var rows = await ExecuteAsync(
            $$"""
            {{HatvpBodaccDue}}
            RETURN DISTINCT candidatePosition.id AS positionId, filing.givenName AS givenName, filing.familyName AS familyName,
                candidateRecord.name AS organization, candidatePosition.title AS title, toString(fromDay) AS fromDay,
                toString(throughDay) AS throughDay, check.checkedAt AS lastChecked
            ORDER BY lastChecked IS NULL, lastChecked, throughDay DESC, positionId LIMIT $limit
            """, new { titles, limit, now = now.ToString("O"), maxAttempts = HatvpBodaccMaxUnconfirmedAttempts }, write: false, token);
        return rows.Select(row => new HatvpBodaccMandate(row["positionId"].As<string>(), row["givenName"].As<string>(),
            row["familyName"].As<string>(), row["organization"].As<string>(), row["title"].As<string>(),
            DateOnly.ParseExact(row["fromDay"].As<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateOnly.ParseExact(row["throughDay"].As<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture))).ToArray();
    }

    public async Task<long> CountDueHatvpBodaccMandatesAsync(string[] titles, DateTimeOffset now, CancellationToken token)
    {
        var rows = await ExecuteAsync($$"""
            {{HatvpBodaccDue}}
            RETURN count(DISTINCT candidatePosition) AS ready
            """, new { titles, now = now.ToString("O"), maxAttempts = HatvpBodaccMaxUnconfirmedAttempts }, write: false, token);
        return rows.Single()["ready"].As<long>();
    }

    public async Task<string?> RecordHatvpBodaccMandateAsync(HatvpBodaccMandate mandate, BiographyOrganizationAttestation? attestation,
        bool incompleteHistory, DateTimeOffset started, DateTimeOffset finished, CancellationToken token)
    {
        var rows = await ExecuteAsync(
            $$"""
            MATCH (hatvp:SourceState {id: 'hatvp'})
            SET hatvp.lockVersion = coalesce(hatvp.lockVersion, 0) + 1
            WITH hatvp
            MATCH (candidatePosition:Position {id: $positionId})
            {{CurrentHatvpCorporateMandate}}
            WITH * WHERE filing.givenName = $givenName AND filing.familyName = $familyName
                AND candidateRecord.name = $organization AND candidatePosition.title = $title
                AND {{LatestPossibleDay("candidatePosition.startDate")}} = date($from)
                AND {{EarliestPossibleDay("candidatePosition.endDate")}} >= date($through)
                AND date(left(declarationRole.filedAt, 10)) >= date($through)
                AND date($through) IN [{{EarliestPossibleDay("candidatePosition.endDate")}}, date(left(declarationRole.filedAt, 10))]
            MERGE (check:SyncCheck {source: '{{HatvpBodaccSource}}:' + candidatePosition.id})
            SET check.lockVersion = coalesce(check.lockVersion, 0) + 1
            WITH * WHERE check.checkedAt IS NULL OR datetime(check.checkedAt) <= datetime($started)
            WITH *, CASE WHEN $siren IS NOT NULL THEN 0
                    WHEN check.mandateNameKey = filing.mandateNameKey AND check.through = $through THEN coalesce(check.attempts, 0) + 1
                    ELSE 1 END AS attempts,
                $siren IS NOT NULL AND (check.siren IS NULL OR check.siren <> $siren
                    OR check.mandateNameKey <> filing.mandateNameKey OR check.through <> $through) AS requestRegistry
            MERGE (check)-[:CHECKS_MANDATE]->(candidatePosition)
            SET check.attempts = attempts,
                check.mandateNameKey = filing.mandateNameKey, check.through = $through,
                check.declarationId = declaration.id, check.declarantId = declarant.id, check.filedAt = filing.filedAt,
                check.checkedAt = $finished, check.nextCheckAt = $next,
                check.siren = $siren, check.status = CASE WHEN $siren IS NOT NULL THEN 'corroborated'
                    WHEN $incompleteHistory THEN 'incomplete-history'
                    WHEN attempts >= $maxAttempts THEN 'rejected' ELSE 'awaiting-evidence' END
            WITH check, requestRegistry
            CALL (check) {
                MATCH (check)-[prior:IDENTIFIER_SUPPORTED_BY]->(:SourceDocument)
                DELETE prior
            }
            FOREACH (reference IN $sources |
                MERGE (evidence:SourceDocument {id: reference.id})
                ON CREATE SET evidence += reference.properties
                MERGE (check)-[identifier:IDENTIFIER_SUPPORTED_BY]->(evidence)
                SET identifier.locator = reference.locator, identifier.nature = reference.nature,
                    identifier.recordUrl = reference.recordUrl
            )
            FOREACH (_ IN CASE WHEN requestRegistry THEN [1] ELSE [] END |
                MERGE (schedule:SourceSchedule {id: 'entreprises'})
                ON CREATE SET schedule.hourUtc = 5, schedule.cadenceDays = 1, schedule.consecutiveFailures = 0,
                    schedule.nextDueAt = datetime.realtime('+00:00')
                SET schedule.requestedAt = datetime.realtime('+00:00')
            )
            RETURN check.status AS outcome
            """, new
            {
                positionId = mandate.PositionId, givenName = mandate.GivenName, familyName = mandate.FamilyName,
                organization = mandate.OrganizationName, title = mandate.DeclaredTitle,
                from = mandate.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                through = mandate.Through.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                started = started.ToString("O"), finished = finished.ToString("O"), next = finished.AddDays(30).ToString("O"),
                siren = attestation?.Siren, incompleteHistory, maxAttempts = HatvpBodaccMaxUnconfirmedAttempts,
                sources = attestation?.Sources.Select(evidence => new Dictionary<string, object?>
                {
                    ["id"] = evidence.Document.Id, ["properties"] = SourceDocumentProperties(evidence.Document),
                    ["locator"] = evidence.Locator, ["nature"] = evidence.Nature, ["recordUrl"] = evidence.RecordUrl
                }).ToArray() ?? []
            }, write: true, token);
        return rows.SingleOrDefault()?["outcome"] as string;
    }

    private static string DocumentaryBodaccEmployers(bool scoped) => $$"""
        MATCH (check:SyncCheck {status: 'corroborated'})-[:CHECKS_MANDATE]->(candidatePosition:Position)-[:AT]->
            (candidateOrganization{{(scoped ? "" : ":Organization")}})
        MATCH (hatvp:SourceState {id: 'hatvp'})
        MATCH (declaration:Declaration {id: check.declarationId})-[filing:SUPPORTED_BY]->
            (candidateDocument:SourceDocument {id: hatvp.currentDocumentId, connector: 'hatvp', imported: true})
        MATCH (candidateOrganization)-[:DESCRIBED_BY]->(candidateRecord:OrganizationRecord {documentId: candidateDocument.id})
            -[candidateProof:SUPPORTED_BY {positionId: candidatePosition.id}]->(candidateDocument)
        WHERE check.siren IS NOT NULL AND check.mandateNameKey = filing.mandateNameKey AND check.filedAt = filing.filedAt
            AND NOT coalesce(hatvp.internalOnly, false) AND NOT coalesce(candidateDocument.internalOnly, false)
            AND candidateRecord.siret IS NULL AND candidateRecord.siren IS NULL
            AND NOT EXISTS {
                MATCH (removed:Withdrawal) WHERE removed.id IN [check.siren, check.declarantId, check.declarationId,
                    candidatePosition.id, candidatePosition.legacyId, candidatePosition.previousId,
                    candidateOrganization.id, candidateRecord.id, candidateDocument.id,
                    '{{HatvpParliamentTuplePrefix}}' + declaration.externalId + ':' + declaration.version]
            }
        MATCH (check)-[identifier:IDENTIFIER_SUPPORTED_BY]->(evidence:SourceDocument)
        WHERE identifier.nature IN ['official-act', 'administrative'] AND trim(identifier.locator) <> ''
            AND NOT coalesce(evidence.internalOnly, false)
            AND {{VisibleIdentifierDocument("evidence")}}
        WITH candidateOrganization, candidateRecord, candidateDocument, candidatePosition, candidateProof, check, identifier, evidence
        ORDER BY evidence.publishedAt, evidence.id
        WITH candidateOrganization, candidateRecord, candidateDocument, candidatePosition, candidateProof, check,
            collect(DISTINCT identifier.nature) AS natures, max(evidence.publishedAt) AS observedOn,
            collect(evidence {.*, locator: identifier.locator, nature: identifier.nature,
                recordUrl: identifier.recordUrl, publicReference: false}) AS sources
        WHERE size(sources) = 2 AND size(natures) = 2
        RETURN {{(scoped ? "" : "candidateOrganization, ")}}candidateRecord, candidateDocument, candidatePosition, candidateProof,
            {siren: check.siren, observedOn: observedOn, sources: sources} AS verified
        """;
}
