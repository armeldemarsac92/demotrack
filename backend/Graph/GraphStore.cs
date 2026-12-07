using System.Diagnostics;
using Neo4j.Driver;

namespace Demotrack.Graph;

internal sealed partial class GraphStore(IDriver driver)
{
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        string[] constraints =
        [
            "CREATE CONSTRAINT organization_id IF NOT EXISTS FOR (n:Organization) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT person_id IF NOT EXISTS FOR (n:Person) REQUIRE n.id IS UNIQUE",
            "CREATE INDEX person_identity_candidate_key IF NOT EXISTS FOR (n:Person) ON (n.identityCandidateKey)",
            "CREATE INDEX person_identity_candidate_due IF NOT EXISTS FOR (n:Person) ON (n.identityCandidateDueAt)",
            "CREATE CONSTRAINT unresolved_vote_id IF NOT EXISTS FOR (n:UnresolvedVote) REQUIRE n.id IS UNIQUE",
            "CREATE INDEX unresolved_vote_person IF NOT EXISTS FOR (n:UnresolvedVote) ON (n.personId)",
            "CREATE CONSTRAINT position_id IF NOT EXISTS FOR (n:Position) REQUIRE n.id IS UNIQUE",
            "CREATE INDEX position_legacy_id IF NOT EXISTS FOR (n:Position) ON (n.legacyId)",
            "CREATE INDEX position_previous_id IF NOT EXISTS FOR (n:Position) ON (n.previousId)",
            "CREATE CONSTRAINT document_id IF NOT EXISTS FOR (n:SourceDocument) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT organization_record_id IF NOT EXISTS FOR (n:OrganizationRecord) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT import_id IF NOT EXISTS FOR (n:ImportRun) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT source_id IF NOT EXISTS FOR (n:SourceState) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT withdrawal_id IF NOT EXISTS FOR (n:Withdrawal) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT legal_text_id IF NOT EXISTS FOR (n:LegalText) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT decision_id IF NOT EXISTS FOR (n:Decision) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT declaration_id IF NOT EXISTS FOR (n:Declaration) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT parliamentary_vote_id IF NOT EXISTS FOR (n:ParliamentaryVote) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT parliamentary_collaboration_id IF NOT EXISTS FOR (n:ParliamentaryCollaboration) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT parliamentary_collaboration_guard_id IF NOT EXISTS FOR (n:ParliamentaryCollaborationGuard) REQUIRE n.id IS UNIQUE",
            "CREATE INDEX parliamentary_collaboration_withdrawal IF NOT EXISTS FOR (n:ParliamentaryCollaboration) ON (n.withdrawalId)",
            "CREATE CONSTRAINT public_contract_id IF NOT EXISTS FOR (n:PublicContract) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT public_contract_version_id IF NOT EXISTS FOR (n:PublicContractVersion) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT public_contract_modification_id IF NOT EXISTS FOR (n:PublicContractModification) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT decp_month_filename IF NOT EXISTS FOR (n:DecpMonth) REQUIRE n.filename IS UNIQUE",
            "CREATE CONSTRAINT lobbying_exercise_id IF NOT EXISTS FOR (n:LobbyingExercise) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT lobbying_activity_id IF NOT EXISTS FOR (n:LobbyingActivity) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT lobbying_action_id IF NOT EXISTS FOR (n:LobbyingAction) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT wikidata_candidate_id IF NOT EXISTS FOR (n:WikidataCandidate) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT ethics_opinion_id IF NOT EXISTS FOR (n:EthicsOpinion) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT recusal_id IF NOT EXISTS FOR (n:Recusal) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT identity_candidate_group IF NOT EXISTS FOR (n:IdentityCandidateGroup) REQUIRE n.searchName IS UNIQUE",
            "CREATE CONSTRAINT hatvp_parliament_reference_id IF NOT EXISTS FOR (n:HatvpParliamentReference) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT internal_evidence_collection_id IF NOT EXISTS FOR (n:InternalEvidenceCollection) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT cada_assertion_id IF NOT EXISTS FOR (n:CadaAssertion) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT amendment_id IF NOT EXISTS FOR (n:Amendment) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT inpi_record_id IF NOT EXISTS FOR (n:InpiReviewedRecord) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT legal_identity_siren IF NOT EXISTS FOR (n:LegalIdentityState) REQUIRE n.siren IS UNIQUE",
            "CREATE CONSTRAINT sync_check_source IF NOT EXISTS FOR (n:SyncCheck) REQUIRE n.source IS UNIQUE",
            "CREATE CONSTRAINT domain_event_id IF NOT EXISTS FOR (n:DomainEvent) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT domain_event_key IF NOT EXISTS FOR (n:DomainEvent) REQUIRE n.idempotencyKey IS UNIQUE",
            "CREATE CONSTRAINT outbox_message_id IF NOT EXISTS FOR (n:OutboxMessage) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT processed_message_id IF NOT EXISTS FOR (n:ProcessedMessage) REQUIRE n.id IS UNIQUE",
            "CREATE INDEX outbox_ready IF NOT EXISTS FOR (n:OutboxMessage) ON (n.status, n.availableAt)",
            "CREATE INDEX outbox_published IF NOT EXISTS FOR (n:OutboxMessage) ON (n.status, n.publishedAt)",
            "CREATE CONSTRAINT source_schedule_id IF NOT EXISTS FOR (n:SourceSchedule) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT identity_link_id IF NOT EXISTS FOR (n:IdentityLink) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT canonical_identity_review_id IF NOT EXISTS FOR (n:CanonicalIdentityReview) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT canonical_person_id IF NOT EXISTS FOR (n:CanonicalPerson) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT employer_candidate_search_id IF NOT EXISTS FOR (n:EmployerCandidateSearch) REQUIRE n.id IS UNIQUE",
            "CREATE CONSTRAINT graph_quality_id IF NOT EXISTS FOR (n:GraphQuality) REQUIRE n.id IS UNIQUE",
            "CREATE INDEX organization_snapshot IF NOT EXISTS FOR (n:OrganizationRecord) ON (n.documentId)",
            "CREATE INDEX organization_siren IF NOT EXISTS FOR (n:OrganizationRecord) ON (n.siren)",
            "CREATE INDEX declaration_provider_key IF NOT EXISTS FOR (n:Declaration) ON (n.externalId, n.version)",
            "CREATE INDEX hatvp_reference_declaration IF NOT EXISTS FOR (n:HatvpParliamentReference) ON (n.externalId, n.version)",
            "CREATE INDEX hatvp_reference_actor IF NOT EXISTS FOR (n:HatvpParliamentReference) ON (n.actorId)",
            "CREATE INDEX hatvp_reference_xml IF NOT EXISTS FOR (n:HatvpParliamentReference) ON (n.xmlDocumentId)",
            "CREATE INDEX decp_siren IF NOT EXISTS FOR (n:Organization) ON (n.decpSiren)",
            "CREATE INDEX position_sector IF NOT EXISTS FOR (n:Position) ON (n.sector)",
            "CREATE INDEX import_source IF NOT EXISTS FOR (n:ImportRun) ON (n.source)"
        ];
        foreach (var constraint in constraints)
        {
            try
            {
                await ExecuteAsync(constraint, null, write: true, cancellationToken);
            }
            catch (ClientException exception) when (exception.Code == "Neo.ClientError.Schema.EquivalentSchemaRuleAlreadyExists")
            {
                // A concurrent API or worker may have finished the same IF NOT EXISTS statement.
                await ExecuteAsync(constraint, null, write: true, cancellationToken);
            }
        }
    }

    private async Task<List<IRecord>> ExecuteAsync(
        string cypher, object? parameters, bool write, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var result = await ExecuteInTransactionAsync(async transaction =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cursor = await transaction.RunAsync(cypher, parameters ?? new { });
            var rows = await cursor.ToListAsync(cancellationToken);
            var summary = await cursor.ConsumeAsync();
            return (Rows: rows, summary.Counters);
        }, result =>
        {
            if (write)
            {
                RecordChange("nodes_created", result.Counters.NodesCreated);
                RecordChange("relationships_created", result.Counters.RelationshipsCreated);
                RecordChange("properties_set", result.Counters.PropertiesSet);
                RecordChange("nodes_deleted", result.Counters.NodesDeleted);
            }
            return result.Rows.Count;
        }, write, cancellationToken, timeout);
        return result.Rows;
    }

    private async Task<T> ExecuteInTransactionAsync<T>(
        Func<IAsyncQueryRunner, Task<T>> run, Func<T, int> recordResult, bool write, CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = write ? "write" : "read";
        using var activity = Telemetry.Activities.StartActivity(write ? "graph.write_batch" : "graph.query");
        activity?.SetTag("graph.operation", operation);
        var started = Stopwatch.GetTimestamp();
        await using var session = driver.AsyncSession(options => options.WithDatabase("neo4j"));
        try
        {
            Action<TransactionConfigBuilder>? configure = timeout.HasValue ? options => options.WithTimeout(timeout) : null;
            var result = write
                ? await session.ExecuteWriteAsync(run, configure)
                : await session.ExecuteReadAsync(run, configure);
            var resultCount = recordResult(result);
            activity?.SetTag("graph.result.count", resultCount);
            return result;
        }
        catch (Exception exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            throw;
        }
        finally
        {
            Telemetry.GraphDuration.Record(
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, new KeyValuePair<string, object?>("operation", operation));
        }
    }

    private static void RecordChange(string kind, int count)
    {
        if (count > 0) Telemetry.GraphChanges.Add(count, new KeyValuePair<string, object?>("operation", kind));
    }

    public async Task CheckAsync(CancellationToken cancellationToken) =>
        await ExecuteAsync("RETURN 1", null, write: false, cancellationToken);
}
