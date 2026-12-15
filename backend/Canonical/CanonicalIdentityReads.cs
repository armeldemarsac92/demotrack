using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalIdentityReads
{
    internal static void Map(WebApplication app, RouteGroupBuilder canonical)
    {
        canonical.MapGet("/entities/{id:guid}/identity", (Guid id, NpgsqlDataSource dataSource, CancellationToken token) =>
            ReadAsync(dataSource, id, legacy: false, token));

        app.MapGet("/api/persons/{id}/verified-identity", async (string id, CanonicalReads reads,
            NpgsqlDataSource dataSource, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            if (id.Length is < 1 or > 128 ||
                id.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not (':' or '-' or '_' or ' ')))
                return Results.BadRequest(new { message = "Identifiant invalide." });

            var key = Guid.TryParse(id, out var guid) ? guid : await reads.ResolveAsync("person", id, token);
            return key is { } person ? await ReadAsync(dataSource, person, legacy: true, token) : Results.NotFound();
        });
    }

    private static async Task<IResult> ReadAsync(NpgsqlDataSource dataSource, Guid id, bool legacy, CancellationToken token)
    {
        var rows = await CanonicalDirectoryReads.ReadRowsAsync<Piece>(dataSource, """
            WITH requested AS MATERIALIZED (
                SELECT person.entity_id, person.display_name, person.source_entity_id, person.source,
                       read_model.directory_identity_state(person.entity_id) AS state,
                       EXISTS (SELECT FROM knowledge.identity_candidate AS d WHERE d.state = 'ambiguous'
                               AND (person.entity_id = d.claimant_id OR person.entity_id = d.subject_id))
                       OR EXISTS (SELECT FROM read_model.disputed_filing AS disputed
                                  WHERE disputed.entity_id = person.entity_id) AS ambiguous
                FROM read_model.identity AS person WHERE person.entity_id = @id AND person.kind = 'person'
            ), root AS MATERIALIZED (
                SELECT requested.*, coalesce(anchor.unique_id, requested.entity_id) AS canonical_id
                FROM requested CROSS JOIN LATERAL (
                    SELECT CASE WHEN count(DISTINCT canonical_id) = 1 THEN (array_agg(canonical_id))[1] END AS unique_id
                    FROM read_model.current_person_link WHERE alias_id = requested.entity_id
                ) AS anchor
            ), pairs AS MATERIALIZED (
                SELECT d.*, actor.source_entity_id AS actor_key, actor.source AS actor_source,
                       actor.display_name AS actor_name, author.source AS alias_source,
                       author.source_entity_id AS alias_key, author.display_name AS alias_name,
                       actor.document_id AS actor_document_id, author.document_id AS alias_document_id,
                       actor.revision AS actor_revision, author.revision AS alias_revision,
                       a.external_id AS actor_record, a.locator AS actor_locator, f.external_id AS alias_record, f.locator AS alias_locator,
                       p.reference_id AS checked_id, p.index_document_id, p.index_locator, p.xml_document_id, p.dossier_url,
                       p.declaration_observation_id, p.declaration_locator, p.declaration_id, p.declaration_version, p.valid_until,
                       roster.profile_url AS profile_url
                FROM root
                JOIN knowledge.identity_candidate AS d ON d.claimant_id = root.canonical_id
                    AND d.method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration')
                    AND (d.state, d.rule_version) = ('confirmed', 1)
                JOIN read_model.projected_identity AS actor
                  ON (actor.entity_id, actor.observation_id) = (d.claimant_id, d.claim_observation_id)
                JOIN read_model.projected_identity AS author
                  ON (author.entity_id, author.observation_id) = (d.subject_id, d.decision_observation_id)
                JOIN ingestion.person_observation AS roster ON roster.observation_id = actor.observation_id
                JOIN ingestion.observation AS a ON a.id = actor.observation_id
                JOIN ingestion.observation AS f ON f.id = author.observation_id
                LEFT JOIN LATERAL (
                    SELECT * FROM read_model.parliament_proofs_for_pair(d.claimant_id, d.subject_id)
                    WHERE d.method = 'exact_hatvp_parliament_declaration' OFFSET 0
                ) AS p ON true
                WHERE (p.reference_id IS NOT NULL OR d.method = 'exact_provider_id')
                  AND EXISTS (SELECT FROM read_model.current_person_link
                              WHERE (canonical_id, alias_id) = (d.claimant_id, d.subject_id) OFFSET 0)
            )
            SELECT root.source_entity_id AS RequestedKey, root.display_name AS RequestedName, root.source AS RequestedSource,
                   root.state, root.ambiguous, p.claimant_id AS CanonicalId, p.actor_key AS ActorKey, p.actor_name AS ActorName,
                   p.actor_source AS ActorSource, p.subject_id AS AliasId, p.alias_key AS AliasKey, p.alias_name AS AliasName,
                   p.alias_source AS AliasSource, p.method, p.rule_version AS RuleVersion,
                   coalesce(p.checked_id, p.reference_id) AS ReferenceId,
                   p.claim_observation_id AS ActorEvidenceId, p.decision_observation_id AS AliasEvidenceId,
                   p.actor_locator AS ActorLocator, p.alias_locator AS AliasLocator, p.valid_until AS ValidUntil,
                   p.declaration_id AS DeclarationId, p.declaration_version AS DeclarationVersion, p.dossier_url AS DossierUrl,
                   coalesce(p.profile_url = p.dossier_url, false) AS ProfileConfirms,
                   piece.role, doc.id AS DocumentId, doc.external_id AS DocumentKey, doc.source AS Dataset, doc.producer, doc.title,
                   doc.url, doc.version, doc.sha256, doc.license, doc.collected_at AS CollectedAt,
                   piece.locator, piece.revision, piece.external_id AS ObservationKey
            FROM root LEFT JOIN pairs AS p ON true
            LEFT JOIN ingestion.observation AS filing ON filing.id = p.declaration_observation_id
            LEFT JOIN LATERAL (VALUES
                ('actor', p.actor_document_id, p.actor_locator, p.actor_revision, p.actor_record),
                ('index', p.index_document_id, p.index_locator, NULL, NULL),
                ('xml', p.xml_document_id, '/declaration/uuid', NULL, NULL),
                ('filing', p.alias_document_id, coalesce(p.declaration_locator, p.alias_locator),
                 p.alias_revision, coalesce(filing.external_id, p.alias_record))
            ) AS piece(role, document_id, locator, revision, external_id) ON piece.document_id IS NOT NULL
            LEFT JOIN ingestion.document AS doc ON doc.id = piece.document_id
            ORDER BY p.subject_id, p.checked_id, doc.id
            """, new { id }, token);
        if (rows.Count == 0)
            return Results.NotFound();

        var head = rows[0];
        var confirmed = head.CanonicalId.HasValue;
        var members = rows.Where(row => row.AliasId.HasValue).Select(row => new
        {
            id = legacy ? row.AliasKey : row.AliasId.ToString(),
            name = row.AliasName!,
            source = row.AliasSource!,
            kind = "person"
        }).Prepend(new
        {
            id = legacy ? head.ActorKey : (head.CanonicalId ?? id).ToString(),
            name = head.ActorName ?? head.RequestedName,
            source = head.ActorSource ?? head.RequestedSource,
            kind = "person"
        }).DistinctBy(person => person.id);

        if (legacy)
            return !confirmed ? Results.NotFound() : Results.Ok(new
            {
                id = "canonical:person:" + head.ActorKey,
                name = head.ActorName,
                kind = "person",
                identities = members,
                sources = rows.Select(row => row.Evidence()).DistinctBy(piece => piece.Id)
            });

        return Results.Ok(new
        {
            id,
            canonicalId = head.CanonicalId ?? id,
            state = confirmed ? "corroborated" : head.Ambiguous ? "ambiguous"
                : head.State == "provisional" ? "provisional" : "source_identity",
            identities = members,
            links = rows.Where(p => p.AliasId.HasValue)
                .GroupBy(p => (p.AliasId, p.Method, p.ReferenceId)).Select(group => Link(group.ToArray()))
        });
    }

    private static object Link(Piece[] rows)
    {
        var actor = rows.Single(p => p.Role == "actor");
        var filing = rows.Single(p => p.Role == "filing");
        var indexed = rows.SingleOrDefault(p => p.Role == "index");
        var xml = rows.SingleOrDefault(p => p.Role == "xml");
        return new
        {
            actor.CanonicalId,
            actor.AliasId,
            actor.Method,
            actor.RuleVersion,
            actor.ReferenceId,
            providerEntityId = actor.ActorKey,
            canonicalEvidenceId = actor.ActorEvidenceId,
            canonicalLocator = actor.ActorLocator,
            canonicalDocumentId = actor.DocumentId,
            canonicalDocumentKey = actor.DocumentKey,
            canonicalSource = actor.ActorSource,
            actor.AliasEvidenceId,
            actor.AliasLocator,
            aliasDocumentId = filing.DocumentId,
            aliasDocumentKey = filing.DocumentKey,
            actor.AliasSource,
            hatvpProof = indexed is null || xml is null ? null : new
            {
                index = new { indexed.Url, indexed.Sha256, key = indexed.DocumentKey, indexed.Locator },
                xml = new { xml.Url, xml.Sha256, key = xml.DocumentKey, uuidLocator = xml.Locator, versionLocator = VersionLocator },
                filing = new { filing.Url, filing.Sha256, filing.Locator, filing.DeclarationId, filing.DeclarationVersion },
                actor = new { actor.Url, actor.Sha256, actor.Locator, dossierLocator = actor.DossierLocator },
                actor.ValidUntil
            },
            sources = rows.Select(p => p.Evidence())
        };
    }

    private const string VersionLocator = "/declaration/declarationVersion";

    private sealed record Piece(string RequestedKey, string RequestedName, string RequestedSource,
        string State, bool Ambiguous, Guid? CanonicalId, string? ActorKey, string? ActorName, string? ActorSource,
        Guid? AliasId, string? AliasKey, string? AliasName, string? AliasSource, string? Method, int? RuleVersion,
        string? ReferenceId, long? ActorEvidenceId, long? AliasEvidenceId, string? ActorLocator, string? AliasLocator,
        DateTime? ValidUntil, string? DeclarationId, string? DeclarationVersion, string? DossierUrl, bool ProfileConfirms, string? Role,
        long? DocumentId, string? DocumentKey, string? Dataset, string? Producer, string? Title, string? Url, string? Version,
        string? Sha256, string? License, DateTime? CollectedAt, string? Locator, long? Revision, string? ObservationKey)
    {
        public string? DossierLocator => ProfileConfirms && ActorLocator is not null
            ? ActorLocator.Replace(".etatCivil.ident", ".uri_hatvp", StringComparison.Ordinal) : null;

        public Evidence Evidence()
        {
            var declaration = Role == "filing" && DeclarationId is not null;
            var target = Revision is { } revision && ObservationKey is not null
                ? CanonicalReads.Reference(declaration ? "declaration" : "person", Dataset!, revision, ObservationKey) : null;
            return new Evidence(target ?? $"{DocumentKey}:{ReferenceId}", target is not null, Dataset, Producer,
                DocumentKey, Title, Url, License, CollectedAt, Locator,
                Role == "xml" ? [Locator!, VersionLocator]
                    : Role == "actor" && DossierLocator is { } path ? [Locator!, path] : null,
                Role switch
                {
                    "index" => "institutional-identifier",
                    "xml" => "declaration",
                    _ => declaration ? "declaration" : "parliamentary-record"
                },
                declaration ? DossierUrl : null, declaration || Role == "xml" ? DeclarationVersion : Version, Sha256);
        }
    }

    private sealed record Evidence(string Id, bool PublicReference, string? Dataset, string? Producer, string? ExternalId,
        string? Title, string? Url, string? License, DateTime? CollectedAt, string? Locator, string[]? Locators,
        string Nature, string? RecordUrl, string? Version, string? Sha256);
}
