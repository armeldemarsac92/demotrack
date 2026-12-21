using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// Bind the private value to its own retained observation. Never send it in
// the generic JSON used by withdrawal keys, public records or review inputs.
internal static class PersonBirthDates
{
    internal static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        IReadOnlyList<Observation> observations, CancellationToken token)
    {
        var dates = observations.OfType<PersonObservation>()
            .Where(person => person.BirthDate is not null && person.Evidence.IsPublic)
            .Select(person => (person.Evidence.ExternalId, Date: person.BirthDate!, person.BirthOrigin)).ToArray();
        if (dates.Length == 0)
            return;

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.person_birth_date (observation_id, value, precision, locator,
                                                     original_authority, original_reference, is_original)
            SELECT proof.id, supplied.value, supplied.precision, supplied.locator,
                   supplied.authority, supplied.reference, supplied.is_original
            FROM unnest(@keys, @dates::date[], @precisions, @locators, @authorities, @references, @originals)
                AS supplied(key, value, precision, locator, authority, reference, is_original)
            JOIN ingestion.public_observation AS proof
              ON proof.batch_id = @batchId AND proof.external_id = supplied.key AND proof.kind = 'person'
            WHERE NOT EXISTS (
                SELECT FROM ingestion.observation_document linked
                JOIN ingestion.withdrawn_document withdrawn ON withdrawn.id = linked.document_id
                WHERE linked.observation_id = proof.id
            )
            """, new
        {
            batchId,
            keys = dates.Select(item => item.ExternalId).ToArray(),
            dates = dates.Select(item => item.Date.Value).ToArray(),
            precisions = dates.Select(item => item.Date.Precision).ToArray(),
            locators = dates.Select(item => item.Date.Locator).ToArray(),
            authorities = dates.Select(item => item.BirthOrigin?.Authority).ToArray(),
            references = dates.Select(item => item.BirthOrigin?.Reference).ToArray(),
            originals = dates.Select(item => item.BirthOrigin?.IsOriginal).ToArray()
        }, transaction, cancellationToken: token));
    }

    internal static Task RemoveWithdrawnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition("""
            DELETE FROM ingestion.person_birth_date birth
            USING ingestion.observation proof JOIN ingestion.batch batch ON batch.id = proof.batch_id
            WHERE birth.observation_id = proof.id AND batch.source = @source
              AND (NOT EXISTS (SELECT FROM ingestion.public_observation active WHERE active.id = proof.id)
                   OR EXISTS (
                       SELECT FROM ingestion.observation_document linked
                       JOIN ingestion.withdrawn_document withdrawn ON withdrawn.id = linked.document_id
                       WHERE linked.observation_id = proof.id
                   ))
            """, new { source }, transaction, cancellationToken: token));
}
