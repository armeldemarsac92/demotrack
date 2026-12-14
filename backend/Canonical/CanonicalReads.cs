using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record Hearing(string? On);

internal sealed class CanonicalReads(NpgsqlDataSource dataSource)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaxEncodedKeyLength = 2048;

    public static void MapCanonicalReads(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        CanonicalGraph.Map(routes);
        routes.MapGet("/entities/{id:guid}", async (Guid id, CanonicalReads reads, CancellationToken token) =>
        {
            var entity = await reads.EntityAsync(id, token);
            return entity is null ? Results.NotFound() : Results.Ok(entity);
        });

        routes.MapGet("/entities/{id:guid}/legal-unit", async (Guid id, CanonicalReads reads, CancellationToken token) =>
        {
            var match = await reads.LegalUnitAsync(id, token);
            return match is null ? Results.NotFound() : Results.Ok(match);
        });

        routes.MapGet("/entities/{id:guid}/positions", async (Guid id, long? after, int? limit, CanonicalReads reads,
            CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
                return Results.BadRequest();

            var (items, next) = await reads.PositionsAsync(id, after ?? 0, limit ?? 25, token);
            return Results.Ok(new { items, next });
        });

        routes.MapGet("/sources/{id}", async (string id, CanonicalReads reads, CancellationToken token) =>
        {
            var reference = ParseReference(id);
            if (reference is null)
                return Results.NotFound();

            var evidence = await reads.EvidenceAsync(reference, token);
            return evidence is null ? Results.NotFound() : Results.Ok(new
            {
                id,
                evidence.Title,
                evidence.Producer,
                dataset = reference.Source,
                evidence.ExternalId,
                reference.ObservationKey,
                evidence.Url,
                evidence.Version,
                evidence.License,
                evidence.CollectedAt,
                evidence.PublishedAt,
                evidence.UpdatedAt,
                evidence.ObservedAt,
                evidence.Locator,
                evidence.References,
                nature = evidence.AssertionKind switch
                {
                    "official_record" => "administrative",
                    "official_decision" => "official-act",
                    "declaration" => "declaration",
                    _ => "observation"
                }
            });
        });
    }

    private static bool IsSourceKey(string source) =>
        source.Length is >= 1 and <= 64 && source.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static ProofReference? ParseReference(string id)
    {
        if (id.Length > 2200 || id.Split(':') is not ["pg1", var kind, var source, var version, var key]
            || !IsSourceKey(source) || !PositiveNumber(version, out var revision)
            || key.Length is < 1 or > MaxEncodedKeyLength || key.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            return null;

        long? edgeId = null;
        if (kind.StartsWith("edge-", StringComparison.Ordinal) && PositiveNumber(kind[5..], out var edge))
            edgeId = edge;
        else if (kind is not ("position" or "organization"))
            return null;

        try
        {
            var bytes = WebEncoders.Base64UrlDecode(key);
            if (WebEncoders.Base64UrlEncode(bytes) != key)
                return null;

            var observationKey = StrictUtf8.GetString(bytes);
            return observationKey.Contains('\0') ? null : new ProofReference(kind, source, revision, observationKey, edgeId);
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool PositiveNumber(string value, out long number) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0 && value[0] != '0';

    private async Task<EntityDetail?> EntityAsync(Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<EntityDetail>(new CommandDefinition("""
            SELECT identity.entity_id AS Id, identity.kind, identity.display_name AS Name, identity.source,
                   identity.source_entity_id AS SourceId, identity.revision, evidence.assertion_kind AS AssertionKind,
                   evidence.external_id AS ObservationKey, evidence.source_record_id AS SourceRecordId,
                   evidence.locator, evidence.observed_on::text AS ObservedOn,
                   document.producer, document.title AS Document, document.url AS DocumentUrl,
                   document.external_id AS DocumentKey, document.version AS DocumentVersion,
                   document.sha256 AS DocumentSha256, document.license, evidence.document_references AS OtherReferences,
                   evidence.kind AS EvidenceKind, 'source_identity' AS IdentityState
            FROM read_model.identity AS identity
            JOIN knowledge.published_revision AS current ON current.visible AND (current.source, current.revision) = (identity.source, identity.revision)
            CROSS JOIN LATERAL (
                SELECT * FROM ingestion.public_observation WHERE id = identity.observation_id LIMIT 1
            ) AS evidence
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = identity.observation_id
            JOIN ingestion.document AS document ON (document.source, document.id) =
                (identity.source, coalesce(linked.document_id, identity.document_id))
            WHERE identity.entity_id = @id
            """, new { id }, commandTimeout: 2, cancellationToken: token));
    }

    // Bind both participants before checking visibility. An observation id alone lets the
    // planner evaluate identity restrictions across the whole corpus.
    private const string PositionEvidence = """
        JOIN ingestion.observation AS evidence ON evidence.id = position.observation_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = position.observation_id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (position.source, coalesce(linked.document_id, position.document_id))
        CROSS JOIN LATERAL (
            SELECT display_name FROM read_model.projected_identity
            WHERE (entity_id, source) = (position.person_id, position.source)
              AND (revision = position.revision OR EXISTS (
                  SELECT FROM knowledge.document_support s
                  WHERE s.source = position.source AND s.external_id = position.external_id
                    AND s.original_observation_id IS NOT NULL AND s.withdrawn_at IS NULL))
            LIMIT 1
        ) AS person
        CROSS JOIN LATERAL (
            SELECT display_name FROM read_model.projected_identity
            WHERE (entity_id, source, revision) = (position.organization_id, position.source, position.revision)
            UNION ALL
            SELECT NULL WHERE position.organization_id IS NULL
            LIMIT 1
        ) AS organization
        """;

    private const string VisiblePosition = """
        FROM candidate
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.position
            WHERE (observation_id, person_id) = (candidate.id, candidate.person_id)
              AND organization_id IS NOT DISTINCT FROM candidate.organization_id
            LIMIT 1
        ) AS position
        JOIN knowledge.published_revision AS current ON current.visible AND (current.source, current.revision) = (position.source, position.revision)
        """ + "\n" + PositionEvidence;

    private async Task<(IReadOnlyList<PositionDetail> Items, long? Next)> PositionsAsync(
        Guid id, long after, int size, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);

        // Advance over withdrawn candidates, but only expose the last displayed key as a cursor.
        var keys = new List<long>(size + 1);
        var chunk = size + 1;
        while (keys.Count <= size)
        {
            var candidates = (await connection.QueryAsync<(long Id, bool Visible)>(new CommandDefinition("""
                WITH candidate AS MATERIALIZED (
                    (SELECT observation_id AS id, person_id, organization_id
                     FROM read_model.projected_position
                     WHERE person_id = @id AND observation_id > @after
                     ORDER BY observation_id LIMIT @chunk)
                    UNION
                    (SELECT observation_id AS id, person_id, organization_id
                     FROM read_model.projected_position
                     WHERE organization_id = @id AND observation_id > @after
                     ORDER BY observation_id LIMIT @chunk)
                    ORDER BY id LIMIT @chunk
                ), visible AS MATERIALIZED (
                    SELECT position.observation_id AS id
                """ + "\n" + VisiblePosition + "\n" + """
                )
                SELECT candidate.id, visible.id IS NOT NULL
                FROM candidate LEFT JOIN visible USING (id)
                ORDER BY candidate.id
                """, new { id, after, chunk }, transaction, commandTimeout: 2, cancellationToken: token))).AsList();

            keys.AddRange(candidates.Where(row => row.Visible).Select(row => row.Id));
            if (candidates.Count < chunk)
                break;
            after = candidates[^1].Id;
            chunk = 100;
        }

        if (keys.Count == 0)
            return ([], null);

        // Same snapshot as the visibility checks. The extra key needs no details.
        var items = await connection.QueryAsync<PositionDetail>(new CommandDefinition("""
            SELECT position.observation_id AS EvidenceId, position.person_id AS PersonId,
                   position.organization_id AS OrganizationId, detail.title, detail.position_kind AS PositionKind,
                   detail.temporal_status AS TemporalStatus, evidence.observed_on::text AS ObservedOn,
                   detail.effective_from::text AS EffectiveFrom, detail.effective_to::text AS EffectiveTo,
                   coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END) AS EffectiveFromPrecision,
                   coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END) AS EffectiveToPrecision,
                   position.source, position.revision, evidence.assertion_kind AS AssertionKind,
                   position.external_id AS ObservationKey, evidence.locator,
                   document.producer, document.title AS Document, document.url AS DocumentUrl,
                   document.external_id AS DocumentKey, document.version AS DocumentVersion,
                   document.sha256 AS DocumentSha256, document.license, evidence.document_references AS OtherReferences,
                   person.display_name AS PersonName, organization.display_name AS OrganizationName,
                   support.source AS SupportingSource, support.revision AS SupportingRevision,
                   support.external_id AS SupportingObservationKey,
                   hearing.observation_id IS NOT NULL AS IsHearing, hearing.hearing_on::text AS HearingOn
            FROM read_model.projected_position AS position
            JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
            LEFT JOIN read_model.hearing ON hearing.observation_id = position.observation_id
            """ + "\n" + PositionEvidence + "\n" + """
            LEFT JOIN LATERAL (
                SELECT witness.source, witness.revision, witness.external_id
                FROM read_model.mandate_identity AS pair
                JOIN read_model.projected_position AS witness ON witness.observation_id = pair.decision_observation_id
                WHERE pair.claim_observation_id = position.observation_id AND pair.same_episode
                LIMIT 1
            ) AS support ON true
            WHERE position.observation_id = ANY(@keys)
            ORDER BY position.observation_id
            """, new { keys = keys.Take(size).ToArray() }, transaction, commandTimeout: 2, cancellationToken: token));
        await transaction.CommitAsync(token);
        return (items.AsList(), keys.Count > size ? keys[size - 1] : null);
    }

    private async Task<DocumentaryEvidence?> EvidenceAsync(ProofReference reference, CancellationToken token)
    {
        const string fields = """
            SELECT document.title, document.producer, document.external_id AS ExternalId,
                   document.url, document.version, document.license, document.collected_at AS CollectedAt,
                   document.published_on::text AS PublishedAt, document.provider_updated_at AS UpdatedAt,
                   evidence.observed_on::text AS ObservedAt, evidence.locator,
                   evidence.document_references AS References, evidence.assertion_kind AS AssertionKind
            """;
        var sql = reference.EdgeId is not null ? fields + "\n" + VisibleEdge : reference.Kind == "position" ? """
            WITH candidate AS MATERIALIZED (
                SELECT observation.id, stored.person_id, stored.organization_id
                FROM ingestion.batch AS batch
                JOIN ingestion.observation AS observation ON (observation.batch_id, observation.external_id) = (batch.id, @ObservationKey)
                JOIN read_model.projected_position AS stored ON (stored.observation_id, stored.source, stored.revision) =
                    (observation.id, batch.source, batch.revision)
                WHERE (batch.source, batch.revision) = (@Source, @Revision)
            )
            """ + "\n" + fields + "\n" + VisiblePosition : """
            WITH candidate AS MATERIALIZED (
                SELECT entry.* FROM knowledge.organization_siren AS entry
                WHERE entry.observation_id = (
                    SELECT observation.id FROM ingestion.batch AS batch
                    JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
                    WHERE (batch.source, batch.revision, observation.external_id) = (@Source, @Revision, @ObservationKey)
                )
            )
            """ + "\n" + fields + "\n" + VisibleLegalUnit;

        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<DocumentaryEvidence>(
            new CommandDefinition(sql, reference, commandTimeout: 2, cancellationToken: token));
    }

    private const string VisibleEdge = """
        FROM read_model.graph_proof_key(@EdgeId) AS edge
        CROSS JOIN LATERAL read_model.resolve_public_graph_node(edge.from_id) AS origin
        CROSS JOIN LATERAL read_model.resolve_public_graph_node(edge.to_id) AS destination
        JOIN read_model.graph_proof_document AS evidence ON evidence.id IN (edge.observation_id, edge.unit_id)
        JOIN ingestion.document AS document ON (document.source, document.id) = (evidence.source, evidence.document_id)
        WHERE (evidence.source, evidence.revision, evidence.external_id) = (@Source, @Revision, @ObservationKey)
          AND origin.entity_id <> destination.entity_id
        """;

    private const string VisibleLegalUnit = """
        FROM candidate AS entry
        CROSS JOIN LATERAL (
            SELECT * FROM knowledge.verified_unit AS unit
            WHERE unit.siren = entry.siren
            LIMIT 2
        ) AS unit
        JOIN ingestion.observation AS evidence ON evidence.id = entry.observation_id
        JOIN ingestion.organization_observation AS detail ON detail.observation_id = evidence.id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = evidence.id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (entry.source, coalesce(linked.document_id, entry.document_id))
        WHERE CASE entry.purpose
            WHEN 'registration' THEN EXISTS (
                SELECT FROM knowledge.organization_registration AS edge
                WHERE (edge.organization_id, edge.organization_observation_id, edge.siren,
                       edge.legal_unit_id, edge.legal_unit_observation_id) =
                      (entry.entity_id, entry.observation_id, entry.siren, unit.entity_id, unit.observation_id)
            )
            WHEN 'identity' THEN EXISTS (
                SELECT FROM knowledge.identity_candidate AS decision
                WHERE (decision.method, decision.rule_version, decision.state) = ('exact_legal_unit_siren', 1, 'confirmed')
                  AND (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id,
                       decision.subject_id, decision.reference_id) =
                      (unit.observation_id, entry.observation_id, unit.entity_id, entry.entity_id, entry.siren)
            )
            WHEN 'register' THEN entry.observation_id = unit.observation_id
        END
        """;

    private async Task<OrganizationLegalUnit?> LegalUnitAsync(Guid id, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var matches = await connection.QueryAsync<LegalUnitRow, OrganizationIdentifierProof, OrganizationLegalUnit>(
            new CommandDefinition("""
                WITH candidate AS MATERIALIZED (
                    SELECT reference.* FROM knowledge.organization_siren AS reference
                    WHERE reference.entity_id = @id
                )
                SELECT unit.entity_id AS EntityId, unit.siren, unit.display_name AS Name,
                       unit.legal_form AS LegalForm, unit.activity_code AS ActivityCode,
                       unit.administrative_state AS AdministrativeState, unit.created_on::text AS CreatedOn, unit.closed_on::text AS ClosedOn,
                       unit.headquarters_siret AS HeadquartersSiret, unit.observation_id AS EvidenceId,
                       unit.source, unit.revision, unit.external_id AS ObservationKey, unit.locator,
                       unit.producer, unit.document_key AS DocumentKey, unit.document_version AS DocumentVersion,
                       unit.document_url AS DocumentUrl, unit.document_sha256 AS DocumentSha256, unit.collected_at AS CollectedAt,
                       entry.entity_id AS OrganizationId, detail.organization_kind AS OrganizationKind,
                       detail.registry_identifiers AS RegistryIdentifiers, evidence.id AS EvidenceId, entry.source,
                       entry.revision, evidence.external_id AS ObservationKey, evidence.locator, document.producer,
                       document.external_id AS DocumentKey, document.version AS DocumentVersion, document.url AS DocumentUrl,
                       document.sha256 AS DocumentSha256, document.collected_at AS CollectedAt,
                       evidence.document_references AS OtherReferences, detail.usage_name AS UsageName, entry.purpose AS Relation
                """ + "\n" + VisibleLegalUnit + "\nLIMIT 2", new { id }, commandTimeout: 2, cancellationToken: token),
            (unit, proof) => new OrganizationLegalUnit(unit.ToEntry(), proof), splitOn: "OrganizationId");
        var rows = matches.AsList();
        return rows.Count == 1 ? rows[0] : null;
    }

    private sealed record LegalUnitRow(Guid EntityId, string Siren, string Name, string LegalForm, string? ActivityCode,
        string AdministrativeState, string? CreatedOn, string? ClosedOn, string? HeadquartersSiret,
        long EvidenceId, string Source, long Revision, string ObservationKey, string Locator, string Producer, string DocumentKey,
        string DocumentVersion, string DocumentUrl, string DocumentSha256, DateTime CollectedAt)
    {
        public LegalUnitEntry ToEntry() => new(EntityId, Siren, Name, LegalForm, ActivityCode, AdministrativeState,
            CreatedOn, ClosedOn, HeadquartersSiret, new RegistrationProof(EvidenceId, Source, Revision, ObservationKey,
                Locator, Producer, DocumentKey, DocumentVersion, DocumentUrl, DocumentSha256, CollectedAt));
    }

    private sealed record LegalUnitEntry(Guid EntityId, string Siren, string Name, string LegalForm, string? ActivityCode,
        string AdministrativeState, string? CreatedOn, string? ClosedOn, string? HeadquartersSiret,
        RegistrationProof Proof);

    private sealed record RegistrationProof(long EvidenceId, string Source, long Revision, string ObservationKey,
        string Locator, string Producer, string DocumentKey, string DocumentVersion, string DocumentUrl, string DocumentSha256,
        DateTime CollectedAt)
    {
        public string? SourceReference => Reference("organization", Source, Revision, ObservationKey);
    }

    private sealed record OrganizationLegalUnit(LegalUnitEntry LegalUnit, OrganizationIdentifierProof IdentifierProof);

    private sealed record OrganizationIdentifierProof(Guid OrganizationId, string OrganizationKind, Array RegistryIdentifiers,
        long EvidenceId, string Source, long Revision, string ObservationKey, string Locator, string Producer, string DocumentKey,
        string DocumentVersion, string DocumentUrl, string DocumentSha256, DateTime CollectedAt, Array OtherReferences,
        string? UsageName, string Relation)
    {
        public string? SourceReference => Reference("organization", Source, Revision, ObservationKey);
    }

    private sealed record ProofReference(string Kind, string Source, long Revision, string ObservationKey, long? EdgeId);

    private sealed record EntityDetail(Guid Id, string Kind, string Name, string Source, string SourceId, long Revision,
        string AssertionKind, string ObservationKey, string SourceRecordId, string Locator, string? ObservedOn,
        string Producer, string Document, string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256,
        string License, Array OtherReferences, string EvidenceKind, string IdentityState);

    private sealed record PositionDetail(long EvidenceId, Guid PersonId, Guid? OrganizationId, string Title,
        string PositionKind, string TemporalStatus, string? ObservedOn, string? EffectiveFrom, string? EffectiveTo,
        string? EffectiveFromPrecision, string? EffectiveToPrecision,
        string Source, long Revision, string AssertionKind, string ObservationKey, string Locator, string Producer, string Document,
        string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, string License,
        Array OtherReferences, string PersonName, string? OrganizationName, string? SupportingSource,
        long? SupportingRevision, string? SupportingObservationKey,
        [property: JsonIgnore] bool IsHearing, [property: JsonIgnore] string? HearingOn)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Hearing? Hearing => IsHearing ? new(HearingOn) : null;
        public string? SourceReference => Reference("position", Source, Revision, ObservationKey);
        public string? SupportingSourceReference =>
            SupportingSource is not null && SupportingRevision is { } revision && SupportingObservationKey is not null
                ? Reference("position", SupportingSource, revision, SupportingObservationKey) : null;
    }

    private static string? Reference(string kind, string source, long revision, string observationKey)
    {
        if (!IsSourceKey(source) || Encoding.UTF8.GetByteCount(observationKey) > MaxEncodedKeyLength * 3 / 4)
            return null;

        var key = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(observationKey));
        return FormattableString.Invariant($"pg1:{kind}:{source}:{revision}:{key}");
    }

    private sealed record DocumentaryEvidence(string Title, string Producer, string ExternalId, string Url, string Version,
        string License, DateTime CollectedAt, string? PublishedAt, DateTime? UpdatedAt, string? ObservedAt, string Locator,
        Array References, string AssertionKind);
}
