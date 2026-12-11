using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class DeclaredParliamentaryEmployment
{
    public const string Lock = "SELECT pg_advisory_xact_lock(hashtextextended('demotrack.declared_parliamentary_employment', 0));";

    public static async Task RefreshPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        long revision, long previousRevision, bool rebuild, CancellationToken token)
    {
        if (!UsesSource(source))
            return;

        await connection.ExecuteAsync(new CommandDefinition(Lock, transaction: transaction, cancellationToken: token));
        if (rebuild || source == HatvpConnector.Source)
        {
            await connection.ExecuteAsync(new CommandDefinition(FullRefresh, transaction: transaction, cancellationToken: token));
            return;
        }

        await connection.ExecuteAsync(new CommandDefinition(ParliamentaryEditions + PublicationNames,
            EditionParameters(source, revision, previousRevision), transaction, cancellationToken: token));
    }

    public static async Task RefreshWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        string scope, string key, CancellationToken token)
    {
        if (!UsesSource(source))
            return;

        await connection.ExecuteAsync(new CommandDefinition(Lock, transaction: transaction, cancellationToken: token));
        if (source == HatvpConnector.Source)
        {
            await connection.ExecuteAsync(new CommandDefinition(UnavailableHatvpProofs,
                transaction: transaction, cancellationToken: token));
            return;
        }

        await connection.ExecuteAsync(new CommandDefinition(ParliamentaryEditions + WithdrawalNames, new
        {
            source, scope, key, AssemblyUrl = AssembleeConnector.ExportUrl, ArchiveUrl = AssembleeConnector.ArchiveUrl,
            SenateUrl = SenatConnector.ExportUrl
        }, transaction, cancellationToken: token));
    }

    private static bool UsesSource(string source) => source is
        HatvpConnector.Source or AssembleeConnector.Source or AssembleeConnector.ArchiveSource or SenatConnector.Source;

    private static object EditionParameters(string source, long revision, long previousRevision) => new
    {
        source, revision, previousRevision, AssemblyUrl = AssembleeConnector.ExportUrl, ArchiveUrl = AssembleeConnector.ArchiveUrl,
        SenateUrl = SenatConnector.ExportUrl
    };

    private const string FullRefresh = "SELECT knowledge.reconcile_declared_parliamentary_employment(NULL::text[])";

    private const string UnavailableHatvpProofs = """
        SELECT knowledge.reconcile_declared_parliamentary_employment(ARRAY(
            SELECT DISTINCT read_model.parliamentary_employer_name(employer.display_name, true)
            FROM read_model.projected_declared_parliamentary_employment AS employment
            JOIN ingestion.organization_observation AS employer
                ON employer.observation_id = employment.employer_organization_observation_id
            WHERE EXISTS (
                SELECT FROM unnest(ARRAY[employment.observation_id, employment.person_observation_id,
                    employment.declaration_observation_id, employment.employer_organization_observation_id]) AS proof(id)
                WHERE NOT EXISTS (SELECT FROM ingestion.public_observation_by_id(proof.id))
            )
        ));
        """;

    private const string ParliamentaryEditions = """
        WITH feeds(source, url, chamber) AS (
            VALUES ('assemblee', @AssemblyUrl, 'assemblee'), ('assemblee-archives', @ArchiveUrl, 'assemblee'),
                   ('senat', @SenateUrl, 'senat')
        ), published_editions AS MATERIALIZED (
            SELECT batch.id, batch.source, document.url = feed.url AS exact_edition
            FROM feeds AS feed
            JOIN knowledge.source_projection AS published ON published.source = feed.source
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (published.source, published.revision)
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE batch.publication_scope = '' AND feed.chamber = CASE WHEN @source = 'senat' THEN 'senat' ELSE 'assemblee' END
        )
        """;

    private const string PublicationNames = """
        , changed_actors AS MATERIALIZED (
            SELECT actor.source_entity_id, actor.display_name, document.url = feed.url AS exact_edition
            FROM feeds AS feed
            JOIN ingestion.batch AS batch ON batch.source = feed.source
            JOIN ingestion.document AS document ON document.id = batch.document_id
            JOIN knowledge.identity_observation AS actor ON actor.batch_id = batch.id AND actor.kind = 'person'
            WHERE batch.source = @source AND batch.revision IN (@previousRevision, @revision) AND batch.publication_scope = ''
        ), affected_names AS (
            SELECT display_name FROM changed_actors WHERE exact_edition
            UNION ALL
            -- The same PA key can anchor an archived actor whose spelling differs in the other edition.
            SELECT paired.display_name
            FROM published_editions AS edition
            JOIN knowledge.identity_observation AS paired ON paired.batch_id = edition.id AND paired.kind = 'person'
            JOIN changed_actors AS changed ON changed.source_entity_id = paired.source_entity_id
            WHERE @source <> 'senat' AND edition.source <> @source AND edition.exact_edition
              AND changed.source_entity_id ~ '^assemblee:person:PA[0-9]+$'
        )
        SELECT knowledge.reconcile_declared_parliamentary_employment(ARRAY(
            SELECT DISTINCT read_model.parliamentary_employer_name(display_name, false) FROM affected_names
        ));
        """;

    private const string WithdrawalNames = """
        , whole_chamber AS MATERIALIZED (
            -- Document, carry-forward and group withdrawals can remove several proofs at once.
            SELECT @scope = 'document' OR EXISTS (
                SELECT FROM ingestion.batch AS batch
                JOIN ingestion.observation AS target ON target.batch_id = batch.id AND target.external_id = @key
                WHERE @scope = 'observation' AND batch.source = @source AND (
                    EXISTS (SELECT FROM ingestion.observation_withdrawal_key AS alias
                        WHERE alias.observation_id = target.id AND alias.carry_forward)
                    OR EXISTS (SELECT FROM ingestion.observation_exclusion_group AS guarded
                        WHERE guarded.observation_id = target.id)
                )
            ) AS needed
        ), withdrawn_proofs AS MATERIALIZED (
            SELECT proof.id, proof.kind
            FROM published_editions AS edition
            JOIN ingestion.observation AS proof ON proof.batch_id = edition.id
            WHERE edition.source = @source AND @scope = 'observation' AND NOT (SELECT needed FROM whole_chamber)
              AND proof.kind IN ('person', 'position', 'organization') AND (
                  @key IN (proof.external_id, proof.source_record_id)
                  OR EXISTS (SELECT FROM ingestion.observation_withdrawal_key AS alias
                      WHERE alias.observation_id = proof.id AND alias.scope = @scope AND alias.external_id = @key)
              )
        ), affected_actors AS (
            SELECT person.batch_id, person.source_entity_id
            FROM withdrawn_proofs AS proof
            JOIN ingestion.person_observation AS person ON person.observation_id = proof.id
            WHERE proof.kind = 'person'
            UNION
            SELECT mandate.batch_id, mandate.person_key
            FROM withdrawn_proofs AS proof
            JOIN ingestion.position_observation AS mandate ON mandate.observation_id = proof.id
            WHERE proof.kind = 'position' AND mandate.position_kind = 'parliamentary_mandate'
            UNION
            SELECT mandate.batch_id, mandate.person_key
            FROM withdrawn_proofs AS proof
            JOIN ingestion.organization_observation AS body ON body.observation_id = proof.id
            JOIN ingestion.position_observation AS mandate ON (mandate.batch_id, mandate.organization_key) = (body.batch_id, body.source_entity_id)
            WHERE proof.kind = 'organization' AND mandate.position_kind = 'parliamentary_mandate'
            UNION
            -- The short Assembly mandate key suppresses either edition, including one where it is not stored as an alias.
            SELECT mandate.batch_id, mandate.person_key
            FROM published_editions AS edition
            JOIN ingestion.position_observation AS mandate ON mandate.batch_id = edition.id
            JOIN ingestion.observation AS proof ON proof.id = mandate.observation_id
            WHERE @source <> 'senat' AND @scope = 'observation' AND NOT (SELECT needed FROM whole_chamber)
              AND @key ~ '^assemblee:position:PM[0-9]+:PO[0-9]+$' AND mandate.position_kind = 'parliamentary_mandate'
              AND @key = 'assemblee:position:' || proof.source_record_id || ':' || split_part(mandate.organization_key, ':', 3)
        )
        SELECT knowledge.reconcile_declared_parliamentary_employment(ARRAY(
            SELECT DISTINCT read_model.parliamentary_employer_name(actor.display_name, false)
            FROM published_editions AS edition
            JOIN knowledge.identity_observation AS actor ON actor.batch_id = edition.id AND actor.kind = 'person'
            WHERE edition.exact_edition AND ((SELECT needed FROM whole_chamber)
                OR @key IN (actor.source_entity_id, split_part(actor.source_entity_id, ':', 3), 'canonical:person:' || actor.source_entity_id)
                OR EXISTS (
                    SELECT FROM affected_actors AS affected
                    WHERE affected.source_entity_id = actor.source_entity_id
                      AND (affected.batch_id = edition.id OR affected.source_entity_id ~ '^assemblee:person:PA[0-9]+$')
                )
            )
        ));
        """;
}
