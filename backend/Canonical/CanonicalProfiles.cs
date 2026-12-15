using System.Data;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalReads
{
    private static void MapProfiles(WebApplication app)
    {
        app.MapGet("/api/organizations/{id}", (string id, CanonicalReads reads, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            return reads.OrganizationProfileAsync(id, token);
        });
    }

    private static bool ValidProfileId(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_' or ' ') ||
        id.Length is 150 or 173 && System.Text.RegularExpressions.Regex.IsMatch(id,
            @"\A(?:canonical:organization:)?reading:[a-f0-9]{64}:organization:[a-f0-9]{64}\z");

    private static async Task<EntityDetail?> ProfileAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string kind, string id, CancellationToken token)
    {
        // Keep the requested source record, even when the graph also has a corroborated identity.
        var prefix = $"canonical:{kind}:";
        var key = id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : id;
        var filter = Guid.TryParse(key, out var guid) ? "entry.entity_id = @guid" :
            """
            entry.entity_id = (
                SELECT (array_agg(id))[1] FROM knowledge.identity
                WHERE kind = @kind AND source_entity_id = @key HAVING count(*) = 1)
            """;
        return await connection.QuerySingleOrDefaultAsync<EntityDetail>(new CommandDefinition(
            EntityQuery + $"\nWHERE entry.kind = @kind AND {filter} AND " + VisibleIdentityConditions,
            new { kind, key, guid }, transaction, commandTimeout: 2, cancellationToken: token));
    }

    private async Task<IResult> OrganizationProfileAsync(string id, CancellationToken token)
    {
        if (!ValidProfileId(id))
            return Results.BadRequest();

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        CommandDefinition Query(string sql, object? parameters = null) =>
            new(sql, parameters, transaction, commandTimeout: 2, cancellationToken: token);

        await connection.ExecuteAsync(Query("SET LOCAL jit = off; SET LOCAL plan_cache_mode = force_generic_plan"));
        var entry = await ProfileAsync(connection, transaction, "organization", id, token);
        if (entry is null)
            return Results.NotFound();

        var context = new { entry.Id, entry.Source, entry.Revision, entry.DocumentId };
        var links = entry.Source == DilaConnector.Source
            ? (await connection.QueryAsync<Relative>(Query(DirectoryLinks, context))).AsList() : [];
        var keys = (await connection.QueryAsync<long>(Query(OrganizationPreview, context))).ToArray();
        var positions = keys.Length == 0 ? [] : (await PositionDetailsAsync(connection, transaction, keys, token)).AsList();
        var codes = positions.Select(p => p.MunicipalityCode).OfType<string>().Distinct().ToArray();

        var identifiers = entry.RegistryIdentifiers?.OfType<string>().ToArray() ?? [];
        string? Value(string prefix) => identifiers.Where(i => i.StartsWith(prefix, StringComparison.Ordinal))
            .Distinct().ToArray() is [var value] ? value[prefix.Length..] : null;
        var siret = Value("siret:");
        var siren = Value("siren:");
        if (entry.InvalidSiret == true || !EntrepriseConnector.IsSiret(siret))
            siret = null;
        if (entry.InvalidSiret == true || !EntrepriseConnector.IsSiren(siren) ||
            (siret is not null && !siret.StartsWith(siren!, StringComparison.Ordinal)))
            siren = null;
        var match = siren is null ? null : await ReadLegalUnitAsync(connection, transaction, entry.Id, null, token);
        var registrant = siren is null || entry.Source == LobbyingConnector.Source ? null :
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

        var directory = entry.OrganizationKind == "directory_group";
        return Results.Ok(new
        {
            id,
            entry.Name,
            entry.Kind,
            entry.Subtitle,
            isDirectory = directory,
            entry.Acronym,
            entry.Mission,
            entry.Website,
            entry.UsageName,
            siren,
            siret,
            municipalityCode = codes is [var code] ? code : null,
            entry.FormerNames,
            entry.Sectors,
            entry.LobbyingCategories,
            lobbyingOrganization = registrant,
            sources = new[] { ProfileProof(entry) },
            legalIdentity = match is null ? null : Registration(match.LegalUnit),
            parents = links.Where(l => l.Parent).Select(Related),
            children = links.Where(l => !l.Parent).Select(Related),
            positions = positions.Select(ProfilePosition)
        });
    }

    private static object Registration(LegalUnitEntry unit) => new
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
        sources = new[] { new
        {
            id = unit.Proof.SourceReference, publicReference = unit.Proof.SourceReference is not null,
            unit.Proof.SourceReference, unit.Proof.Producer, dataset = unit.Proof.Source, externalId = unit.Proof.DocumentKey,
            unit.Proof.ObservationKey, title = unit.Proof.Document, unit.Proof.License,
            url = unit.Proof.DocumentUrl, version = unit.Proof.DocumentVersion,
            sha256 = unit.Proof.DocumentSha256, unit.Proof.CollectedAt, unit.Proof.Locator, nature = "legal-register"
        } }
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

    private static object ProfilePosition(PositionDetail row) => new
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
        endDate = row.EffectiveTo,
        endPrecision = row.EffectiveToPrecision,
        dateConflict = row.TemporalConflict,
        observedAt = row.ObservedOn ?? row.PublishedOn,
        person = new { id = row.PersonId, name = row.PersonName, kind = "person" },
        sources = new[] { new
        {
            id = row.SourceReference, publicReference = row.SourceReference is not null, row.SourceReference,
            row.Producer, dataset = row.Source, title = row.Document, externalId = row.DocumentKey, row.ObservationKey,
            url = row.DocumentUrl, version = row.DocumentVersion, sha256 = row.DocumentSha256, row.License,
            row.CollectedAt, publishedAt = row.PublishedOn, row.Locator, references = row.OtherReferences,
            locators = row.MunicipalityCodeLocator is null ? null : new[] { row.Locator, row.MunicipalityCodeLocator },
            nature = EvidenceNature(row.AssertionKind), row.DeclaredRetained, filedAt = row.FiledOn, row.FiledPrecision,
            row.DeclarationReference, row.OriginalSourceReference, row.IsDeclarationReading
        } }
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

    // Stop at the first 100 visible positions in the historical order.
    private const string OrganizationPreview = """
        SELECT item.id
        FROM (
            SELECT p.observation_id AS id, p.person_id, p.organization_id, person.display_name, p.external_id
            FROM read_model.projected_position AS p
            JOIN read_model.projected_identity AS person ON person.entity_id = p.person_id
            WHERE (p.organization_id, p.source, p.revision) = (@Id, @Source, @Revision)
            ORDER BY person.display_name, p.external_id OFFSET 0
        ) AS item
        CROSS JOIN LATERAL (
            WITH candidate AS (SELECT item.id, item.person_id, item.organization_id)
            SELECT 1
        """ + "\n" + VisiblePosition + "\n" + """
              AND document.id = @DocumentId
            LIMIT 1
        ) AS visible
        ORDER BY item.display_name, item.external_id LIMIT 100
        """;
}
