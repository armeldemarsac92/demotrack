using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record BodaccMandateCollection(string Outcome, long? PositionObservationId, DateTimeOffset CollectedAt,
    BiographyOrganizationAttestation? Attestation, IReadOnlyList<string>? CorrectedNoticeIds = null);

internal sealed class CanonicalBodaccMandates(NpgsqlDataSource dataSource, IHttpClientFactory clients, TimeProvider clock)
{
    internal const string Source = "bodacc";
    internal static string[] EligibilityTitles => HatvpBodaccTitles.Eligible;

    // The overlap is guaranteed even when the HATVP dates only specify a month or year.
    internal const string EligibleMandates = """
        SELECT mandate.position_key AS PositionKey, mandate.position_observation_id AS PositionObservationId,
               mandate.batch_id, mandate.request_hash, person.given_name AS GivenName, person.family_name AS FamilyName,
               organization.display_name AS OrganizationName, role.title AS Title,
               bounds.from_day AS FromDay, bounds.through_day AS ThroughDay,
               to_char(role.effective_from, CASE role.effective_from_precision
                   WHEN 'year' THEN 'YYYY' WHEN 'month' THEN 'YYYY-MM' ELSE 'YYYY-MM-DD' END) AS DeclaredStart,
               to_char(role.effective_to, CASE role.effective_to_precision
                   WHEN 'year' THEN 'YYYY' WHEN 'month' THEN 'YYYY-MM' ELSE 'YYYY-MM-DD' END) AS DeclaredEnd
        FROM ingestion.current_hatvp_bodacc_position AS mandate
        JOIN ingestion.position_observation AS role ON role.observation_id = mandate.position_observation_id
        JOIN ingestion.person_observation AS person ON person.observation_id = mandate.person_observation_id
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = mandate.organization_observation_id
        JOIN ingestion.declaration_observation AS filing ON filing.observation_id = mandate.declaration_observation_id
        CROSS JOIN LATERAL (
            SELECT CASE filing.filed_precision
                WHEN 'year' THEN filing.filed_value || '-01-01'
                WHEN 'month' THEN filing.filed_value || '-01'
                WHEN 'day' THEN filing.filed_value
                WHEN 'second' THEN left(filing.filed_value, 10)
            END AS filed_day
        ) AS declared
        CROSS JOIN LATERAL (
            SELECT CASE role.effective_from_precision
                WHEN 'year' THEN make_date(extract(year FROM role.effective_from)::integer, 12, 31)
                WHEN 'month' THEN (date_trunc('month', role.effective_from::timestamp) + interval '1 month' - interval '1 day')::date
                ELSE role.effective_from
            END AS from_day,
            CASE WHEN declared.filed_day ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$' AND pg_input_is_valid(declared.filed_day, 'date')
                THEN least(role.effective_to, declared.filed_day::date)
            END AS through_day
        ) AS bounds
        WHERE lower(btrim(role.title)) = ANY (@titles)
          AND role.effective_from_precision IS NOT NULL AND role.effective_to_precision IS NOT NULL
          AND btrim(person.given_name) <> '' AND btrim(person.family_name) <> '' AND btrim(organization.display_name) <> ''
          AND bounds.from_day > DATE '0001-01-01' AND bounds.from_day < bounds.through_day AND bounds.through_day <= @today
        """;

    public async Task<BodaccMandateCollection> CollectAsync(string positionKey, CancellationToken token)
    {
        var collectedAt = clock.GetUtcNow();
        MandateRow? mandate;
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            mandate = await connection.QuerySingleOrDefaultAsync<MandateRow>(new CommandDefinition($"""
                SELECT PositionObservationId, GivenName, FamilyName, OrganizationName, Title, FromDay, ThroughDay,
                       DeclaredStart, DeclaredEnd
                FROM ({EligibleMandates}) AS eligible
                WHERE eligible.PositionKey = @positionKey
                """, new { positionKey, titles = EligibilityTitles, today = DateOnly.FromDateTime(collectedAt.UtcDateTime) },
                commandTimeout: 2, cancellationToken: token));
        }

        if (mandate is null)
        {
            return new BodaccMandateCollection("ineligible", null, collectedAt, null);
        }

        using var client = clients.CreateClient(Source);
        var corrections = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            var attestation = await BiographyBodaccEvidence.ObserveMandateAsync(client, clock, mandate.GivenName, mandate.FamilyName,
                mandate.OrganizationName, HatvpBodaccTitles.Normalize(mandate.Title), mandate.FromDay, mandate.ThroughDay,
                mandate.DeclaredStart, mandate.DeclaredEnd, token, reportCorrection: id => corrections.Add(id));
            return new BodaccMandateCollection(attestation is null ? "no-result" : "confirmed", mandate.PositionObservationId,
                collectedAt, attestation, corrections.Count == 0 ? null : corrections.ToArray());
        }
        catch (BodaccHistoryIncompleteException)
        {
            return new BodaccMandateCollection("history-incomplete", mandate.PositionObservationId, collectedAt, null,
                corrections.Count == 0 ? null : corrections.ToArray());
        }
    }

    private sealed record MandateRow(long PositionObservationId, string GivenName, string FamilyName, string OrganizationName,
        string Title, DateOnly FromDay, DateOnly ThroughDay, string DeclaredStart, string DeclaredEnd);
}
