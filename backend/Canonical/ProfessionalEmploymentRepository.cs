using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class ProfessionalEmploymentRepository(NpgsqlConnection connection, NpgsqlTransaction transaction)
{
    internal sealed record Match(long ObservationId, Guid EmployerId, string Siren, string EmployerName,
        long IdentifierId, long RegistryId);

    private sealed record Episode(long ObservationId, Guid OrganizationId, long IdentifierId, string EmployerName,
        string? AttestedSiren, Array Identifiers, bool Biography, string Source, string EmploymentKey, string IdentifierKey,
        long DocumentId, string Sha256, string Url, string? Authority, string? Reference, bool? IsOriginal,
        string EmploymentRecord, string IdentifierRecord, string EmploymentLocator, string IdentifierLocator, Array OtherNumbers)
    {
        internal AttestationOrigin? Origin => Authority is null || Reference is null || IsOriginal is null
            ? null : new(Authority, Reference, IsOriginal.Value);

        internal string? VerifiedNumber()
        {
            if (Identifiers is not string[] ids || ids.Any(string.IsNullOrWhiteSpace) ||
                !ObservationReference.CanEncode(Source, EmploymentKey) || !ObservationReference.CanEncode(Source, IdentifierKey) ||
                string.IsNullOrWhiteSpace(Url) || string.IsNullOrWhiteSpace(EmploymentLocator) ||
                string.IsNullOrWhiteSpace(IdentifierLocator))
                return null;

            // A biography carries an attested identifier on the specific role.
            // A direct employment requires a single number on its own record.
            var number = AttestedSiren;
            if (!Biography)
            {
                if (EmploymentRecord != IdentifierRecord ||
                    (IdentifierLocator != EmploymentLocator && !IdentifierLocator.StartsWith(EmploymentLocator + "/", StringComparison.Ordinal)) ||
                    ids is not [var reference] ||
                    !reference.StartsWith("siren:", StringComparison.Ordinal))
                    return null;
                number = reference[6..];
            }

            return number is not null && BusinessNumbers.IsSiren(number) && BusinessNumbers.Consistent(ids, number)
                && OtherNumbers.Cast<string>().All(other => other == number) ? number : null;
        }
    }

    private sealed record Unit(Guid EntityId, long ObservationId, string Siren, string Source, string ObservationKey,
        long DocumentId, string Sha256, string Url, string Authority, string Reference, bool IsOriginal)
    {
        internal AttestationOrigin Origin => new(Authority, Reference, IsOriginal);
        internal bool Valid => Origin.IsDirect && ObservationReference.CanEncode(Source, ObservationKey) &&
            !string.IsNullOrWhiteSpace(Url);
    }

    private sealed record Attachment(long ObservationId, long DocumentId, string Sha256, string Url,
        string? Authority, string? Reference, bool? IsOriginal)
    {
        internal AttestationOrigin? Origin => Authority is null || Reference is null || IsOriginal is null
            ? null : new(Authority, Reference, IsOriginal.Value);
    }

    private CommandDefinition Command(string sql, object? parameters, CancellationToken token) =>
        new(sql, parameters, transaction, commandTimeout: 25, cancellationToken: token);

    internal async Task<Match[]> ReadAsync(CancellationToken token)
    {
        var episodes = new List<(Episode Role, string Siren)>();
        foreach (var role in await connection.QueryAsync<Episode>(Command(Episodes, null, token)))
            if (role.VerifiedNumber() is { } siren)
                episodes.Add((role, siren));
        if (episodes.Count == 0)
            return [];

        var numbers = episodes.Select(episode => episode.Siren).Distinct().ToArray();
        var units = (await connection.QueryAsync<Unit>(Command(Units, new { sirens = numbers }, token)))
            .Distinct().ToLookup(unit => unit.Siren);
        var biographyIds = episodes.Where(e => e.Role.Biography).Select(e => e.Role.ObservationId).ToArray();
        IEnumerable<Attachment> attachments = biographyIds.Length == 0 ? [] :
            await connection.QueryAsync<Attachment>(Command(Attachments, new { biographyIds }, token));
        var supports = attachments.ToLookup(piece => piece.ObservationId);

        var matches = new List<Match>();
        foreach (var (episode, number) in episodes)
        {
            if (units[number].ToArray() is not [var unit] || !unit.Valid ||
                unit.EntityId == episode.OrganizationId || unit.DocumentId == episode.DocumentId ||
                unit.Sha256 == episode.Sha256 || unit.Url == episode.Url)
                continue;

            if (episode.Biography)
            {
                var pieces = supports[episode.ObservationId];
                if (!pieces.Any(piece => AttestationOrigin.Independent([piece.Origin, unit.Origin])) ||
                    pieces.Any(piece => piece.DocumentId == unit.DocumentId || piece.Sha256 == unit.Sha256 || piece.Url == unit.Url))
                    continue;
            }
            else if (!AttestationOrigin.Independent([episode.Origin, unit.Origin]))
                continue;

            matches.Add(new(episode.ObservationId, unit.EntityId, number,
                episode.EmployerName, episode.IdentifierId, unit.ObservationId));
        }
        return matches.ToArray();
    }

    private const string Episodes = """
        WITH biographies AS MATERIALIZED (
            SELECT * FROM ingestion.verified_biography_organization
        ), eligible AS MATERIALIZED (
            SELECT detail.observation_id, detail.organization_key, detail.batch_id, detail.position_kind, biography.siren
            FROM ingestion.position_observation detail
            LEFT JOIN biographies biography ON (biography.observation_id, biography.batch_id, biography.organization_key) =
                (detail.observation_id, detail.batch_id, detail.organization_key)
            WHERE detail.temporal_status <> 'planned'
              AND (detail.position_kind = 'employment'
                  OR (detail.position_kind = 'professional' AND biography.siren IS NOT NULL))
        )
        SELECT detail.observation_id AS "ObservationId", role.organization_id AS "OrganizationId",
               organization.observation_id AS "IdentifierId", organization.normalized_name AS "EmployerName",
               detail.siren AS "AttestedSiren",
               organization.registry_identifiers AS "Identifiers", detail.position_kind = 'professional' AS "Biography",
               batch.source AS "Source", employment.external_id AS "EmploymentKey", identifier.external_id AS "IdentifierKey",
               document.id AS "DocumentId", document.sha256 AS "Sha256", document.url AS "Url",
               origin.original_authority AS "Authority", origin.original_reference AS "Reference", origin.is_original AS "IsOriginal",
               employment.source_record_id AS "EmploymentRecord", identifier.source_record_id AS "IdentifierRecord",
               employment.locator AS "EmploymentLocator", identifier.locator AS "IdentifierLocator",
               ARRAY(SELECT DISTINCT other.siren FROM biographies other WHERE (other.batch_id, other.organization_key) =
                   (detail.batch_id, detail.organization_key)) AS "OtherNumbers"
        FROM eligible detail
        JOIN read_model.projected_position role ON role.observation_id = detail.observation_id
        JOIN ingestion.batch batch ON (batch.id, batch.source, batch.revision) = (detail.batch_id, role.source, role.revision)
        JOIN ingestion.organization_observation organization ON (organization.batch_id, organization.source_entity_id) =
            (detail.batch_id, detail.organization_key)
        JOIN read_model.projected_identity employer ON (employer.entity_id, employer.observation_id, employer.source_entity_id) =
            (role.organization_id, organization.observation_id, detail.organization_key)
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = detail.observation_id LIMIT 1
        ) employment
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = organization.observation_id LIMIT 1
        ) identifier
        LEFT JOIN ingestion.observation_document employment_link ON employment_link.observation_id = employment.id
        LEFT JOIN ingestion.observation_document identifier_link ON identifier_link.observation_id = identifier.id
        JOIN ingestion.document document ON document.id = coalesce(employment_link.document_id, batch.document_id)
            AND document.id = coalesce(identifier_link.document_id, batch.document_id)
        LEFT JOIN ingestion.organization_identifier_origin origin ON origin.observation_id = identifier.id
        WHERE organization.organization_kind IN ('documented_organization', 'declared_organization')
          AND organization.invalid_siret IS NOT TRUE AND employer.kind = 'organization'
          AND employment.assertion_kind IN ('official_record', 'declaration')
          AND identifier.assertion_kind = employment.assertion_kind
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id)
          AND read_model.observation_is_published(employment.id) AND read_model.observation_is_published(identifier.id)
          AND (detail.position_kind = 'employment' OR organization.organization_kind = 'documented_organization')
        """;

    private const string Units = """
        SELECT unit.entity_id AS "EntityId", unit.observation_id AS "ObservationId", unit.siren AS "Siren",
               proof.source AS "Source", proof.external_id AS "ObservationKey", proof.document_id AS "DocumentId",
               document.sha256 AS "Sha256", document.url AS "Url",
               origin.original_authority AS "Authority", origin.original_reference AS "Reference", origin.is_original AS "IsOriginal"
        FROM knowledge.verified_unit unit
        JOIN ingestion.organization_identifier_origin origin ON origin.observation_id = unit.observation_id
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.graph_proof_document WHERE id = unit.observation_id LIMIT 1
        ) proof
        JOIN ingestion.document document ON document.id = proof.document_id
        WHERE unit.siren = ANY(@sirens) AND proof.assertion_kind = 'official_record' AND btrim(proof.locator) <> ''
          AND EXISTS (SELECT FROM read_model.legal_unit_status status WHERE status.siren = unit.siren AND status.outcome = 'checked')
        """;

    private const string Attachments = """
        SELECT piece.role_observation_id AS "ObservationId", piece.document_id AS "DocumentId", piece.sha256 AS "Sha256",
               piece.url AS "Url", origin.original_authority AS "Authority", origin.original_reference AS "Reference",
               origin.is_original AS "IsOriginal"
        FROM ingestion.current_biography_attachment piece
        LEFT JOIN ingestion.biography_identifier_origin origin ON (origin.role_observation_id, origin.document_id) =
            (piece.role_observation_id, piece.document_id)
        WHERE piece.role_observation_id = ANY(@biographyIds)
        """;
}
