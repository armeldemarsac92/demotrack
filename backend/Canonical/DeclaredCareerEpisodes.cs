using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class CanonicalReads
{
    // Only members of an already verified person can attest one another's
    // declaration. Keep the date precision and the employer as part of the fact.
    private sealed record DeclaredActivity(long ObservationId, Guid PersonId, string Source, string ExternalId,
        string Title, string Kind, string Status, string Employer, string Sector, DateOnly Start, DateOnly End,
        string? StartPrecision, string? EndPrecision, bool? Retained, bool Placeholder, bool Conflict,
        bool? InvalidSiret, Array Identifiers, string Digest, string Locator, string? Filing, string? Version,
        string? FilingLocator)
    {
        private DateOnly LastPossibleEnd => EndPrecision switch
        {
            "year" => new(End.Year, 12, 31),
            "month" => new(End.Year, End.Month, DateTime.DaysInMonth(End.Year, End.Month)),
            _ => End
        };

        internal bool Complete =>
            !Placeholder && !Conflict && InvalidSiret != true && Start <= LastPossibleEnd &&
            !string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(Employer) &&
            StartPrecision is "year" or "month" or "day" && EndPrecision is "year" or "month" or "day" &&
            !string.IsNullOrWhiteSpace(Filing) && !string.IsNullOrWhiteSpace(Version) &&
            !string.IsNullOrWhiteSpace(FilingLocator) && Locator.StartsWith(FilingLocator + "/", StringComparison.Ordinal);
    }

    private static async Task<DeclaredActivity[][]> DeclaredActivitiesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid[] members, CancellationToken token)
    {
        var rows = await connection.QueryAsync<DeclaredActivity>(new CommandDefinition("""
            SELECT position.observation_id AS ObservationId, position.person_id AS PersonId,
                   position.source, position.external_id AS ExternalId,
                   detail.title, detail.position_kind AS Kind, detail.temporal_status AS Status,
                   organization.display_name AS Employer, office.sector,
                   detail.effective_from AS Start, detail.effective_to AS "End",
                   detail.effective_from_precision AS StartPrecision, detail.effective_to_precision AS EndPrecision,
                   detail.declared_retained AS Retained, detail.title_is_placeholder AS Placeholder,
                   detail.temporal_conflict OR timing.temporal_conflict AS Conflict,
                   office.invalid_siret AS InvalidSiret, office.registry_identifiers AS Identifiers,
                   document.sha256 AS Digest, evidence.locator,
                   filing.provider_id AS Filing, filing.provider_version AS Version, filing.locator AS FilingLocator
            FROM read_model.projected_position AS position
            JOIN ingestion.position_observation AS detail USING (observation_id)
            JOIN read_model.graph_position_time AS timing USING (observation_id)
            """ + "\n" + PositionEvidence + "\n" + """
            JOIN ingestion.organization_observation AS office ON office.observation_id = organization.observation_id
            LEFT JOIN ingestion.observation AS stored
              ON (stored.batch_id, stored.external_id) = (evidence.batch_id, evidence.source_record_id)
            LEFT JOIN LATERAL (
                SELECT d.provider_id, d.provider_version, d.locator
                FROM read_model.declaration d
                JOIN read_model.directory_current_revision current USING (source, revision)
                WHERE (d.observation_id, d.person_id, d.document_id) = (stored.id, position.person_id, document.id)
                LIMIT 1
            ) AS filing ON true
            WHERE position.person_id = ANY(@members) AND evidence.assertion_kind = 'declaration'
              AND detail.position_kind IN ('professional', 'consulting', 'management')
              AND detail.effective_from IS NOT NULL AND detail.effective_to IS NOT NULL
              AND detail.mandate_basis IS NULL AND position.employer_person_id IS NULL
            """, new { members }, transaction, commandTimeout: 2, cancellationToken: token));

        return rows.GroupBy(r => new
        {
            r.Title,
            r.Kind,
            r.Status,
            r.Employer,
            r.Sector,
            r.Start,
            r.End,
            r.StartPrecision,
            r.EndPrecision
        })
            .Where(group => group.Count() > 1).Select(group => group.ToArray()).ToArray();
    }

    private static async Task<List<EpisodePair>> RepeatedActivitiesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, DeclaredActivity[][] groups, HashSet<long> visible, CancellationToken token)
    {
        List<EpisodePair> matches = [];
        var candidates = groups.SelectMany(group => group).Select(role => role.ObservationId).Where(visible.Contains)
            .Distinct().ToArray();
        if (candidates.Length == 0)
            return matches;

        // A filing can acquire a verified employer after import. Use the same
        // live mandates and registration proofs as the individual position.
        var details = (await PositionDetailsAsync(connection, transaction, candidates, token))
            .ToDictionary(row => row.EvidenceId);
        foreach (var group in groups)
        {
            var roles = group.Where(r => details.ContainsKey(r.ObservationId))
                .OrderByDescending(r => details[r.ObservationId].CorporateMandateOrganization is not null)
                .ThenByDescending(r => details[r.ObservationId].ConfirmedMandate is not null)
                .ThenBy(r => r.Source, StringComparer.Ordinal).ThenBy(r => r.Filing, StringComparer.Ordinal)
                .ThenBy(r => r.Version, StringComparer.Ordinal).ThenBy(r => r.ExternalId, StringComparer.Ordinal).ToArray();
            if (roles.Length < 2 || roles.Any(r => !r.Complete) ||
                roles.DistinctBy(r => r.PersonId).Count() != roles.Length ||
                roles.DistinctBy(r => (r.Filing, r.Version)).Count() != roles.Length ||
                roles.DistinctBy(r => (r.Digest, r.Locator)).Count() != roles.Length ||
                roles.Any(r => r.Retained != roles[0].Retained) || !ConsistentEmployer(roles, details))
                continue;

            foreach (var witness in roles.Skip(1))
                matches.Add(new(roles[0].ObservationId, witness.ObservationId, true));
        }
        return matches;
    }

    private static bool ConsistentEmployer(DeclaredActivity[] roles, Dictionary<long, PositionDetail> details)
    {
        var positions = roles.Select(role => details[role.ObservationId]).ToArray();
        if (positions.DistinctBy(row => row.ParliamentaryEmployer?.Id).Count() != 1)
            return false;

        var verified = positions.Select(row => row.ConfirmedMandate).OfType<BodaccMandate>();
        var identifiers = roles.SelectMany(r => r.Identifiers.OfType<string>())
            .Concat(verified.Select(m => "siren:" + m.Siren)).Distinct(StringComparer.Ordinal).ToArray();
        var sirens = identifiers.Where(id => id.StartsWith("siren:", StringComparison.Ordinal)).Select(id => id[6..]).ToArray();
        var sirets = identifiers.Where(id => id.StartsWith("siret:", StringComparison.Ordinal)).Select(id => id[6..]).ToArray();
        return sirens.Length <= 1 && sirets.Length <= 1 && sirens.All(EntrepriseConnector.IsSiren) &&
               sirets.All(EntrepriseConnector.IsSiret) &&
               (sirens.Length == 0 || sirets.Length == 0 || sirets[0].StartsWith(sirens[0], StringComparison.Ordinal));
    }
}
