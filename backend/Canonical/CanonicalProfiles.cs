using System.Data;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.Knowledge.PositionEmployers;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalReads
{
    private static void MapProfiles(WebApplication app)
    {
        app.MapGet("/api/persons/{id}", (string id, CanonicalReads reads, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return reads.PersonProfileAsync(DecodeProfileId(id), token);
        });
        app.MapGet("/api/persons/{id}/career", (string id, int? page, int? pageSize, CanonicalReads reads,
            HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return reads.PersonCareerAsync(DecodeProfileId(id), page ?? 1, pageSize ?? PositionPageSize, token);
        });
        app.MapGet("/api/organizations/{id}/career", (string id, int? page, int? pageSize, CanonicalReads reads,
            HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return reads.OrganizationCareerAsync(DecodeProfileId(id), page ?? 1, pageSize ?? 25, token);
        });
        app.MapGet("/api/organizations/{id}", (string id, CanonicalReads reads, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return reads.OrganizationProfileAsync(DecodeProfileId(id), token);
        });
    }

    // ASP.NET leaves encoded slashes intact inside route segments.
    internal static string DecodeProfileId(string id) => id.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);

    internal static bool ValidProfileId(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_' or ' ') ||
        id.Length <= 128 && System.Text.RegularExpressions.Regex.IsMatch(id,
            @"\Adecp:organization:(?:hors-ue|ridet|tva):[-a-zA-Z0-9_: ./#]+\z") ||
        id.Length is 150 or 173 && System.Text.RegularExpressions.Regex.IsMatch(id,
            @"\A(?:canonical:organization:)?reading:[a-f0-9]{64}:organization:[a-f0-9]{64}\z");

    private static async Task<(EntityDetail? Entry, Guid[] Members)> ProfileAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string kind, string id, CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off; SET LOCAL plan_cache_mode = force_generic_plan",
            transaction: transaction, cancellationToken: token));
        // Keep the requested source record, even when the graph also has a corroborated identity.
        var prefix = $"canonical:{kind}:";
        var key = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;
        Guid[] members;
        if (Guid.TryParse(key, out var guid))
            members = [guid];
        else
        {
            var matches = (await connection.QueryAsync<Guid>(new CommandDefinition("""
                SELECT registered.id FROM knowledge.identity AS registered
                CROSS JOIN LATERAL (
                    SELECT FROM read_model.detailed_identity(registered.id) LIMIT 1
                ) AS active
                WHERE registered.kind = @kind AND registered.source_entity_id = @key
                ORDER BY registered.id
                """, new { kind, key }, transaction, commandTimeout: 2, cancellationToken: token))).ToArray();
            if (matches.Length == 0)
                return (null, []);
            if (matches.Length == 1)
                members = matches;
            else
            {
                var root = await SharedProfileRootAsync(connection, transaction, kind, matches, token);
                if (root is null)
                    return (null, matches);
                members = matches.OrderBy(member => member != root.Value).ToArray();
            }
        }

        var entry = await connection.QuerySingleOrDefaultAsync<EntityDetail>(new CommandDefinition(
            "WITH requested AS (SELECT @first AS id)\n" + EntityQuery + "\nWHERE entry.kind = @kind AND " + VisibleIdentityConditions,
            new { kind, first = members[0] }, transaction, commandTimeout: 2, cancellationToken: token));
        return (entry, members);
    }

    private static Task<Guid?> SharedProfileRootAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string kind, Guid[] members, CancellationToken token) =>
        connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(kind == "person"
            ? SharedPersonProfileRoot : SharedOrganizationProfileRoot,
            new { members }, transaction, commandTimeout: 2, cancellationToken: token));

    // Every requested record must have a direct, unambiguous link to one public
    // representative. Recheck the veto independently of the graph reader.
    private const string SharedPersonProfileRoot = """
        WITH resolved AS MATERIALIZED (
            SELECT member.id, coalesce((array_agg(link.canonical_id))[1], member.id) AS root,
                   count(DISTINCT link.canonical_id) AS representatives
            FROM unnest(@members) member(id)
            LEFT JOIN LATERAL read_model.person_representatives(member.id) link ON true
            GROUP BY member.id
        ), shared AS (
            SELECT root FROM resolved GROUP BY root
            HAVING count(*) = cardinality(@members) AND bool_and(representatives <= 1)
        )
        SELECT root FROM shared
        WHERE EXISTS (SELECT FROM read_model.published_identity WHERE entity_id = root AND kind = 'person' OFFSET 0)
          AND NOT EXISTS (SELECT FROM read_model.person_representatives(root))
          AND NOT EXISTS (
              SELECT FROM unnest(array_append(@members, root)) l(id)
              JOIN unnest(array_append(@members, root)) r(id) ON l.id < r.id
              WHERE read_model.identity_link_excluded(l.id, r.id)
          )
        """;

    private const string SharedOrganizationProfileRoot = """
        WITH resolved AS MATERIALIZED (
            SELECT member.id, visible.entity_id AS root
            FROM unnest(@members) member(id)
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(member.id) visible
            WHERE visible.kind = 'organization'
        ), shared AS (
            SELECT root FROM resolved GROUP BY root HAVING count(*) = cardinality(@members)
        ), registered_pair AS (
            SELECT original.entity_id AS root
            FROM read_model.registered_organization_entry original
            JOIN read_model.registered_organization_entry peer USING (authority, identifier, organization_kind)
            WHERE cardinality(@members) = 2 AND original.entity_id = ANY(@members)
              AND peer.entity_id = ANY(@members) AND peer.entity_id <> original.entity_id
              AND original.is_primary AND NOT peer.is_primary
              AND original.document_sha256 <> peer.document_sha256
              AND NOT EXISTS (
                  SELECT FROM read_model.registered_organization_entry competitor
                  WHERE (competitor.authority, competitor.identifier) = (original.authority, original.identifier)
                    AND competitor.entity_id <> ALL(@members)
              )
        ), candidate AS (
            SELECT root FROM shared WHERE EXISTS (
                SELECT FROM read_model.resolve_public_graph_node(root) visible WHERE visible.entity_id = root
            )
            UNION ALL
            SELECT pair.root FROM registered_pair pair
            WHERE (SELECT count(*) FROM registered_pair) = 1
              AND (SELECT count(*) FROM resolved member WHERE member.id = member.root) = cardinality(@members)
        )
        SELECT root FROM candidate
        WHERE NOT EXISTS (
            SELECT FROM knowledge.identity_exclusion exclusion
            JOIN knowledge.identity l ON (l.source, l.source_entity_id) = (exclusion.left_source, exclusion.left_id)
            JOIN knowledge.identity r ON (r.source, r.source_entity_id) = (exclusion.right_source, exclusion.right_id)
            WHERE exclusion.restored_at IS NULL AND l.kind = 'organization' AND r.kind = 'organization'
              AND l.id = ANY(array_append(@members, root)) AND r.id = ANY(array_append(@members, root))
        )
        """;

    private static async Task<(EntityDetail? Entry, Guid[] Members, CanonicalProcurementReads.PartyProfile? Party)>
        OrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string id, CancellationToken token)
    {
        var (entry, members) = await ProfileAsync(connection, transaction, "organization", id, token);
        const string prefix = "canonical:organization:";
        var key = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;
        var party = entry is null && members.Length <= 1
            ? await CanonicalProcurementReads.ReadPartyAsync(connection, transaction, key, token) : null;
        return (entry, members, party);
    }

    private async Task<IResult> OrganizationProfileAsync(string id, CancellationToken token)
    {
        if (!ValidProfileId(id))
            return Results.BadRequest();

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        CommandDefinition Query(string sql, object? parameters = null) =>
            new(sql, parameters, transaction, commandTimeout: 2, cancellationToken: token);

        var (entry, originals, party) = await OrganizationAsync(connection, transaction, id, token);
        if (entry is null && party is null)
            return Results.NotFound();

        var links = entry?.Source == DilaConnector.Source
            ? (await connection.QueryAsync<Relative>(Query(DirectoryLinks,
                new { entry.Id, entry.Source, entry.Revision, entry.DocumentId }))).AsList() : [];
        var positions = entry is null ? [] : await ProfilePositionsAsync(connection, transaction, originals, person: false,
            first: 0, take: 100, token, preview: entry);
        var codes = positions.Select(p => p.MunicipalityCode).OfType<string>().Distinct().ToArray();

        var identifiers = entry?.RegistryIdentifiers?.OfType<string>().ToArray() ?? [];
        string? Value(string prefix) => identifiers.Where(i => i.StartsWith(prefix, StringComparison.Ordinal))
            .Distinct().ToArray() is [var value] ? value[prefix.Length..] : null;
        var siret = party?.Siret ?? Value("siret:");
        var municipal = positions.Select(p => p.MunicipalMandate).OfType<MunicipalMandate>()
            .DistinctBy(m => m.Siren).ToArray();
        var siren = party?.Siren ?? Value("siren:");
        if (siren is null && entry?.OrganizationKind == "declared_municipality" && municipal is [var commune])
            siren = commune.Siren;
        if (entry?.InvalidSiret == true || !EntrepriseConnector.IsSiret(siret))
            siret = null;
        if (entry?.InvalidSiret == true || !EntrepriseConnector.IsSiren(siren) ||
            (siret is not null && !siret.StartsWith(siren!, StringComparison.Ordinal)))
            siren = null;
        var match = siren is null ? null : await ReadLegalUnitAsync(connection, transaction,
            entry?.OrganizationKind == "declared_municipality" ? null : entry?.Id, siren, token);
        var registrant = siren is null || entry?.Source == LobbyingConnector.Source ? null :
            await connection.QuerySingleOrDefaultAsync<Declarant>(Query("""
                SELECT actor.entity_id AS Id, actor.display_name AS Name, actor.kind
                FROM read_model.published_identity AS actor
                WHERE actor.entity_id = (
                    SELECT current.organization_id FROM read_model.lobbying_registrant AS current
                    WHERE current.organization_key = 'lobbying:org:SIREN:' || @siren
                    ORDER BY current.organization_id LIMIT 1)
                  AND EXISTS (
                      SELECT FROM knowledge.organization_siren AS link
                      WHERE link.entity_id = actor.entity_id AND link.siren = @siren AND link.purpose = 'identity'
                      OFFSET 0)
                """, new { siren }));
        await transaction.CommitAsync(token);

        var directory = entry?.OrganizationKind == "directory_group";
        return Results.Ok(new
        {
            id,
            name = entry?.Name ?? party!.Name,
            kind = "organization",
            subtitle = entry?.Subtitle ?? party?.Subtitle,
            isDirectory = directory,
            Acronym = entry?.Acronym,
            Mission = entry?.Mission,
            Website = entry?.Website,
            UsageName = entry?.UsageName,
            siren,
            siret,
            municipalityCode = codes is [var code] ? code : null,
            FormerNames = entry?.FormerNames,
            Sectors = entry?.Sectors,
            LobbyingCategories = entry?.LobbyingCategories,
            lobbyingOrganization = registrant,
            sources = party?.Sources ?? [ProfileProof(entry!)],
            legalIdentity = match is null ? null : Registration(match.LegalUnit),
            parents = links.Where(l => l.Parent).Select(Related),
            children = links.Where(l => !l.Parent).Select(Related),
            positions = positions.Select(row => ProfilePosition(row))
        });
    }

    private static object Registration(LegalUnitEntry unit, object[]? sources = null) => new
    {
        unit.Name,
        unit.Siren,
        unit.Acronym,
        unit.ActivityCode,
        unit.LegalForm,
        organizationSector = unit.Sector,
        administrativeStatus = unit.AdministrativeState,
        createdAt = unit.CreatedOn,
        closedAt = unit.ClosedOn,
        unit.HeadquartersSiret,
        unit.DiffusionStatus,
        sources = sources ?? [RegistrationProofItem(unit.Proof)]
    };

    private static object RegistrationProofItem(RegistrationProof proof) => new
    {
        id = proof.SourceReference,
        publicReference = proof.SourceReference is not null,
        proof.SourceReference,
        proof.Producer,
        dataset = proof.Source,
        externalId = proof.DocumentKey,
        proof.ObservationKey,
        title = proof.Document,
        proof.License,
        url = proof.DocumentUrl,
        version = proof.DocumentVersion,
        sha256 = proof.DocumentSha256,
        proof.CollectedAt,
        proof.Locator,
        nature = "legal-register"
    };

    private static object ProfileProof(EntityDetail row) => new
    {
        id = row.SourceReference,
        publicReference = row.SourceReference is not null,
        row.SourceReference,
        row.Producer,
        dataset = row.Source,
        title = row.Document,
        externalId = row.DocumentKey,
        row.ObservationKey,
        url = row.DocumentUrl,
        version = row.DocumentVersion,
        sha256 = row.DocumentSha256,
        row.License,
        row.CollectedAt,
        publishedAt = row.PublishedOn,
        observedAt = row.ObservedOn,
        row.Locator,
        row.Locators,
        recordUrl = row.Source == DilaConnector.Source ? row.OtherReferences.OfType<string>().FirstOrDefault() : null,
        references = row.OtherReferences,
        nature = EvidenceNature(row.AssertionKind)
    };

    private static object Related(Relative link)
    {
        var reference = Reference("relationship", link.Source, link.Revision, link.ObservationKey);
        return new
        {
            link.Id,
            link.Name,
            kind = "organization",
            link.Subtitle,
            link.DirectoryGrouping,
            sources = new[] { new
            {
                id = reference, sourceReference = reference, publicReference = reference is not null,
                link.Producer, dataset = link.Source, link.Title, link.ExternalId, link.ObservationKey, link.Url, link.Version,
                link.License, link.CollectedAt, link.PublishedAt, link.Locator, nature = "observed"
            } }
        };
    }

    private static object ProfilePosition(PositionDetail row, object? legalIdentity = null) => new
    {
        id = row.ObservationKey,
        row.Title,
        kind = row.PositionKind,
        status = row switch
        {
            { TemporalStatus: "planned" } => "planned",
            { AssertionKind: "declaration" } => "declared",
            { PositionKind: "parliamentary_mandate" } => "parliamentary-mandate",
            { TemporalStatus: "observed_current" } => "observed",
            _ => row.TemporalStatus
        },
        row.Sector,
        startDate = row.EffectiveFrom,
        startPrecision = row.EffectiveFromPrecision,
        startDateRaw = row.EffectiveFromRaw,
        endDate = row.EffectiveTo,
        endPrecision = row.EffectiveToPrecision,
        endDateRaw = row.EffectiveToRaw,
        row.MandatePeriod,
        row.FunctionPeriod,
        dateConflict = row.TemporalConflict,
        observedAt = row.ObservedOn,
        publishedAt = row.PublishedOn,
        filedAt = row.FiledOn,
        row.FiledPrecision,
        row.FactId,
        row.Hearing,
        row.AffiliationRole,
        row.DeclaredRetained,
        row.CorporateMandate,
        row.CorporateMandateOrganization,
        person = new { id = row.PersonId, name = row.PersonName, kind = "person" },
        row.ParliamentaryEmployer,
        employer = row.ParliamentaryEmployer is { } elected ? new { id = elected.Id, elected.Name, kind = "person" }
            : row.CorporateMandateOrganization is { } unit ? new { id = unit.LegalUnitId, unit.Name, kind = "organization" } : null,
        organization = row.OrganizationId is { } id ? new { id, name = row.OrganizationName, kind = "organization" } : null,
        legalIdentity = legalIdentity ?? (row.ConfirmedMandate is { LegalUnitProof: { } proof } mandate
            ? new { mandate.Siren, sources = new[] { RegistrationProofItem(proof) } } : null),
        row.MunicipalMandate,
        sources = new[] { PositionProof(row) }.Concat(row.FactEvidence?.Select(PositionProof) ?? [])
            .Concat(EmployerProofs(row.ParliamentaryEmployer))
            .Concat((row.FactEvidence ?? []).SelectMany(piece => EmployerProofs(piece.ParliamentaryEmployer)))
            .Concat((row.ConfirmedMandate?.Notices ?? [])
                .Concat((row.FactEvidence ?? []).SelectMany(piece => piece.CorporateMandate?.Notices ?? []))
                .DistinctBy(notice => (notice.EvidenceId, notice.Locator)).Select(BodaccProfileProof))
    };

    private static IEnumerable<object> EmployerProofs(ParliamentaryEmployer? employer)
    {
        if (employer is null)
            yield break;
        foreach (var piece in new[] { employer.Actor, employer.Mandate })
            yield return new
            {
                id = piece.SourceReference,
                publicReference = piece.SourceReference is not null,
                piece.SourceReference,
                piece.Producer,
                dataset = piece.Source,
                title = piece.Document,
                externalId = piece.DocumentKey,
                piece.ObservationKey,
                url = piece.DocumentUrl,
                version = piece.DocumentVersion,
                piece.Revision,
                sha256 = piece.DocumentSha256,
                piece.License,
                piece.CollectedAt,
                publishedAt = piece.PublishedOn,
                observedAt = piece.ObservedOn,
                piece.Locator,
                references = piece.OtherReferences,
                nature = piece.AssertionKind == "official_record" ? "parliamentary-record" : EvidenceNature(piece.AssertionKind),
                positionTitle = piece.Title,
                positionStartDate = piece.EffectiveFrom,
                positionStartPrecision = piece.EffectiveFromPrecision,
                positionEndDate = piece.EffectiveTo,
                positionEndPrecision = piece.EffectiveToPrecision
            };
    }

    private static object BodaccProfileProof(BodaccNotice notice) => new
    {
        id = notice.EvidenceId,
        publicReference = false,
        notice.Producer,
        dataset = "bodacc",
        title = notice.Document,
        externalId = notice.DocumentKey,
        url = notice.DocumentUrl,
        sha256 = notice.DocumentSha256,
        notice.License,
        notice.CollectedAt,
        publishedAt = notice.PublishedOn,
        notice.RecordUrl,
        notice.Locator,
        notice.Nature,
        sourceStatus = notice.Transition,
        notice.EffectiveOn
    };

    private static object PositionProof(PositionDetail row) => PositionProof(CareerEvidence.From(row, "position"));

    private static object PositionProof(CareerEvidence row) => new
    {
        id = row.SourceReference,
        publicReference = row.SourceReference is not null,
        row.SourceReference,
        row.Producer,
        dataset = row.Source,
        title = row.Document,
        externalId = row.DocumentKey,
        row.ObservationKey,
        url = row.DocumentUrl,
        version = row.DocumentVersion,
        row.Revision,
        sha256 = row.DocumentSha256,
        row.License,
        row.CollectedAt,
        publishedAt = row.PublishedOn,
        observedAt = row.ObservedOn,
        row.Locator,
        references = row.OtherReferences,
        locators = row.MunicipalityCodeLocator is null ? null : new[] { row.Locator, row.MunicipalityCodeLocator },
        nature = EvidenceNature(row.AssertionKind),
        row.CorporateMandate,
        row.CorporateMandateOrganization,
        row.ParliamentaryEmployer,
        row.Sector,
        positionSector = row.Sector,
        positionSiren = row.CorporateMandate?.Siren,
        positionEvidenceKind = row.Kind,
        positionTitle = row.Title,
        positionOrganization = row.OrganizationName,
        positionOrganizationId = row.OrganizationId,
        positionStartDate = row.Kind == "appointment" ? null : row.EffectiveFrom,
        positionStartPrecision = row.Kind == "appointment" ? null : row.EffectiveFromPrecision,
        positionStartRaw = row.EffectiveFromRaw,
        positionEndDate = row.EffectiveTo,
        positionEndPrecision = row.EffectiveToPrecision,
        positionEndRaw = row.EffectiveToRaw,
        positionDateConflict = row.TemporalConflict,
        positionStatus = row.TemporalStatus,
        row.AffiliationRole,
        row.IsHearing,
        hearingAt = row.HearingOn,
        positionSignedAt = row.SignedOn,
        positionEffectiveOn = row.EffectiveOn,
        isDeclaredPosition = row.AssertionKind == "declaration",
        row.DeclaredRetained,
        declaredDateConflict = row.AssertionKind == "declaration" ? row.TemporalConflict : (bool?)null,
        declaredStartDate = row.AssertionKind == "declaration" ? row.EffectiveFrom : null,
        declaredStartDateRaw = row.AssertionKind == "declaration" ? row.EffectiveFromRaw : null,
        declaredStartDatePrecision = row.AssertionKind == "declaration" ? row.EffectiveFromPrecision : null,
        declaredEndDate = row.AssertionKind == "declaration" ? row.EffectiveTo : null,
        declaredEndDateRaw = row.AssertionKind == "declaration" ? row.EffectiveToRaw : null,
        declaredEndDatePrecision = row.AssertionKind == "declaration" ? row.EffectiveToPrecision : null,
        filedAt = row.FiledOn,
        row.FiledPrecision,
        row.DeclarationId,
        row.DeclarationVersion,
        row.DeclarationReference,
        row.OriginalSourceReference,
        row.IsDeclarationReading,
        row.MandatePeriod,
        row.FunctionPeriod
    };

    private sealed record Declarant(Guid Id, string Name, string Kind);

    private sealed record Relative(bool Parent, Guid Id, string Name, string? Subtitle, bool DirectoryGrouping,
        string Source, long Revision, string ObservationKey, string Producer, string Title, string ExternalId, string Url,
        string Version, string License, DateTime CollectedAt, string? PublishedAt, string Locator);

    private const string DirectoryLinks = """
        WITH candidate AS MATERIALIZED (
            SELECT observation_id AS id, subject_id, object_id FROM read_model.projected_relationship
            WHERE (subject_id = @id OR object_id = @id) AND (source, revision) = (@Source, @Revision)
        ), links AS (
            SELECT subject.entity_id = @id AS parent,
                   CASE WHEN subject.entity_id = @id THEN object.entity_id ELSE subject.entity_id END AS id,
                   CASE WHEN subject.entity_id = @id THEN object.observation_id ELSE subject.observation_id END AS target,
                   CASE WHEN subject.entity_id = @id THEN object.display_name ELSE subject.display_name END AS name,
                   relationship.relationship_type = 'DIRECTORY_GROUPING' AS DirectoryGrouping,
                   relationship.source, relationship.revision, relationship.external_id AS ObservationKey,
                   document.producer, document.title, document.external_id AS ExternalId, document.url, document.version,
                   document.license, document.collected_at AS CollectedAt, document.published_on::text AS PublishedAt, evidence.locator
        """ + "\n" + VisibleRelationship + "\n" + """
              AND document.id = @DocumentId
        ), ranked AS (
            SELECT *, row_number() OVER (PARTITION BY parent ORDER BY name, id) AS rank FROM links
        )
        SELECT parent, id, name, detail.original_type AS Subtitle, DirectoryGrouping, source, revision,
               ObservationKey, producer, title, ExternalId, url, version, license, CollectedAt, PublishedAt, locator
        FROM ranked JOIN ingestion.organization_observation AS detail ON detail.observation_id = target
        WHERE rank <= 250 ORDER BY parent, rank
        """;

    private async Task<IResult> OrganizationCareerAsync(string id, int page, int pageSize, CancellationToken token)
    {
        if (!ValidProfileId(id) || page is < 1 or > 2000 || pageSize is < 1 or > 100)
            return Results.BadRequest();

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var (entry, originals, party) = await OrganizationAsync(connection, transaction, id, token);
        if (entry is null && party is null)
            return Results.NotFound();

        var registered = party is { Siret: not null } or { Siren: null } ? null :
            await ReadLegalUnitAsync(connection, transaction, entry?.Id, party?.Siren, token);
        var matches = new Dictionary<Guid, object>();
        // A SIRET identifies a particular establishment, not all offices of the legal unit.
        static bool Establishment(OrganizationLegalUnit link) => link.IdentifierProof.RegistryIdentifiers
            .OfType<string>().Any(value => value.StartsWith("siret:", StringComparison.Ordinal));
        if (registered is not null && !Establishment(registered))
        {
            var unit = registered.LegalUnit;
            var others = await ReadRegistrationsAsync(connection, transaction,
                "reference.siren = @Siren AND reference.entity_id IS DISTINCT FROM @Id::uuid AND reference.purpose <> 'register'",
                new { unit.Siren, Id = entry?.Id }, token);
            foreach (var other in others.Where(o => o.LegalUnit.EntityId == unit.EntityId && !Establishment(o)))
            {
                var proofs = new List<object> { RegistrationProofItem(unit.Proof) };
                if (party is not null)
                    proofs.AddRange(party.Sources);
                else if (registered.IdentifierProof.Relation != "register")
                    proofs.Add(IdentifierProof(registered.IdentifierProof));
                proofs.Add(IdentifierProof(other.IdentifierProof));
                matches.TryAdd(other.IdentifierProof.OrganizationId, Registration(unit, proofs.ToArray()));
            }
        }

        var rows = await ProfilePositionsAsync(connection, transaction, [.. originals, .. matches.Keys], person: false,
            first: (page - 1) * pageSize, take: pageSize + 1, token);
        await transaction.CommitAsync(token);
        return Results.Ok(new
        {
            page,
            pageSize,
            hasMore = rows.Count > pageSize,
            items = rows.Take(pageSize).Select(row => ProfilePosition(row,
                row.OrganizationId is { } key ? matches.GetValueOrDefault(key) : null))
        });
    }

    private static object IdentifierProof(OrganizationIdentifierProof proof) => new
    {
        id = proof.SourceReference,
        publicReference = proof.SourceReference is not null,
        proof.SourceReference,
        proof.Producer,
        dataset = proof.Source,
        externalId = proof.DocumentKey,
        proof.ObservationKey,
        title = proof.Document,
        proof.License,
        url = proof.DocumentUrl,
        version = proof.DocumentVersion,
        sha256 = proof.DocumentSha256,
        proof.CollectedAt,
        proof.Locator,
        nature = "observed"
    };

    internal static bool ValidPersonId(string id) =>
        ValidProfileId(id) || id.Length is > 128 and <= 2048 && id.Contains(':') && !id.Any(char.IsControl);

    internal static async Task<Guid[]?> PersonMembersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string id, CancellationToken token) =>
        (await ResolvePersonAsync(connection, transaction, id, token))?.Members;

    private static async Task<(EntityDetail Entry, CanonicalIdentityReads.VerifiedProfile? Identity, Guid[] Members)?>
        ResolvePersonAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string id, CancellationToken token)
    {
        var (entry, originals) = await ProfileAsync(connection, transaction, "person", id, token);
        if (entry is null)
            return null;
        if (!id.StartsWith("canonical:person:", StringComparison.Ordinal))
            return (entry, null, originals);

        var verified = await CanonicalIdentityReads.VerifiedProfileAsync(connection, transaction, entry.Id, token);
        return verified is null ? null : (entry, verified, verified.Members);
    }

    private async Task<IResult> PersonCareerAsync(string id, int page, int pageSize, CancellationToken token)
    {
        if (!ValidPersonId(id) || page is < 1 or > 2000 || pageSize is < 1 or > 100)
            return Results.BadRequest();

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var person = await ResolvePersonAsync(connection, transaction, id, token);
        if (person is null)
            return Results.NotFound();

        var (_, verified, members) = person.Value;
        var rows = await ProfilePositionsAsync(connection, transaction, members, person: true,
            first: (page - 1) * pageSize, take: pageSize + 1, token, consolidated: verified is not null, chronology: true);
        await transaction.CommitAsync(token);
        return Results.Ok(new { page, pageSize, hasMore = rows.Count > pageSize, items = rows.Take(pageSize).Select(row => ProfilePosition(row)) });
    }

    private async Task<IResult> PersonProfileAsync(string id, CancellationToken token)
    {
        if (!ValidPersonId(id))
            return Results.BadRequest();

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var person = await ResolvePersonAsync(connection, transaction, id, token);
        if (person is null)
            return Results.NotFound();

        var (entry, verified, members) = person.Value;
        var decisions = await DecisionReads.ProfileAsync(connection, transaction, members, token);
        var positions = await ProfilePositionsAsync(connection, transaction, members, person: true,
            first: 0, take: 100 + entry.DeclaredProfessions.Count(), token, consolidated: verified is not null);
        var professions = positions.Where(p => p.PositionKind == "declared_profession");
        await transaction.CommitAsync(token);

        return Results.Ok(new
        {
            id = verified?.Id ?? id,
            name = verified?.Name ?? entry.Name,
            canonicalId = verified?.CanonicalId,
            entry.Kind,
            resolutionStatus = verified is not null ? "documented-identity" : entry.IdentityState switch
            {
                "source_identity" => "source-scoped",
                "provisional" => "unresolved",
                _ => entry.IdentityState
            },
            identities = verified?.Identities,
            links = verified?.Links,
            sources = verified?.Sources ?? [ProfileProof(entry)],
            declaredProfessions = professions.Select(p => new { label = p.Title, evidence = PositionProof(p) }),
            decisions,
            positions = positions.Where(p => p.PositionKind != "declared_profession").Take(100).Select(row => ProfilePosition(row))
        });
    }

    // The preview orders by holder. The numbered pages order by date and keep the original
    // person and organization. Apply the offset to visible observations only.
    private static async Task<List<PositionDetail>> ProfilePositionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid[] members, bool person, int first, int take, CancellationToken token,
        EntityDetail? preview = null, bool consolidated = false, bool chronology = false)
    {
        const string observed = """
            coalesce(proof.observed_on, detail.source_published_on,
                     CASE WHEN detail.position_kind <> 'parliamentary_mandate' THEN doc.published_on END)
            """;
        var order = chronology ? "detail.effective_from DESC NULLS LAST, proof.observed_on DESC NULLS LAST, role.observation_id DESC" :
            preview is not null ? "actor.display_name, role.external_id" :
            person && !consolidated ? $"(detail.position_kind = 'declared_profession') DESC, {observed} DESC NULLS LAST, role.external_id" :
            $"(detail.position_kind = 'declared_profession') DESC, detail.effective_from DESC NULLS LAST, {observed} DESC NULLS LAST, actor.source_entity_id, role.external_id";
        var predicate = person ? "person_id" : "organization_id";
        var plan = await PositionEpisodes.ForMembersAsync(connection, transaction, members, person, token,
            collapse: preview is null, includeMandates: !person || consolidated);
        var corporate = !person && (preview is null || preview.Source == "entreprises");
        var requested = $"SELECT observation_id FROM read_model.projected_position WHERE {predicate} = ANY(@members)";
        if (corporate)
            requested += "\nUNION\n" + CorporateBoundPositions;
        requested = CareerCandidates(requested);
        var roles = $"({requested}) AS requested JOIN read_model.projected_position AS role USING (observation_id)";
        var otherOrganization = corporate ? "OR role.organization_id <> ALL(@members)" : "";
        var (selected, witnesses) = await VisibleKeysAsync(connection, transaction, plan, $"""
            SELECT role.observation_id, NULL::text, NULL::text, requested.proposed
            FROM {roles}
            JOIN read_model.projected_identity AS actor ON actor.entity_id = role.person_id
            JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
            JOIN ingestion.observation AS proof ON proof.id = role.observation_id
            LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = role.observation_id
            JOIN ingestion.document AS doc ON doc.id = coalesce(linked.document_id, role.document_id)
            WHERE (@documentId::bigint IS NULL OR (doc.id, role.source, role.revision) = (@documentId, @source, @revision)
                   OR (role.source = @source AND EXISTS (
                       SELECT FROM ingestion.position_history h WHERE h.observation_id = role.observation_id))
                   {otherOrganization})
            ORDER BY {order}, role.observation_id
            """, new
        {
            members,
            documentId = members.Length == 1 ? preview?.DocumentId : null,
            source = preview?.Source,
            revision = preview?.Revision,
            episodePositions = plan.Proposals
        }, first, take, token);
        return await CareerPositionDetailsAsync(connection, transaction, selected.Select(k => k.Id).ToArray(), witnesses, token);
    }
}
