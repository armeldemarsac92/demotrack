using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record BiographyAnalysisMember(string RequestKey, long InputDocumentId, long Generation,
    Guid AttemptId, string ResponseJson);

internal sealed partial class SnapshotStore
{
    public Task<SnapshotResult> AcceptEmployerAffiliationAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        byte[] documentaryInput, CancellationToken token)
    {
        if (snapshot.Source != EmployerAffiliationConnector.Source || snapshot.Source != claim.Kind ||
            snapshot.PublicationScope != claim.RequestKey)
            throw new ArgumentException("Le document ne correspond pas à la demande d’enrichissement.", nameof(snapshot));

        return AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken),
            token, claim, documentaryInput: documentaryInput);
    }

    public Task<SnapshotResult> AcceptGroupeSosSearchResultAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentarySearchInput? documentaryInput, bool matchesLead, CancellationToken token)
    {
        if (snapshot.Source != GroupeSosNewsConnector.Source || claim.Kind != snapshot.Source ||
            !snapshot.TrackDocumentCorrections || snapshot.PublicationScope != snapshot.Document.ExternalId)
            throw new ArgumentException("L’actualité ne correspond pas à la vérification d’affiliation du Groupe SOS.", nameof(snapshot));

        return AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken),
            token, claim, requireGroupeSosCorrection: !matchesLead,
            documentaryInput: matchesLead ? documentaryInput?.Fingerprint : null,
            documentaryPremiseObservationIds: matchesLead ? documentaryInput?.PremiseObservationIds : null);
    }

    private static Task<bool> IsGroupeSosCorrectionAsync(ObservationSnapshot snapshot, string publicationScope,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
        connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM ingestion.source_scope AS current
                JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                    = (current.source, current.scope, current.revision)
                JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE current.source = @Source AND current.scope = @PublicationScope
                  AND document.url = @Url AND document.sha256 <> @Sha256
            )
            """, new { snapshot.Source, PublicationScope = publicationScope, snapshot.Document.Url, snapshot.Document.Sha256 },
            transaction, cancellationToken: token));

    public Task<SnapshotResult> AcceptEvidenceAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        long catalogueObservationId, DateOnly opinionOn, CancellationToken token)
    {
        if (snapshot.Source != claim.Kind || snapshot.PublicationScope != claim.RequestKey)
            throw new ArgumentException("Le document ne correspond pas à la demande d’enrichissement.", nameof(snapshot));

        return AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken),
            token, claim, supportingEvidence: CatalogueEvidence(catalogueObservationId, claim.RequestKey, opinionOn, snapshot.Document.Url));
    }

    public Task<SnapshotResult> AcceptAnalysisProposalAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string responseJson, CancellationToken token)
    {
        if (snapshot.Source != HatvpMobilityOpinionObservations.Source || snapshot.Source != claim.Kind ||
            snapshot.PublicationScope != MobilityDocumentReading.ProposalScope(claim.RequestKey, attemptId) ||
            snapshot.Document.Url != input.ReferenceUrl || snapshot.Document.Sha256 != input.DocumentSha256 ||
            snapshot.Observations.Any(observation => observation.Evidence.IsPublic))
            throw new ArgumentException("Le lot de propositions doit être restreint et rattaché à sa réponse.", nameof(snapshot));

        return AcceptAnalysisAsync(snapshot, claim, input, attemptId, responseJson, token, publishes: false);
    }

    public Task<SnapshotResult> AcceptAnalysisPublicationAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string responseJson, CancellationToken token,
        SenateAnalysisCapture? capture = null, AssembleeHearingRetirement[]? assemblyRetirements = null,
        IReadOnlySet<string>? duplicateAssemblyPositionKeys = null)
    {
        var sourceMatches = claim.Kind switch
        {
            HatvpMobilityOpinionObservations.Source => input.CatalogueObservationId.HasValue &&
                snapshot.Document.ExternalId == $"{claim.Kind}:{claim.RequestKey}",
            SenatHearingObservations.Source or AssembleeHearingConnector.Source => input.InputDocumentId == claim.InputRevision &&
                snapshot.Document.ExternalId == claim.RequestKey && input.DocumentAliases is { } aliases &&
                snapshot.DocumentWithdrawalAliases is { } expected && aliases.SequenceEqual(expected),
            _ => false
        };
        if (!sourceMatches || snapshot.Source != claim.Kind || snapshot.PublicationScope != claim.RequestKey ||
            snapshot.Document.Url != input.ReferenceUrl || snapshot.Document.Sha256 != input.DocumentSha256 ||
            snapshot.Document.Version != input.DocumentVersion ||
            (capture is not null && snapshot.Source != SenatHearingObservations.Source) ||
            ((assemblyRetirements is not null || duplicateAssemblyPositionKeys is not null) &&
                (snapshot.Source != AssembleeHearingConnector.Source ||
                input.ContractVersion != AssembleeHearingAnalysisEnrichment.Contract)))
            throw new ArgumentException("Le lot publié doit correspondre à la réponse et au document.", nameof(snapshot));

        if (!snapshot.Observations.Any(observation => observation is PositionObservation) &&
            !(snapshot.Observations.Count == 0 && assemblyRetirements is { Length: > 0 }))
            return Task.FromResult(new SnapshotResult(null, 0, "no-result", 0));

        return AcceptAnalysisAsync(snapshot, claim, input, attemptId, responseJson, token, publishes: true, capture,
            assemblyRetirements, duplicateAssemblyPositionKeys);
    }

    internal Task<SnapshotResult> AcceptHatvpDeclarationAnalysisAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string responseJson, CancellationToken token)
    {
        if (snapshot.Source != HatvpConnector.Source || snapshot.Source != claim.Kind || snapshot.PublicationScope is not null ||
            claim.RequestKey != HatvpDeclarationAnalysis.RequestKey || input.InputDocumentId != claim.InputRevision ||
            input.CatalogueObservationId is not null || input.ExpectedSourceRevision is null ||
            input.DocumentVersion != HatvpDeclarationAnalysis.Contract || input.ContractVersion != HatvpDeclarationAnalysis.Contract ||
            snapshot.Document.Url != input.ReferenceUrl || snapshot.Document.Sha256 != input.SourceEditionSha256 ||
            snapshot.Document.Version != HatvpObservations.ApprovedDocumentVersionPrefix + input.ReuseKey)
            throw new ArgumentException("L’export de déclarations HATVP doit correspondre à la réponse enregistrée.", nameof(snapshot));

        return AcceptAnalysisAsync(snapshot, claim, input, attemptId, responseJson, token, publishes: true);
    }

    internal Task<SnapshotResult> AcceptEcologieWithdrawalAsync(ObservationDocument document, int received, string[] gone,
        CollectionLease? lease, CancellationToken token)
    {
        if (received == 0 || gone.Length != received)
            throw new InvalidDataException("La capture ne prouve pas le retrait de toutes les notices de l’index.");

        var snapshot = new ObservationSnapshot(EcologieBiographyConnector.Source, document, [], received, 0,
            new Dictionary<string, int>());
        return AcceptAsync(snapshot, (_, _, _, _, _) => Task.FromResult(0), token, collectionLease: lease,
            ecologieWithdrawals: gone);
    }

    internal Task<SnapshotResult> AcceptBiographyAnalysisAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string responseJson, long collectionInputId,
        IReadOnlyList<BiographyAnalysisMember> members, string[] gone, CancellationToken token)
    {
        var bercy = snapshot.Source == BercyBiographyConnector.Source;
        var matchesCollection = snapshot.Source switch
        {
            EcologieBiographyConnector.Source => snapshot.Document.ExternalId == EcologieBiographyAnalysisEnrichment.CollectionKey &&
                snapshot.Document.Version == EcologieBiographyAnalysisEnrichment.CollectionVersion &&
                snapshot.Document.Url == EcologieBiographyConnector.Index.AbsoluteUri &&
                input.DocumentVersion == EcologieNoticeVersion && input.ContractVersion == EcologieBiographyReading.Contract,
            BercyBiographyConnector.Source => snapshot.Document.ExternalId == BercyBiographyAnalysisEnrichment.CollectionKey &&
                snapshot.Document.Version == BercyBiographyAnalysisEnrichment.CollectionVersion &&
                snapshot.Document.Url == BercyBiographyConnector.Index.AbsoluteUri &&
                input.DocumentVersion == BercyBiographyReading.Contract && input.ContractVersion == BercyBiographyReading.Contract &&
                gone.Length == 0,
            _ => false
        };
        if (!matchesCollection || snapshot.Source != claim.Kind || snapshot.PublicationScope is not null ||
            input.InputDocumentId != claim.InputRevision || input.CatalogueObservationId is not null ||
            input.ExpectedSourceRevision is null)
            throw new ArgumentException("La collection ne correspond pas à la capture des notices biographiques.", nameof(snapshot));
        var allowsPersonOnly = gone.Length > 0 && snapshot.Observations.Any(observation => observation is PersonObservation);
        if (!allowsPersonOnly && !snapshot.Observations.Any(observation => observation is PositionObservation))
            return Task.FromResult(new SnapshotResult(null, 0, "no-result", 0));

        var responses = members.ToArray();
        if (responses.Select(member => member.RequestKey).Distinct(StringComparer.Ordinal).Count() != responses.Length ||
            !responses.Contains(new BiographyAnalysisMember(claim.RequestKey, claim.InputRevision,
                claim.DocumentaryGeneration, attemptId, responseJson)))
            throw new ArgumentException("Les réponses doivent correspondre à des notices distinctes, dont la notice réclamée.", nameof(members));

        var capturedNoticeIds = bercy ? responses.Select(member => member.InputDocumentId).ToArray() : null;
        return AcceptAsync(snapshot, async (connection, transaction, id, previous, cancellationToken) =>
        {
            var count = await WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken);
            var prior = previous.FirstOrDefault()?.BatchId;
            if ((prior is not null || bercy) &&
                !await PreservesBiographyProofsAsync(connection, transaction, prior, id, gone, cancellationToken, capturedNoticeIds))
                throw new InvalidDataException("La lecture des notices a modifié une preuve publique qualifiée.");
            return count;
        }, token, claim, analysis: new AnalysisBinding(attemptId, claim, input, responseJson, publishes: true,
            new BiographyCollectionAdmission(snapshot.Document, collectionInputId, responses, allowsPersonOnly)));
    }

    private const string EcologieNoticeVersion = "ecologie-biography-notice-v1";

    private sealed record BiographyCollectionAdmission(ObservationDocument Document, long InputId, BiographyAnalysisMember[] Members,
        bool AllowsPersonOnly);

    private static Task<bool> PreservesBiographyProofsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid? previous, Guid? next, string[] gone, CancellationToken token, long[]? capturedNoticeIds = null) =>
        connection.QuerySingleAsync<bool>(new CommandDefinition("""
            WITH captured_notices AS MATERIALIZED (
                SELECT source, analysis_input #>> '{Selected,Notice,Document,ExternalId}' AS external_id, url,
                    analysis_input #>> '{Selected,Notice,Document,Sha256}' AS sha256
                FROM ingestion.document WHERE id = ANY (@capturedNoticeIds::bigint[])
            )
            SELECT NOT EXISTS (
                SELECT FROM ingestion.public_observation AS proof
                LEFT JOIN ingestion.person_observation AS former_person ON former_person.observation_id = proof.id
                LEFT JOIN ingestion.position_observation AS former_role ON former_role.observation_id = proof.id
                LEFT JOIN ingestion.organization_observation AS former_org ON former_org.observation_id = proof.id
                WHERE proof.batch_id = @previous AND proof.kind IN ('person', 'organization', 'position')
                  AND NOT EXISTS (
                      SELECT FROM ingestion.observation_document AS linked
                      JOIN ingestion.document AS notice ON notice.id = linked.document_id
                      WHERE linked.observation_id = proof.id AND notice.url = ANY (@gone)
                  )
                  AND (proof.kind <> 'organization' OR read_model.biography_organization_proof(proof.id) IS NOT NULL)
                  -- A changed Bercy RSS item authorizes a correction under the same publication ID.
                  AND (@capturedNoticeIds::bigint[] IS NULL OR NOT EXISTS (
                      SELECT FROM ingestion.observation_document AS linked
                      JOIN ingestion.document AS notice ON notice.id = linked.document_id
                      JOIN captured_notices AS captured USING (source, external_id)
                      WHERE linked.observation_id = proof.id AND notice.sha256 <> captured.sha256
                  ))
                  AND NOT EXISTS (
                      SELECT FROM ingestion.observation AS accepted
                      LEFT JOIN ingestion.person_observation AS person ON person.observation_id = accepted.id
                      LEFT JOIN ingestion.position_observation AS role ON role.observation_id = accepted.id
                      LEFT JOIN ingestion.organization_observation AS org ON org.observation_id = accepted.id
                      WHERE accepted.batch_id = @next AND accepted.visibility = 'public'
                        AND (accepted.kind, accepted.external_id, accepted.locator) = (proof.kind, proof.external_id, proof.locator)
                        AND (person.source_entity_id, person.given_name, person.family_name) IS NOT DISTINCT FROM
                            (former_person.source_entity_id, former_person.given_name, former_person.family_name)
                        AND (role.person_key, role.organization_key, role.title, role.position_kind,
                             role.effective_from_raw, role.effective_to_raw) IS NOT DISTINCT FROM
                            (former_role.person_key, former_role.organization_key, former_role.title, former_role.position_kind,
                             former_role.effective_from_raw, former_role.effective_to_raw)
                        AND (org.display_name, org.sector, org.original_type, org.acronym) IS NOT DISTINCT FROM
                            (former_org.display_name, former_org.sector, former_org.original_type, former_org.acronym)
                        AND (@capturedNoticeIds::bigint[] IS NULL OR (
                            (org.source_entity_id, org.organization_kind) IS NOT DISTINCT FROM
                                (former_org.source_entity_id, former_org.organization_kind)
                            AND (role.effective_from, role.effective_from_precision, role.effective_to, role.effective_to_precision)
                                IS NOT DISTINCT FROM (former_role.effective_from, former_role.effective_from_precision,
                                                      former_role.effective_to, former_role.effective_to_precision)
                            AND EXISTS (
                                SELECT FROM ingestion.observation_document AS earlier
                                JOIN ingestion.document AS old_notice ON old_notice.id = earlier.document_id
                                JOIN ingestion.observation_document AS later ON later.observation_id = accepted.id
                                JOIN ingestion.document AS new_notice ON new_notice.id = later.document_id
                                WHERE earlier.observation_id = proof.id AND
                                    (old_notice.source, old_notice.external_id, old_notice.url, old_notice.sha256) =
                                    (new_notice.source, new_notice.external_id, new_notice.url, new_notice.sha256)
                            )
                        ))
                  )
            ) AND (@capturedNoticeIds::bigint[] IS NULL OR NOT EXISTS (
                SELECT FROM ingestion.observation AS accepted
                WHERE accepted.batch_id = @next AND NOT EXISTS (
                    SELECT FROM ingestion.observation_document AS linked
                    JOIN ingestion.document AS notice ON notice.id = linked.document_id
                    JOIN captured_notices AS captured USING (source, external_id, url, sha256)
                    WHERE linked.observation_id = accepted.id
                )
            ))
            """, new { previous, next, gone, capturedNoticeIds }, transaction, cancellationToken: token));

    private Task<SnapshotResult> AcceptAnalysisAsync(ObservationSnapshot snapshot, EnrichmentClaim claim,
        DocumentAnalysisInput input, Guid attemptId, string responseJson, CancellationToken token, bool publishes,
        SenateAnalysisCapture? capture = null, AssembleeHearingRetirement[]? assemblyRetirements = null,
        IReadOnlySet<string>? duplicateAssemblyPositionKeys = null)
    {
        var binding = new AnalysisBinding(attemptId, claim, input, responseJson, publishes,
            assemblyRetirements: assemblyRetirements, duplicateAssemblyPositionKeys: duplicateAssemblyPositionKeys);
        return AcceptAsync(snapshot, async (connection, transaction, id, previous, cancellationToken) =>
        {
            var count = await WriteObservationsAsync(binding.WithAssemblySplitAliases(snapshot), connection, transaction, id,
                previous, cancellationToken);
            if (IsHearingCutover(snapshot, input))
                await PreserveHearingIdentityLocatorsAsync(connection, transaction, snapshot, id, assemblyRetirements, cancellationToken);
            if (assemblyRetirements is { Length: > 0 })
                await RecordAssemblyRetirementsAsync(connection, transaction, snapshot, assemblyRetirements, cancellationToken);
            return count;
        }, token, claim,
            supportingEvidence: input.CatalogueObservationId is { } catalogueObservationId
                ? CatalogueEvidence(catalogueObservationId, claim.RequestKey, input.OpinionOn, snapshot.Document.Url) : null,
            senateHearing: capture is not null ? new(capture.Mode, capture.Selector, capture.ExecutionOrigin)
                : snapshot.Source == SenatHearingObservations.Source && input.InputDocumentId.HasValue
                    ? new("manual", new Uri(input.ReferenceUrl).AbsolutePath) : null,
            analysis: binding);
    }

    private static bool IsHearingCutover(ObservationSnapshot snapshot, DocumentAnalysisInput input) =>
        (snapshot.Source, input.ContractVersion) is
            (SenatHearingObservations.Source, SenateHearingAnalysisEnrichment.VerbatimOrganizationContract) or
            (AssembleeHearingConnector.Source, AssembleeHearingAnalysisEnrichment.Contract);

    private static string AssemblyRetirementPrefix(string sha256) => $"assembly-hearing-retirement:{sha256}:";
    private static string AssemblySplitPrefix(string sha256) => $"assembly-hearing-split:{sha256}:";

    private sealed record AssemblySplitSuccessor(string PreviousKey, string SuccessorKey, string Locator);

    private static IEnumerable<AssemblySplitSuccessor> AssemblySplitSuccessors(AssembleeHearingRetirement[] retirements) =>
        retirements.SelectMany(retirement => (retirement.Successors ?? []).Select(successor =>
            new AssemblySplitSuccessor(retirement.PreviousKey, successor, retirement.Locator)));

    private static AssembleeHearingCorrection[] AssemblyCorrections(ObservationSnapshot snapshot) =>
        snapshot.Source == AssembleeHearingConnector.Source
            ? snapshot.Observations.OfType<PositionObservation>()
                .SelectMany(position => (position.Evidence.WithdrawalKeys ?? [])
                    .Where(alias => alias is { Scope: "observation", CarryForward: true })
                    .Select(alias => new AssembleeHearingCorrection(position.Evidence.ExternalId, alias.Key,
                        AssembleeHearingObservations.PrimaryLocator(position.Evidence.Locator)))).ToArray()
            : [];

    private static Task<bool> MatchesAssemblyReviewHistoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, AssembleeHearingCorrection[] corrections, AssembleeHearingRetirement[] retirements,
        CancellationToken token)
    {
        // A withdrawn observation can still establish the key and locator of the original line.
        var splits = AssemblySplitSuccessors(retirements).ToArray();
        return connection.QuerySingleAsync<bool>(new CommandDefinition("""
            WITH report_batches AS MATERIALIZED (
                SELECT batch.id, document.sha256
                FROM ingestion.document AS document
                JOIN ingestion.batch AS batch ON (batch.source, batch.document_id) = (document.source, document.id)
                WHERE (document.source, document.external_id, batch.publication_scope) = (@Source, @Report, @Report)
            )
            SELECT NOT EXISTS (
                SELECT FROM unnest(@PreviousKeys, @CorrectedKeys, @Locators) AS review(previous_key, corrected_key, locator)
                WHERE NOT EXISTS (
                    SELECT FROM report_batches AS batch
                    JOIN ingestion.observation AS observed ON (observed.batch_id, observed.external_id) = (batch.id, review.previous_key)
                    JOIN ingestion.position_observation AS position ON position.observation_id = observed.id
                    WHERE batch.sha256 = @Sha256 AND observed.source_record_id = @Report AND observed.visibility = 'public'
                      AND split_part(split_part(observed.locator, ' / organisme ', 1), ' / note ', 1) = review.locator
                ) OR EXISTS (
                    SELECT FROM report_batches AS batch
                    JOIN ingestion.observation AS observed ON observed.batch_id = batch.id
                    LEFT JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observed.id
                        AND alias.scope = 'observation' AND alias.carry_forward
                    WHERE observed.source_record_id = @Report AND observed.kind = 'position'
                      AND (observed.external_id = review.corrected_key
                           OR (observed.external_id = review.previous_key AND alias.external_id IS NOT NULL
                               AND alias.external_id IS DISTINCT FROM review.corrected_key)
                           OR (observed.external_id <> review.previous_key
                               AND alias.external_id IN (review.previous_key, review.corrected_key)))
                )
            ) AND NOT EXISTS (
                SELECT FROM unnest(@SplitParents::text[], @SplitSuccessors::text[], @SplitLocators::text[])
                    AS split(previous_key, successor_key, locator)
                JOIN report_batches AS batch ON batch.sha256 = @Sha256
                JOIN ingestion.observation AS observed ON observed.batch_id = batch.id
                WHERE observed.source_record_id = @Report AND observed.kind = 'position'
                  AND (
                      (observed.external_id = split.successor_key AND (
                          split_part(split_part(observed.locator, ' / organisme ', 1), ' / note ', 1) <> split.locator
                          OR NOT EXISTS (
                              SELECT FROM ingestion.observation_withdrawal_key AS alias
                              WHERE (alias.observation_id, alias.scope, alias.external_id) = (observed.id, 'observation', split.previous_key)
                                AND NOT alias.carry_forward
                          )
                      )) OR EXISTS (
                          SELECT FROM ingestion.observation_withdrawal_key AS alias
                          WHERE (alias.observation_id, alias.scope, alias.external_id) = (observed.id, 'observation', split.successor_key)
                            AND alias.carry_forward
                      )
                  )
            )
            """, new
        {
            snapshot.Source,
            Report = snapshot.PublicationScope,
            snapshot.Document.Sha256,
            PreviousKeys = corrections.Select(correction => correction.PreviousKey)
                .Concat(retirements.Select(retirement => retirement.PreviousKey)).ToArray(),
            CorrectedKeys = corrections.Select(correction => (string?)correction.CorrectedKey)
                .Concat(retirements.Select(_ => (string?)null)).ToArray(),
            Locators = corrections.Select(correction => correction.Locator).Concat(retirements.Select(retirement => retirement.Locator)).ToArray(),
            SplitParents = splits.Select(split => split.PreviousKey).ToArray(),
            SplitSuccessors = splits.Select(split => split.SuccessorKey).ToArray(),
            SplitLocators = splits.Select(split => split.Locator).ToArray()
        }, transaction, cancellationToken: token));
    }

    private static async Task<AssemblySplitSuccessor[]> ReadAssemblySplitHistoryAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, ObservationSnapshot snapshot, CancellationToken token) =>
        (await connection.QueryAsync<AssemblySplitSuccessor>(new CommandDefinition("""
            SELECT DISTINCT observed.external_id AS "PreviousKey", substr(alias.external_id, length(@prefix) + 1) AS "SuccessorKey",
                split_part(split_part(observed.locator, ' / organisme ', 1), ' / note ', 1) AS "Locator"
            FROM ingestion.document AS document
            JOIN ingestion.batch AS batch ON (batch.source, batch.document_id) = (document.source, document.id)
            JOIN ingestion.observation AS observed ON observed.batch_id = batch.id
            JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observed.id
            WHERE (document.source, document.external_id, batch.publication_scope) = (@Source, @Report, @Report)
              AND document.sha256 = @Sha256 AND observed.source_record_id = @Report AND observed.kind = 'position'
              AND alias.scope = 'observation' AND NOT alias.carry_forward AND starts_with(alias.external_id, @prefix)
            """, new
        {
            snapshot.Source,
            Report = snapshot.PublicationScope,
            snapshot.Document.Sha256,
            prefix = AssemblySplitPrefix(snapshot.Document.Sha256)
        }, transaction, cancellationToken: token))).ToArray();

    private static Task RecordAssemblyRetirementsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, AssembleeHearingRetirement[] retirements, CancellationToken token)
    {
        var retirementPrefix = AssemblyRetirementPrefix(snapshot.Document.Sha256);
        var splitPrefix = AssemblySplitPrefix(snapshot.Document.Sha256);
        // The parent records the reviewed split even if a successor was already withdrawn before staging.
        var markers = retirements.Select(retirement => (retirement.PreviousKey, retirement.Locator, Alias: retirementPrefix + retirement.PreviousKey))
            .Concat(AssemblySplitSuccessors(retirements).Select(split => (split.PreviousKey, split.Locator, Alias: splitPrefix + split.SuccessorKey)))
            .ToArray();
        return connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id, carry_forward)
            SELECT observed.id, 'observation', marker.alias, false
            FROM ingestion.document AS document
            JOIN ingestion.batch AS batch ON (batch.source, batch.document_id) = (document.source, document.id)
            JOIN ingestion.observation AS observed ON observed.batch_id = batch.id
            JOIN unnest(@markerKeys::text[], @markerLocators::text[], @markerAliases::text[]) AS marker(key, locator, alias)
                ON marker.key = observed.external_id
            WHERE (document.source, document.external_id, batch.publication_scope) = (@Source, @Report, @Report)
              AND document.sha256 = @Sha256 AND observed.source_record_id = @Report AND observed.kind = 'position'
              AND split_part(split_part(observed.locator, ' / organisme ', 1), ' / note ', 1) = marker.locator
            ON CONFLICT DO NOTHING;

            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT @Source, 'observation', @prefix || retired.key FROM unnest(@keys) AS retired(key)
            ON CONFLICT DO NOTHING;
            """, new
        {
            snapshot.Source,
            Report = snapshot.PublicationScope,
            snapshot.Document.Sha256,
            prefix = retirementPrefix,
            keys = retirements.Select(retirement => retirement.PreviousKey).ToArray(),
            markerKeys = markers.Select(marker => marker.PreviousKey).ToArray(),
            markerLocators = markers.Select(marker => marker.Locator).ToArray(),
            markerAliases = markers.Select(marker => marker.Alias).ToArray()
        }, transaction, cancellationToken: token));
    }

    private static Task PreserveHearingIdentityLocatorsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, Guid batchId, AssembleeHearingRetirement[]? retirements, CancellationToken token)
    {
        var reviewedKeys = AssemblyCorrections(snapshot).Select(correction => correction.PreviousKey)
            .Concat((retirements ?? []).Select(retirement => retirement.PreviousKey)).ToArray();
        return connection.ExecuteAsync(new CommandDefinition("""
            WITH reassigned AS MATERIALIZED (
                SELECT split_part(split_part(former.locator, ' / organisme ', 1), ' / note ', 1) AS locator,
                    former_role.person_key, former_role.organization_key,
                    corrected_role.person_key AS corrected_person, corrected_role.organization_key AS corrected_organization
                FROM ingestion.source_scope AS current
                JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                    = (current.source, current.scope, current.revision)
                JOIN ingestion.observation AS former ON former.batch_id = batch.id
                    AND former.external_id = ANY (@reviewedKeys)
                JOIN ingestion.position_observation AS former_role ON former_role.observation_id = former.id
                LEFT JOIN ingestion.observation AS corrected
                  ON (corrected.batch_id, corrected.external_id) = (@batchId, former.external_id)
                LEFT JOIN ingestion.position_observation AS corrected_role ON corrected_role.observation_id = corrected.id
                WHERE (current.source, current.scope) = (@Source, @PublicationScope)
            ), incoming_positions AS MATERIALIZED (
                SELECT role.person_key, role.organization_key,
                    split_part(split_part(proof.locator, ' / organisme ', 1), ' / note ', 1) AS locator
                FROM ingestion.position_observation AS role
                JOIN ingestion.observation AS proof ON proof.id = role.observation_id
                WHERE role.batch_id = @batchId AND cardinality(@reviewedKeys::text[]) > 0
            )
            UPDATE ingestion.observation AS next SET locator = proof.locator
            FROM ingestion.source_scope AS current
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                = (current.source, current.scope, current.revision)
            JOIN ingestion.document AS document ON document.id = batch.document_id
            JOIN ingestion.observation AS previous ON previous.batch_id = batch.id
            JOIN LATERAL ingestion.public_observation_by_id(previous.id) AS proof ON true
            WHERE (current.source, current.scope) = (@Source, @PublicationScope) AND document.sha256 = @Sha256
              AND next.batch_id = @batchId AND next.kind IN ('person', 'organization')
              AND (next.kind, next.external_id) = (proof.kind, proof.external_id) AND next.locator <> proof.locator
              AND NOT EXISTS (
                  SELECT FROM reassigned
                  WHERE reassigned.locator = split_part(split_part(proof.locator, ' / organisme ', 1), ' / note ', 1)
                    AND CASE proof.kind WHEN 'person' THEN
                        reassigned.person_key = proof.external_id AND reassigned.corrected_person IS DISTINCT FROM proof.external_id
                    ELSE
                        reassigned.organization_key = proof.external_id AND reassigned.corrected_organization IS DISTINCT FROM proof.external_id
                    END
                    AND NOT EXISTS (
                        SELECT FROM incoming_positions AS retained
                        WHERE retained.locator = reassigned.locator
                          AND (CASE proof.kind WHEN 'person' THEN retained.person_key ELSE retained.organization_key END)
                              = proof.external_id
                    )
              )
            """, new { snapshot.Source, snapshot.PublicationScope, snapshot.Document.Sha256, batchId, reviewedKeys },
            transaction, cancellationToken: token));
    }

    private static AdmissionEvidence CatalogueEvidence(long observationId, string requestKey, DateOnly opinionOn, string url) =>
        new(observationId, async (connection, transaction, token) =>
        {
            var current = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(EvidenceIsCurrent,
                new { ObservationId = observationId, RequestKey = requestKey, OpinionOn = opinionOn, Url = url },
                transaction, cancellationToken: token));
            return current ? null : "superseded";
        }, SourceLockedFirst: EthicsConnector.Source);

    private const string EvidenceIsCurrent = """
        SELECT EXISTS (
            SELECT FROM read_model.prevention_proof AS proof
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
            WHERE proof.id = @ObservationId AND proof.external_id = @RequestKey
              AND opinion.reference_url = @Url AND opinion.opinion_on = @OpinionOn
        )
        """;

    private sealed record AnalysisBindingState(bool Withdrawn, bool ResponseCurrent, Guid? BoundBatchId, long? BoundRevision,
        Guid? ReusableBatchId, long? ReusableRevision);

    private sealed record CurrentAnalysisPublication(Guid? BatchId, long? Revision, bool Reused,
        bool PreservesPublicEvidence, bool AdmissionBlocked, bool ReintroducesRetiredPosition);

    private sealed class AnalysisBinding(Guid attemptId, EnrichmentClaim claim, DocumentAnalysisInput input,
        string responseJson, bool publishes, BiographyCollectionAdmission? biography = null,
        AssembleeHearingRetirement[]? assemblyRetirements = null, IReadOnlySet<string>? duplicateAssemblyPositionKeys = null,
        bool publishesStagedProof = false)
    {
        private AssemblySplitSuccessor[] assemblySplitHistory = [];

        public bool Publishes { get; } = publishes;
        public bool PublishesObservations => Publishes && !publishesStagedProof;
        public long? ExpectedSourceRevision => input.ExpectedSourceRevision;
        public bool IsBiographyCollection => biography is not null;
        public bool AllowsPersonOnly => biography is { AllowsPersonOnly: true };
        public bool AllowsEmptyPublication => assemblyRetirements is { Length: > 0 };

        public ObservationSnapshot WithAssemblySplitAliases(ObservationSnapshot snapshot)
        {
            if (assemblySplitHistory.Length == 0)
                return snapshot;

            var parents = assemblySplitHistory.ToDictionary(split => split.SuccessorKey, split => split.PreviousKey, StringComparer.Ordinal);
            return snapshot with
            {
                Observations = snapshot.Observations.Select(observation =>
                    observation is PositionObservation position && parents.TryGetValue(position.Evidence.ExternalId, out var parent) &&
                    position.Evidence.WithdrawalKeys?.Contains(new ObservationWithdrawalKey("observation", parent, CarryForward: false)) != true
                        ? position with { Evidence = AssembleeHearingObservations.WithSplitParent(position.Evidence, parent) }
                        : observation).ToArray()
            };
        }

        private const string AdmissionKey = """
            (binding.kind, binding.request_key, binding.documentary_generation,
             binding.document_sha256, binding.document_version) =
            (@Kind, @RequestKey, @DocumentaryGeneration, @DocumentSha256, @DocumentVersion)
            AND binding.catalogue_observation_id IS NOT DISTINCT FROM @CatalogueObservationId
            AND binding.input_document_id IS NOT DISTINCT FROM @InputDocumentId
            """;
        private const string BindingKey = AdmissionKey + " AND binding.attempt_id = @attemptId AND binding.input_revision = @InputRevision";

        private object Parameters(Guid? batchId = null) => new
        {
            attemptId, claim.Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration,
            input.CatalogueObservationId, input.ReferenceUrl, input.DocumentSha256, input.DocumentVersion,
            input.InputDocumentId, input.DocumentAliases, input.SourceEditionSha256, input.ReuseKey,
            responseJson, batchId, Publishes
        };

        public async Task<AnalysisBindingState?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            CancellationToken token)
        {
            var state = await connection.QuerySingleOrDefaultAsync<AnalysisBindingState>(new CommandDefinition($"""
            WITH locked AS MATERIALIZED (
                SELECT binding.input_revision, binding.withdrawn_at,
                    CASE WHEN NOT @Publishes THEN coalesce(binding.proposal_batch_id, binding.admitted_batch_id) END AS batch_id
                FROM knowledge.document_analysis_binding AS binding
                WHERE {AdmissionKey} AND binding.attempt_id = @attemptId
                  AND (binding.input_revision = @InputRevision OR (@Publishes AND binding.admitted_batch_id IS NOT NULL))
                ORDER BY binding.input_revision
                FOR NO KEY UPDATE OF binding
            )
            SELECT (locked.withdrawn_at IS NOT NULL OR knowledge.document_analysis_withdrawn(
                @Kind, @CatalogueObservationId, @RequestKey, @DocumentVersion, @DocumentSha256,
                @attemptId, @DocumentAliases)) AS "Withdrawn",
                EXISTS (
                    SELECT FROM knowledge.document_analysis_attempt
                    WHERE id = @attemptId AND status = 'response_received' AND response_json = @responseJson
                      AND payload_redacted_at IS NULL
                      AND (@SourceEditionSha256::text IS NULL OR (reuse_key = @ReuseKey AND EXISTS (
                          SELECT FROM ingestion.document AS captured
                          WHERE (captured.id, captured.source, captured.sha256) = (@InputDocumentId, @Kind, @DocumentSha256)
                            AND captured.analysis_input ->> 'ExportSha256' = @SourceEditionSha256
                            AND captured.analysis_input -> 'Aliases' = to_jsonb(@DocumentAliases::text[])
                      )))
                ) AS "ResponseCurrent",
                locked.batch_id AS "BoundBatchId", bound.revision AS "BoundRevision",
                reusable.id AS "ReusableBatchId", reusable.revision AS "ReusableRevision"
            FROM locked
            LEFT JOIN ingestion.batch AS bound ON bound.id = locked.batch_id
            LEFT JOIN LATERAL (
                SELECT batch.id, batch.revision
                FROM knowledge.document_analysis_binding AS binding
                JOIN ingestion.batch AS batch ON batch.id = binding.proposal_batch_id
                WHERE (binding.attempt_id, binding.kind, binding.request_key, binding.document_sha256, binding.document_version)
                    = (@attemptId, @Kind, @RequestKey, @DocumentSha256, @DocumentVersion)
                  AND binding.withdrawn_at IS NULL
                ORDER BY batch.revision DESC
                LIMIT 1
            ) AS reusable ON NOT @Publishes AND locked.batch_id IS NULL
            WHERE locked.input_revision = @InputRevision
            """, Parameters(), transaction, cancellationToken: token));
            if (biography is not null && state is { Withdrawn: false, ResponseCurrent: true } &&
                !await LockBiographyMembersAsync(connection, transaction, biography, token))
                return state with { ResponseCurrent = false };
            return state;
        }

        private object BiographyParameters(BiographyCollectionAdmission collection, Guid? batchId = null) => new
        {
            claim.Kind, claim.RequestKey, input.ReferenceUrl, input.DocumentSha256, input.DocumentVersion,
            input.ContractVersion, input.ExpectedSourceRevision, batchId,
            Bercy = claim.Kind == BercyBiographyConnector.Source,
            CollectionId = collection.InputId, CollectionKey = collection.Document.ExternalId,
            CollectionVersion = collection.Document.Version, CollectionUrl = collection.Document.Url,
            CollectionCollectedAt = collection.Document.CollectedAt.UtcDateTime,
            CollectionSha256 = collection.Document.Sha256, MemberCount = collection.Members.Length,
            MemberKeys = collection.Members.Select(member => member.RequestKey).ToArray(),
            MemberInputs = collection.Members.Select(member => member.InputDocumentId).ToArray(),
            MemberGenerations = collection.Members.Select(member => member.Generation).ToArray(),
            MemberAttempts = collection.Members.Select(member => member.AttemptId).ToArray(),
            MemberResponses = collection.Members.Select(member => member.ResponseJson).ToArray()
        };

        private Task<bool> LockBiographyMembersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            BiographyCollectionAdmission collection, CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition("""
            WITH slots AS MATERIALIZED (
                SELECT slot.value -> 'InputId' AS input_id, slot.value ->> 'RequestKey' AS request_key
                FROM ingestion.document AS parent
                CROSS JOIN LATERAL jsonb_array_elements(CASE WHEN jsonb_typeof(parent.analysis_input -> 'Members') = 'array'
                    THEN parent.analysis_input -> 'Members' ELSE '[]'::jsonb END) AS slot
                WHERE (parent.id, parent.source, parent.external_id, parent.version, parent.url, parent.sha256) =
                      (@CollectionId, @Kind, @CollectionKey, 'analysis-input:' || @CollectionVersion, @CollectionUrl, @CollectionSha256)
                  AND parent.analysis_input -> 'Basis' = to_jsonb(@ExpectedSourceRevision::bigint)
                  AND (NOT @Bercy OR parent.collected_at = @CollectionCollectedAt)
            ), locked AS MATERIALIZED (
                SELECT request.request_key, captured.url,
                    captured.analysis_input #>> '{Selected,Notice,Document,ExternalId}' AS publication_id
                FROM unnest(@MemberKeys::text[], @MemberInputs::bigint[], @MemberGenerations::bigint[],
                            @MemberAttempts::uuid[], @MemberResponses::text[])
                    AS member(request_key, input_id, generation, attempt_id, response_json)
                JOIN slots AS slot ON (slot.request_key, slot.input_id) = (member.request_key, to_jsonb(member.input_id))
                JOIN knowledge.enrichment_request AS request
                  ON (request.kind, request.request_key, request.input_revision, request.documentary_generation) =
                     (@Kind, member.request_key, member.input_id, member.generation)
                JOIN ingestion.document AS captured ON (captured.source, captured.id, captured.external_id, captured.version) =
                    (@Kind, member.input_id, member.request_key, 'analysis-input:' || @DocumentVersion)
                JOIN knowledge.document_analysis_binding AS binding
                  ON (binding.attempt_id, binding.kind, binding.request_key, binding.input_revision,
                      binding.input_document_id, binding.documentary_generation, binding.document_sha256, binding.document_version) =
                     (member.attempt_id, @Kind, member.request_key, member.input_id,
                      member.input_id, member.generation, captured.sha256, @DocumentVersion)
                JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
                WHERE captured.analysis_input -> 'CollectionId' = to_jsonb(@CollectionId::bigint)
                  AND captured.analysis_input #>> '{Selected,Notice,Document,Url}' = captured.url
                  AND captured.analysis_input #>> '{Selected,Notice,Document,Sha256}' ~ '^[0-9a-f]{64}$'
                  AND (NOT @Bercy OR (binding.admitted_batch_id IS NULL
                       AND member.request_key = @Kind || ':notice:' ||
                           (captured.analysis_input #>> '{Selected,Notice,Document,ExternalId}')))
                  AND (member.request_key <> @RequestKey OR (captured.url, captured.sha256) = (@ReferenceUrl, @DocumentSha256))
                  AND binding.catalogue_observation_id IS NULL AND binding.withdrawn_at IS NULL
                  AND NOT knowledge.document_analysis_withdrawn(binding.kind, NULL, binding.request_key,
                      binding.document_version, binding.document_sha256, binding.attempt_id, binding.document_aliases)
                  AND attempt.contract_version = @ContractVersion AND attempt.status = 'response_received'
                  AND attempt.payload_redacted_at IS NULL AND attempt.response_json = member.response_json
                ORDER BY request.request_key
                FOR NO KEY UPDATE OF binding FOR SHARE OF request, captured, attempt
            )
            SELECT (SELECT count(*) FROM slots) = @MemberCount
               AND (SELECT count(DISTINCT request_key) FROM locked) = @MemberCount
               AND (NOT @Bercy OR (SELECT count(DISTINCT publication_id) = @MemberCount
                                   AND count(DISTINCT url) = @MemberCount FROM locked))
            """, BiographyParameters(collection), transaction, cancellationToken: token));

        public async Task<SnapshotResult?> CheckPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            ObservationSnapshot snapshot, long sourceRevision, CancellationToken token)
        {
            if (snapshot.Source == HatvpConnector.Source)
            {
                var previous = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
                    SELECT batch.id
                    FROM ingestion.batch AS batch
                    JOIN ingestion.document AS edition ON edition.id = batch.document_id
                    WHERE (batch.source, batch.revision, edition.sha256) = (@Source, @sourceRevision, @Sha256)
                      AND starts_with(edition.version, @prefix) AND edition.version <> @Version
                      AND NOT EXISTS (
                          SELECT FROM knowledge.document_analysis_binding AS prior
                          JOIN ingestion.document AS former ON former.id = prior.input_document_id
                          JOIN ingestion.document AS incoming ON incoming.id = @inputId
                          WHERE prior.admitted_batch_id = batch.id AND prior.kind = batch.source
                            AND former.analysis_input ->> 'ExportSha256' = edition.sha256
                            AND (incoming.analysis_input -> 'Locators') @> (former.analysis_input -> 'Locators')
                            AND jsonb_typeof(former.analysis_input -> 'Rows') = 'array'
                            AND jsonb_typeof(incoming.analysis_input -> 'Rows') = 'array'
                            AND NOT EXISTS (
                                SELECT FROM jsonb_path_query(former.analysis_input, '$.Rows[*]') AS previous(row)
                                WHERE previous.row ->> 'IncludeOrganization' = 'true'
                                  AND NOT EXISTS (
                                      SELECT FROM jsonb_path_query(incoming.analysis_input, '$.Rows[*]') AS approved(row)
                                      WHERE approved.row ->> 'Locator' = previous.row ->> 'Locator'
                                        AND approved.row ->> 'IncludeOrganization' = 'true'
                                  )
                            )
                      )
                    """, new { snapshot.Source, sourceRevision, snapshot.Document.Sha256, snapshot.Document.Version,
                        prefix = HatvpObservations.ApprovedDocumentVersionPrefix, inputId = input.InputDocumentId },
                    transaction, cancellationToken: token));
                return previous is { } previousBatchId
                    ? new SnapshotResult(previousBatchId, sourceRevision, "preserved-current-edition", 0) : null;
            }

            // A hearing cutover preserves public proofs. A review can replace identities used only by revised positions.
            var proposed = IsHearingCutover(snapshot, input)
                ? snapshot.Observations.Select(observation => observation.Evidence).ToArray() : null;
            var assembly = proposed is not null && snapshot.Source == AssembleeHearingConnector.Source;
            var corrections = assembly ? AssemblyCorrections(snapshot) : [];
            var retirements = assemblyRetirements ?? [];
            if (assembly)
                assemblySplitHistory = await ReadAssemblySplitHistoryAsync(connection, transaction, snapshot, token);

            if (assemblySplitHistory.Length > 0 && !MatchesAssemblySplits(corrections, retirements))
                return new SnapshotResult(null, sourceRevision, "openai-captured", 0);

            if (corrections.Length > 0 || assemblyRetirements is not null)
            {
                if (!await MatchesAssemblyReviewHistoryAsync(connection, transaction, snapshot, corrections, retirements, token))
                    return new SnapshotResult(null, sourceRevision, "openai-captured", 0);

                await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction,
                    cancellationToken: token));
            }
            var parameters = new DynamicParameters(Parameters());
            parameters.Add("proofKeys", proposed?.Select(proof => proof.ExternalId).ToArray());
            parameters.Add("proofLocators", proposed?.Select(proof => proof.Locator).ToArray());
            parameters.Add("assembly", assembly);
            parameters.Add("correctedPositions", corrections.Select(correction => correction.PreviousKey).ToArray());
            parameters.Add("correctedAliases", corrections.Select(correction => correction.CorrectedKey).ToArray());
            parameters.Add("retiredPositions", retirements.Select(retirement => retirement.PreviousKey).ToArray());
            parameters.Add("retiredLocators", retirements.Select(retirement => retirement.Locator).ToArray());
            parameters.Add("retirementPrefix", AssemblyRetirementPrefix(snapshot.Document.Sha256));
            var current = await connection.QuerySingleAsync<CurrentAnalysisPublication>(new CommandDefinition($"""
                WITH current_batch AS (
                    SELECT batch.id, batch.revision, document.sha256, document.version, projected_batch.id AS projected_id
                    FROM ingestion.source_scope AS current
                    JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                        = (current.source, current.scope, current.revision)
                    JOIN ingestion.document AS document ON document.id = batch.document_id
                    LEFT JOIN knowledge.scope_projection AS projection
                      ON (projection.source, projection.scope) = (current.source, current.scope) AND @assembly
                    LEFT JOIN ingestion.batch AS projected_batch
                      ON (projected_batch.source, projected_batch.publication_scope, projected_batch.revision)
                         = (projection.source, projection.scope, projection.revision)
                    WHERE (current.source, current.scope) = (@Kind, @RequestKey)
                      AND (@InputDocumentId IS NOT NULL OR document.url = @ReferenceUrl)
                ), incoming_lineage AS (
                    SELECT * FROM unnest(@correctedPositions::text[], @correctedAliases::text[]) AS correction(key, alias)
                ), current_lineage AS MATERIALIZED (
                    SELECT previous.external_id AS key, alias.external_id AS alias
                    FROM current_batch
                    JOIN ingestion.observation AS previous ON previous.batch_id = current_batch.id AND previous.kind = 'position'
                    JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = previous.id
                    WHERE @assembly AND alias.scope = 'observation' AND alias.carry_forward
                ), reviewed_keys AS MATERIALIZED (
                    SELECT incoming.key, NULL::text AS retirement_locator FROM incoming_lineage AS incoming
                    WHERE NOT EXISTS (
                        SELECT FROM current_lineage AS existing WHERE (existing.key, existing.alias) = (incoming.key, incoming.alias)
                    )
                    UNION ALL
                    SELECT * FROM unnest(@retiredPositions::text[], @retiredLocators::text[]) AS retirement(key, locator)
                ), reviewed_proofs AS MATERIALIZED (
                    SELECT supporting.id, review.key, review.retirement_locator, supporting.locator
                    FROM current_batch
                    JOIN ingestion.observation AS supporting ON supporting.batch_id IN (current_batch.id, current_batch.projected_id)
                        AND supporting.kind = 'position'
                    JOIN reviewed_keys AS review ON review.key = supporting.external_id
                ), reviewed_links AS MATERIALIZED (
                    SELECT link.claim_observation_id, link.decision_observation_id
                    FROM knowledge.identity_candidate AS link
                    WHERE EXISTS (SELECT FROM reviewed_proofs) AND link.state = 'confirmed'
                      AND (link.claim_observation_id = ANY (ARRAY(SELECT id FROM reviewed_proofs))
                           OR link.decision_observation_id = ANY (ARRAY(SELECT id FROM reviewed_proofs)))
                ), protected_review AS MATERIALIZED (
                    SELECT DISTINCT proof.key
                    FROM reviewed_proofs AS proof
                    WHERE EXISTS (
                        SELECT FROM reviewed_links AS link
                        WHERE link.claim_observation_id = proof.id OR link.decision_observation_id = proof.id
                    ) OR (proof.retirement_locator IS NOT NULL
                        AND split_part(split_part(proof.locator, ' / organisme ', 1), ' / note ', 1) <> proof.retirement_locator
                        AND EXISTS (SELECT FROM ingestion.public_observation_by_id(proof.id)))
                ), reviewed AS MATERIALIZED (
                    SELECT previous.id, review.retirement_locator IS NOT NULL AS retired, protected.key IS NOT NULL AS protected
                    FROM current_batch
                    JOIN ingestion.observation AS previous ON previous.batch_id = current_batch.id
                    JOIN reviewed_keys AS review ON review.key = previous.external_id
                    LEFT JOIN protected_review AS protected USING (key)
                    WHERE current_batch.sha256 = @DocumentSha256 AND previous.kind = 'position'
                )
                SELECT current_batch.id AS "BatchId", current_batch.revision AS "Revision",
                    EXISTS (
                        SELECT FROM knowledge.document_analysis_binding AS binding
                        WHERE binding.admitted_batch_id = current_batch.id AND binding.withdrawn_at IS NULL
                          AND (binding.attempt_id, binding.kind, binding.request_key, binding.document_sha256, binding.document_version)
                            = (@attemptId, @Kind, @RequestKey, @DocumentSha256, @DocumentVersion)
                          AND current_batch.sha256 = @DocumentSha256
                    ) AS "Reused",
                    EXISTS (
                        SELECT FROM ingestion.observation AS previous
                        JOIN LATERAL ingestion.public_observation_by_id(previous.id) AS proof ON true
                        WHERE previous.batch_id = current_batch.id
                          AND (EXISTS (SELECT FROM ingestion.position_observation AS position
                               WHERE (position.observation_id, position.batch_id) = (previous.id, current_batch.id)) OR
                               (@proofKeys::text[] IS NOT NULL AND previous.kind IN ('person', 'organization')))
                          AND (current_batch.sha256 = @DocumentSha256 OR starts_with(current_batch.version, 'rules:')
                               OR @InputDocumentId IS NOT NULL)
                          AND (
                              EXISTS (SELECT FROM reviewed WHERE reviewed.id = previous.id AND reviewed.protected)
                              OR (
                                  (@proofKeys::text[] IS NULL OR current_batch.sha256 <> @DocumentSha256 OR NOT EXISTS (
                                      SELECT FROM unnest(@proofKeys::text[], @proofLocators::text[]) AS proposed(key, locator)
                                      WHERE proposed.key = proof.external_id
                                        AND (proof.kind <> 'position' OR proposed.locator = proof.locator
                                             OR starts_with(proposed.locator, proof.locator || ' / '))
                                  )) AND NOT EXISTS (
                                      SELECT FROM reviewed WHERE reviewed.id = proof.id AND reviewed.retired AND NOT reviewed.protected
                                  ) AND NOT (
                                      proof.kind IN ('person', 'organization') AND EXISTS (SELECT FROM reviewed)
                                      AND EXISTS (
                                          SELECT FROM ingestion.position_observation AS role
                                          JOIN LATERAL ingestion.public_observation_by_id(role.observation_id) AS role_proof ON true
                                          LEFT JOIN reviewed ON reviewed.id = role_proof.id
                                          WHERE role.batch_id = current_batch.id
                                            AND CASE proof.kind WHEN 'person' THEN role.person_key
                                                ELSE role.organization_key END = proof.external_id
                                          HAVING count(*) > 0 AND bool_and(reviewed.id IS NOT NULL AND NOT reviewed.protected)
                                      )
                                  )
                              )
                          )
                    ) OR EXISTS (
                        SELECT FROM protected_review WHERE key = ANY (@retiredPositions::text[])
                    ) OR EXISTS (
                        SELECT FROM current_lineage AS previous
                        WHERE previous.alias = ANY (@proofKeys::text[]) OR NOT EXISTS (
                            SELECT FROM incoming_lineage AS incoming WHERE (incoming.key, incoming.alias) = (previous.key, previous.alias)
                        )
                    ) AS "PreservesPublicEvidence",
                    EXISTS (
                        SELECT FROM knowledge.document_analysis_binding AS binding
                        WHERE {AdmissionKey} AND binding.admitted_batch_id IS NOT NULL
                          AND (binding.attempt_id <> @attemptId OR binding.withdrawn_at IS NOT NULL)
                    ) AS "AdmissionBlocked",
                    @assembly AND EXISTS (
                        SELECT FROM unnest(@proofKeys::text[] || @correctedAliases::text[]) AS proposed(key)
                        JOIN ingestion.withdrawal AS retired
                          ON (retired.source, retired.scope, retired.external_id) = (@Kind, 'observation', @retirementPrefix || proposed.key)
                    ) AS "ReintroducesRetiredPosition"
                FROM (VALUES (1)) AS requested LEFT JOIN current_batch ON true
                """, parameters, transaction, cancellationToken: token));

            if (current.ReintroducesRetiredPosition)
                return new SnapshotResult(null, sourceRevision, "openai-captured", 0);

            if (assemblySplitHistory.Length > 0)
            {
                var positions = snapshot.Observations.OfType<PositionObservation>()
                    .ToLookup(position => position.Evidence.ExternalId, StringComparer.Ordinal);
                if (assemblySplitHistory.Any(split => duplicateAssemblyPositionKeys?.Contains(split.SuccessorKey) == true ||
                    positions[split.SuccessorKey].Take(2).ToArray() is not [var position] ||
                    AssembleeHearingObservations.PrimaryLocator(position.Evidence.Locator) != split.Locator))
                    return new SnapshotResult(current.BatchId, current.Revision ?? sourceRevision, "preserved-current-edition", 0);
            }

            if (current is { BatchId: { } batchId, Revision: { } revision })
            {
                if (current.Reused)
                    return new SnapshotResult(batchId, revision, "unchanged", 0);
                // Qualified links can depend on the accepted PDF and on observation keys from the former rules.
                if (current.PreservesPublicEvidence)
                    return new SnapshotResult(batchId, revision, "preserved-current-edition", 0);
            }
            return current.AdmissionBlocked ? new SnapshotResult(null, sourceRevision, "superseded", 0) : null;
        }

        private bool MatchesAssemblySplits(AssembleeHearingCorrection[] corrections, AssembleeHearingRetirement[] retirements)
        {
            var byParent = assemblySplitHistory.ToLookup(split => split.PreviousKey, StringComparer.Ordinal);
            var bySuccessor = assemblySplitHistory.ToLookup(split => split.SuccessorKey, StringComparer.Ordinal);
            if (corrections.Any(correction => bySuccessor.Contains(correction.PreviousKey) || bySuccessor.Contains(correction.CorrectedKey) ||
                    byParent.Contains(correction.PreviousKey) || byParent.Contains(correction.CorrectedKey)))
                return false;

            foreach (var retirement in retirements)
            {
                if (bySuccessor.Contains(retirement.PreviousKey))
                    return false;
                if (retirement.Successors is not { } successors)
                    continue;

                var previous = byParent[retirement.PreviousKey];
                if (byParent.Contains(retirement.PreviousKey) &&
                    (previous.Any(split => split.Locator != retirement.Locator) ||
                        !successors.ToHashSet(StringComparer.Ordinal).SetEquals(previous.Select(split => split.SuccessorKey))))
                    return false;
                if (successors.Any(successor => byParent.Contains(successor) ||
                    bySuccessor[successor].Any(split => split.PreviousKey != retirement.PreviousKey)))
                    return false;
            }
            return true;
        }

        public async Task LinkProposalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
            CancellationToken token)
        {
            var linked = await connection.ExecuteAsync(new CommandDefinition($"""
                UPDATE knowledge.document_analysis_binding AS binding SET proposal_batch_id = @batchId
                WHERE {BindingKey}
                  AND binding.withdrawn_at IS NULL AND binding.proposal_batch_id IS NULL AND binding.admitted_batch_id IS NULL
                """, Parameters(batchId), transaction, cancellationToken: token));
            if (linked != 1)
                throw new InvalidOperationException("Le rattachement de la proposition HATVP a changé.");
        }

        public async Task LinkPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
            CancellationToken token)
        {
            if (biography is not null)
            {
                var membersLinked = await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE knowledge.document_analysis_binding AS binding
                    SET admitted_batch_id = @batchId, admitted_at = transaction_timestamp()
                    FROM unnest(@MemberKeys::text[], @MemberInputs::bigint[], @MemberGenerations::bigint[], @MemberAttempts::uuid[])
                        AS member(request_key, input_id, generation, attempt_id)
                    JOIN ingestion.document AS captured ON captured.id = member.input_id
                    WHERE (binding.attempt_id, binding.kind, binding.request_key, binding.input_revision,
                           binding.input_document_id, binding.documentary_generation, binding.document_sha256, binding.document_version) =
                          (member.attempt_id, @Kind, member.request_key, member.input_id,
                           member.input_id, member.generation, captured.sha256, @DocumentVersion)
                      AND binding.catalogue_observation_id IS NULL AND binding.withdrawn_at IS NULL
                    """, BiographyParameters(biography, batchId), transaction, cancellationToken: token));
                if (membersLinked != biography.Members.Length)
                    throw new InvalidDataException("Le rattachement des notices à la collection a changé.");
                return;
            }

            // A reappearing PDF moves this attempt's admission after an intervening capture.
            // The first admitting input revision owns the pointer. Its former batch stays in the journal.
            var linked = await connection.ExecuteAsync(new CommandDefinition($"""
                WITH previous_admission AS (
                    SELECT binding.input_revision
                    FROM knowledge.document_analysis_binding AS binding
                    WHERE {AdmissionKey} AND binding.admitted_batch_id IS NOT NULL
                )
                UPDATE knowledge.document_analysis_binding AS binding
                SET admitted_batch_id = @batchId, admitted_at = transaction_timestamp()
                WHERE {AdmissionKey} AND binding.attempt_id = @attemptId AND binding.withdrawn_at IS NULL
                  AND binding.input_revision = coalesce((SELECT input_revision FROM previous_admission), @InputRevision)
                """, Parameters(batchId), transaction, cancellationToken: token));
            if (linked != 1)
                throw new InvalidOperationException("Le rattachement de la publication a changé.");
        }
    }
}
