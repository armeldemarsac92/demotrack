using System.Text.Json.Serialization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalReads
{
    private static async Task<HashSet<long>> CareerVisibleKeysAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long[] ids, CancellationToken token, bool includeSecondary = false)
    {
        const string candidate = """
            WITH candidate AS MATERIALIZED (
                SELECT observation_id AS id, person_id, organization_id FROM read_model.projected_position
                WHERE observation_id = ANY(@ids)
            ) SELECT position.observation_id
            """;
        return (await connection.QueryAsync<long>(new CommandDefinition(candidate + "\n" +
            (includeSecondary ? VisiblePositionProof : VisiblePosition), new { ids }, transaction,
            commandTimeout: 2, cancellationToken: token))).ToHashSet();
    }

    // The ordinary position list hides redundant readings. Their exact public
    // documentary observations are still addressable while that support exists.
    private static readonly string VisiblePositionProof = VisiblePosition.Replace("FROM read_model.position", "FROM read_model.supported_position", StringComparison.Ordinal)
        + """

        AND (EXISTS (SELECT FROM read_model.position visible WHERE visible.observation_id = position.observation_id)
             OR EXISTS (SELECT FROM read_model.secondary_document_position support WHERE support.observation_id = position.observation_id))
        """;

    private static async Task<List<PositionDetail>> CareerPositionDetailsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long[] selected, Dictionary<long, long[]> witnessesById, CancellationToken token)
    {
        if (selected.Length == 0)
            return [];

        // Secondary readings may belong to a corroborating declaration as
        // well as the representative. Keep their original source references.
        var members = selected.SelectMany(id => witnessesById.GetValueOrDefault(id, []).Prepend(id)
            .Select(member => (Primary: id, Member: member))).ToArray();
        var secondary = (await connection.QueryAsync<(long Primary, long Support)>(new CommandDefinition("""
            SELECT primary_observation_id, observation_id FROM read_model.secondary_document_position
            WHERE primary_observation_id = ANY(@owners)
            """, new { owners = members.Select(item => item.Member).Distinct().ToArray() },
            transaction, commandTimeout: 2, cancellationToken: token))).ToLookup(link => link.Primary, link => link.Support);
        var pairs = members.SelectMany(link => secondary[link.Member].Prepend(link.Member)
                .Where(id => id != link.Primary).Select(id => (link.Primary, Support: id)))
            .Distinct().ToArray();
        var witnesses = pairs.Select(pair => pair.Support).Distinct().ToArray();
        var visible = witnesses.Length == 0 ? [] : await CareerVisibleKeysAsync(connection, transaction, witnesses, token, includeSecondary: true);
        var rows = await PositionDetailsAsync(connection, transaction, selected.Concat(visible).Distinct().ToArray(), token);
        var byId = rows.ToDictionary(row => row.EvidenceId);
        var appointments = await CareerAppointmentProofsAsync(connection, transaction, byId.Keys.ToArray(), token);
        var byPrimary = pairs.Where(pair => visible.Contains(pair.Support) && byId.ContainsKey(pair.Support)).ToLookup(pair => pair.Primary);
        return selected.Where(byId.ContainsKey).Select(id =>
        {
            var row = byId[id];
            var peers = byPrimary[id].Select(pair => pair.Support).ToArray();
            var proofs = peers.Select(peer => CareerEvidence.From(byId[peer]))
                .Concat(peers.Prepend(id).SelectMany(key => appointments[key]))
                .DistinctBy(proof => proof.EvidenceId)
                .OrderBy(proof => proof.Kind == "appointment")
                .ThenBy(proof => proof.Source, StringComparer.Ordinal)
                .ThenBy(proof => proof.ObservationKey, StringComparer.Ordinal).ToArray();
            return proofs.Length == 0 ? row : row with { FactId = id, FactEvidence = proofs };
        }).ToList();
    }

    // The full public dossier reads can involve every supporting article.
    // Use their indexes only to skip unrelated pages, never as publication evidence.
    private static async Task<ILookup<long, CareerEvidence>> CareerAppointmentProofsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long[] positions, CancellationToken token)
    {
        const string candidates = """
            SELECT claim_observation_id FROM knowledge.identity_candidate
            WHERE method = 'nominal_document' AND claim_observation_id = ANY(@positions)
            UNION
            SELECT id FROM (
                SELECT assignment_id, mandate_id FROM knowledge.government_dossier_resolution
                UNION ALL
                SELECT assignment_id, mandate_id FROM knowledge.archived_government_dependency
            ) dossier
            CROSS JOIN LATERAL (VALUES (dossier.assignment_id), (dossier.mandate_id)) role(id)
            WHERE id = ANY(@positions)
            """;
        var ids = (await connection.QueryAsync<long>(new CommandDefinition(candidates,
            new { positions }, transaction, commandTimeout: 2, cancellationToken: token))).ToArray();
        IEnumerable<(long Claim, CareerEvidence Evidence)> links = ids.Length == 0 ? [] :
            await connection.QueryAsync<long, CareerEvidence, (long Claim, CareerEvidence Evidence)>(
                new CommandDefinition(CareerAppointments, new { ids }, transaction,
                    commandTimeout: 2, cancellationToken: token), (claim, proof) => (claim, proof with
                    { SourceReference = Reference("decision", proof.Source, proof.Revision, proof.ObservationKey) }),
                splitOn: "EvidenceId");
        return links.ToLookup(piece => piece.Claim, piece => piece.Evidence);
    }

    // An appointment supports the exact function recorded in a cited assignment,
    // a government dossier or an independently attested cabinet opinion.
    // Keep the act's own explicit dates on its proof.
    private const string CareerAppointments = """
        SELECT DISTINCT role.observation_id AS Claim, decision.observation_id AS EvidenceId,
               'appointment'::text AS Kind, NULL::text AS SourceReference, decision.source, decision.revision,
               proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey, decision.title,
               proof.locator, document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion,
               document.sha256 AS DocumentSha256, document.license, proof.document_references AS OtherReferences,
               decision.effective_on::text AS EffectiveFrom,
               CASE WHEN decision.effective_on IS NOT NULL THEN 'day' END AS EffectiveFromPrecision,
               NULL::text AS EffectiveFromRaw, NULL::text AS EffectiveTo, NULL::text AS EffectiveToPrecision,
               NULL::text AS EffectiveToRaw, false AS TemporalConflict, 'unknown'::text AS TemporalStatus,
               proof.observed_on::text AS ObservedOn, decision.published_on::text AS PublishedOn,
               document.collected_at AS CollectedAt, false AS IsHearing, NULL::text AS HearingOn,
               decision.subject_name AS PersonName, NULL::text AS OrganizationName, NULL::uuid AS OrganizationId,
               NULL::text AS FiledOn, NULL::text AS FiledPrecision, NULL::boolean AS DeclaredRetained,
               decision.signed_on::text AS SignedOn
        FROM unnest(@ids::bigint[]) AS requested(id)
        JOIN knowledge.position role ON role.observation_id = requested.id
        CROSS JOIN LATERAL (
            SELECT current.decision_observation_id FROM read_model.cited_assignment current
            WHERE (current.canonical_id, current.claim_observation_id) = (role.person_id, role.observation_id)
            UNION ALL
            SELECT candidate.decision_observation_id
            FROM knowledge.identity_candidate candidate
            CROSS JOIN LATERAL (
                SELECT FROM knowledge.registered_appointment_proof supported
                WHERE (supported.claim_observation_id, supported.decision_observation_id) =
                      (candidate.claim_observation_id, candidate.decision_observation_id)
                LIMIT 1
            ) admitted
            WHERE (candidate.claimant_id, candidate.claim_observation_id) = (role.person_id, role.observation_id)
              AND (candidate.method, candidate.rule_version) = ('nominal_document', 2)
              AND candidate.state = 'confirmed' AND candidate.reference_id = ''
              AND NOT read_model.identity_link_excluded(candidate.claimant_id, candidate.subject_id)
            UNION ALL
            SELECT min(current.appointment_id) FROM read_model.government_dossier current
            WHERE (current.canonical_id, current.assignment_id) = (role.person_id, role.observation_id)
            GROUP BY current.assignment_id
            HAVING count(DISTINCT current.appointment_id) = 1
            UNION ALL
            SELECT current.appointment_id FROM read_model.government_dossier current
            WHERE (current.alias_id, current.mandate_id) = (role.person_id, role.observation_id)
              AND current.alias_id = current.declarant_id
            OFFSET 0
        ) link
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.nominal_decision current WHERE current.observation_id = link.decision_observation_id LIMIT 1
        ) decision
        JOIN ingestion.observation proof ON proof.id = decision.observation_id
        LEFT JOIN ingestion.observation_document linked ON linked.observation_id = proof.id
        JOIN ingestion.document document ON document.id = coalesce(linked.document_id, decision.document_id)
        WHERE decision.decision_kind = 'nomination'
          AND read_model.observation_is_published(proof.id)
        ORDER BY Claim, EvidenceId
        """;

    private sealed record CareerEvidence(long EvidenceId, string Kind, string? SourceReference, string Source, long Revision,
        string AssertionKind, string ObservationKey, string Title, string Locator, string Producer, string Document,
        string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, string License,
        Array OtherReferences, string? EffectiveFrom, string? EffectiveFromPrecision, string? EffectiveFromRaw,
        string? EffectiveTo, string? EffectiveToPrecision, string? EffectiveToRaw, bool TemporalConflict,
        string TemporalStatus, string? ObservedOn, string? PublishedOn, DateTime CollectedAt,
        [property: JsonIgnore] bool IsHearing, [property: JsonIgnore] string? HearingOn,
        string PersonName, string? OrganizationName, Guid? OrganizationId, string? FiledOn, string? FiledPrecision,
        bool? DeclaredRetained, string? SignedOn = null)
    {
        public Hearing? Hearing => IsHearing ? new(HearingOn) : null;
        public string? EffectiveOn => Kind == "appointment" ? EffectiveFrom : null;
        public AttestedPeriod? MandatePeriod { get; init; }
        public AttestedPeriod? FunctionPeriod { get; init; }
        public string? AffiliationRole { get; init; }
        public string? Sector { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CorporateMandate? CorporateMandate { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CorporateMandateOrganization? CorporateMandateOrganization { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ParliamentaryEmployer? ParliamentaryEmployer { get; init; }
        public string? DeclarationReference { get; init; }
        public string? DeclarationId { get; init; }
        public string? DeclarationVersion { get; init; }
        public string? OriginalSourceReference { get; init; }
        public bool IsDeclarationReading { get; init; }
        [JsonIgnore]
        public string? MunicipalityCodeLocator { get; init; }

        public static CareerEvidence From(PositionDetail row, string kind = "corroborating_position") =>
            new(row.EvidenceId, kind, row.SourceReference,
            row.Source, row.Revision, row.AssertionKind, row.ObservationKey, row.Title, row.Locator, row.Producer, row.Document,
            row.DocumentUrl, row.DocumentKey, row.DocumentVersion, row.DocumentSha256, row.License, row.OtherReferences,
            row.EffectiveFrom, row.EffectiveFromPrecision, row.EffectiveFromRaw, row.EffectiveTo, row.EffectiveToPrecision,
            row.EffectiveToRaw, row.TemporalConflict, row.TemporalStatus, row.ObservedOn, row.PublishedOn, row.CollectedAt,
            row.IsHearing, row.HearingOn, row.PersonName, row.OrganizationName, row.OrganizationId, row.FiledOn, row.FiledPrecision, row.DeclaredRetained)
            {
                MandatePeriod = row.MandatePeriod,
                FunctionPeriod = row.FunctionPeriod,
                AffiliationRole = row.AffiliationRole,
                Sector = row.Sector,
                CorporateMandate = row.CorporateMandate,
                CorporateMandateOrganization = row.CorporateMandateOrganization,
                ParliamentaryEmployer = row.ParliamentaryEmployer,
                DeclarationReference = row.DeclarationReference,
                DeclarationId = row.DeclarationId,
                DeclarationVersion = row.DeclarationVersion,
                IsDeclarationReading = row.IsDeclarationReading,
                OriginalSourceReference = row.OriginalSourceReference,
                MunicipalityCodeLocator = row.MunicipalityCodeLocator
            };
    }
}
