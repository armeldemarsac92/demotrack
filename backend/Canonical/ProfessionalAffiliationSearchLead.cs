using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record DocumentarySearchInput(byte[] Fingerprint, long[] PremiseObservationIds);

internal sealed class ProfessionalAffiliationSearchLead
{
    public string GivenName { get; init; } = "";
    public string FamilyName { get; init; } = "";
    public DateOnly AfterOn { get; init; }
    public byte[] Fingerprint { get; init; } = [];
    public long[] PremiseObservationIds { get; init; } = [];

    public static async Task<ProfessionalAffiliationSearchLead?> ReadAsync(NpgsqlDataSource dataSource, string requestKey,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<ProfessionalAffiliationSearchLead>(new CommandDefinition("""
            WITH leads AS MATERIALIZED (
                SELECT given_name, family_name, after_on, proofs, premise_observation_ids
                FROM knowledge.pending_professional_affiliation WHERE request_key = @requestKey
            )
            SELECT given_name AS GivenName, family_name AS FamilyName, min(after_on) OVER () AS AfterOn,
                   inputs.fingerprint AS Fingerprint, inputs.premises AS PremiseObservationIds
            FROM leads CROSS JOIN (
                SELECT sha256(convert_to(jsonb_agg(DISTINCT proofs ORDER BY proofs)::text, 'UTF8')) AS fingerprint,
                       knowledge.professional_affiliation_search_premises(array_agg(premise_observation_ids)) AS premises
                FROM leads
            ) AS inputs
            ORDER BY given_name, family_name LIMIT 1
            """, new { requestKey }, cancellationToken: token));
    }

    public bool IsMentionedIn(ObservationSnapshot snapshot)
    {
        var fullName = ObservationNames.Normalize($"{GivenName} {FamilyName}");
        var people = snapshot.Observations.OfType<PersonObservation>().Where(person => person.Evidence.IsPublic
            && ObservationNames.Normalize($"{person.GivenName} {person.FamilyName}") == fullName)
            .Select(person => person.SourceEntityId)
            .ToHashSet(StringComparer.Ordinal);
        return snapshot.Observations.OfType<PositionObservation>().Any(position => position.Evidence.IsPublic
            && people.Contains(position.PersonKey) && position.AffiliationIdentityRole == AffiliationIdentityRole.Mention
            && (position.AffiliationHearingOn ?? position.SourcePublishedOn ?? position.Evidence.ObservedOn) > AfterOn);
    }
}
