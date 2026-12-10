using System.Globalization;
using System.Text;
using Dapper;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class GovernmentIdentityProjection
{
    private const string Method = IdentityResolution.GovernmentAppointment;
    private const int Version = 1;

    public static async Task<bool> RefreshPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, string scope, long previousRevision, bool nominalChangesStaged,
        Guid[] parliamentarySubjects, CancellationToken token, bool rebuild = false)
    {
        var names = new List<string>();
        if (message.Source == HatvpConnector.Source)
            names.AddRange(await connection.QueryAsync<string>(new CommandDefinition(PublishedDeclarations,
                new { Method, Version, message.ImportId, message.Source, scope, previousRevision }, transaction, cancellationToken: token)));
        if (nominalChangesStaged)
            names.AddRange(await ReadChangedNominalNamesAsync(connection, transaction, token));

        var result = await ResolvePendingAsync(connection, transaction, names.Distinct(StringComparer.Ordinal).ToArray(),
            parliamentarySubjects, reconsiderAll: rebuild && parliamentarySubjects.Length != 0, token);
        return result.DecisionsChanged;
    }

    public static async Task<bool> ResolveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
        (await ResolvePendingAsync(connection, transaction, [], [], reconsiderAll: true, token)).DecisionsChanged;

    public static async Task RecheckNominalChangesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        var names = (await ReadChangedNominalNamesAsync(connection, transaction, token)).ToArray();
        await ResolvePendingAsync(connection, transaction, names, [], reconsiderAll: false, token);
    }

    public static Task<RecheckResult> RecheckParliamentarySubjectsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] subjects, CancellationToken token) =>
        ResolvePendingAsync(connection, transaction, [], subjects, reconsiderAll: false, token);

    public static Task CaptureHatvpWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string scope, string key, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock + CaptureHatvpWithdrawal,
            new { Method, Version, scope, key }, transaction, cancellationToken: token));

    public static async Task<RecheckResult> RefreshWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, Guid[] parliamentarySubjects, CancellationToken token)
    {
        var names = (await ReadChangedNominalNamesAsync(connection, transaction, token)).ToList();
        if (source == HatvpConnector.Source)
            names.AddRange(await connection.QueryAsync<string>(new CommandDefinition(ChangedHatvpDeclarations,
                transaction: transaction, cancellationToken: token)));

        return await ResolvePendingAsync(connection, transaction, names.Distinct(StringComparer.Ordinal).ToArray(),
            parliamentarySubjects, reconsiderAll: false, token);
    }

    private static async Task<IEnumerable<string>> ReadChangedNominalNamesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(HasNominalChanges,
                transaction: transaction, cancellationToken: token)))
            return [];

        return await connection.QueryAsync<string>(new CommandDefinition(ChangedNominalInputs,
            new { Method, Version }, transaction, cancellationToken: token));
    }

    internal readonly record struct RecheckResult(bool DecisionsChanged, bool HasParliamentaryDossiers)
    {
        public bool RequiresDependentRecheck => DecisionsChanged || HasParliamentaryDossiers;
    }

    private static async Task<RecheckResult> ResolvePendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string[] changedNames, Guid[] parliamentarySubjects, bool reconsiderAll, CancellationToken token)
    {
        if (!reconsiderAll && changedNames.Length == 0 && parliamentarySubjects.Length == 0
            && !await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT FROM knowledge.government_identity_recheck)", transaction: transaction, cancellationToken: token)))
            return default;

        using var activity = Telemetry.Activities.StartActivity("canonical.resolve.government_appointment");
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction, cancellationToken: token));
        var hasParliamentaryDossiers = false;
        if (reconsiderAll)
            await connection.ExecuteAsync(new CommandDefinition(QueueAll, new { Method, Version }, transaction, cancellationToken: token));
        else if (parliamentarySubjects.Length != 0)
            hasParliamentaryDossiers = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(QueueParliamentaryChanges,
                new { parliamentarySubjects, Method, Version }, transaction, cancellationToken: token));
        if (changedNames.Length != 0)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO knowledge.government_identity_recheck (normalized_name)
                SELECT unnest(@changedNames) ON CONFLICT DO NOTHING
                """, new { changedNames }, transaction, cancellationToken: token));
        }

        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(EditionsAreCurrent,
                transaction: transaction, cancellationToken: token)))
            return new(false, hasParliamentaryDossiers);

        var scopeNames = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT normalized_name FROM knowledge.government_identity_recheck",
            transaction: transaction, cancellationToken: token))).ToArray();
        if (scopeNames.Length == 0)
            return new(false, hasParliamentaryDossiers);

        activity?.SetTag("demotrack.resolution.names", scopeNames.Length);
        var candidates = await connection.QueryAsync<AppointmentCandidate>(new CommandDefinition(ReadAppointments,
            new { scopeNames }, transaction, cancellationToken: token));
        var matches = candidates.Select(ReadAppointment).OfType<Appointment>()
            .OrderByDescending(appointment => appointment.Candidate.ReferenceId.Contains('#'))
            .ThenBy(appointment => appointment.Candidate.ReferenceId, StringComparer.Ordinal)
            .DistinctBy(appointment => (appointment.Candidate.DilaObservationId, appointment.Candidate.JorfObservationId))
            .ToArray();
        var appointments = matches.GroupBy(appointment => (appointment.Candidate.DilaObservationId, appointment.Candidate.TextId))
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .GroupBy(appointment => appointment.Candidate.JorfObservationId)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();

        var names = appointments.Select(appointment => appointment.Candidate.NormalizedName).Distinct().ToArray();
        var declarations = names.Length == 0 ? [] : (await connection.QueryAsync<MandateCandidate>(
            new CommandDefinition(ReadDeclarations, new { names }, transaction, cancellationToken: token))).ToArray();
        var byName = declarations.ToLookup(mandate => mandate.NormalizedName);
        var evaluated = appointments.SelectMany(appointment => byName[appointment.Candidate.NormalizedName]
                .Where(mandate => Corroborates(appointment, mandate))
                .Select(mandate => (Appointment: appointment, Mandate: mandate)))
            .GroupBy(match => match.Mandate.HatvpId)
            .Where(group => group.Count() == 1 ||
                group.Select(match => match.Appointment.Candidate.CanonicalId).Distinct().Skip(1).Any())
            .SelectMany(group => group).ToArray();

        var parameters = new
        {
            scopeNames,
            HatvpIds = evaluated.Select(match => match.Mandate.HatvpId).ToArray(),
            CanonicalIds = evaluated.Select(match => match.Appointment.Candidate.CanonicalId).ToArray(),
            NormalizedNames = evaluated.Select(match => match.Appointment.Candidate.NormalizedName).ToArray(),
            JorfIds = evaluated.Select(match => match.Appointment.Candidate.JorfId).ToArray(),
            DilaObservations = evaluated.Select(match => match.Appointment.Candidate.DilaObservationId).ToArray(),
            JorfObservations = evaluated.Select(match => match.Appointment.Candidate.JorfObservationId).ToArray(),
            MandateObservations = evaluated.Select(match => match.Mandate.HatvpObservationId).ToArray(),
            FilingObservations = evaluated.Select(match => match.Mandate.HatvpDeclarationObservationId).ToArray(),
            References = evaluated.Select(match => match.Appointment.Candidate.ReferenceId).ToArray(),
            OfficialReferences = evaluated.Select(match => match.Appointment.OfficialReference).ToArray(),
            StartsOn = evaluated.Select(match => match.Appointment.StartsOn).ToArray(),
            UsesSignature = evaluated.Select(match => match.Appointment.Candidate.EffectiveOn is null).ToArray()
        };
        await connection.ExecuteAsync(new CommandDefinition(StageProofs, parameters, transaction, cancellationToken: token));
        // The resolver lock serializes projections, while a connector can still accept an edition
        // between proof reads. Keep those requests for the next projection if its evidence changed.
        var readyNames = (await connection.QueryAsync<string>(new CommandDefinition(RestrictToReadyDossiers,
            parameters, transaction, cancellationToken: token))).ToArray();
        var affected = readyNames.Length == 0 ? [] : (await connection.QueryAsync<Guid>(new CommandDefinition(ReadAffected,
            new { Method, Version, scopeNames = readyNames }, transaction, cancellationToken: token))).ToArray();
        if (affected.Length != 0)
        {
            var decisions = await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition(ReadCandidates,
                new { affected }, transaction, cancellationToken: token));
            await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, affected, decisions.AsList(), token);
            await connection.ExecuteAsync(new CommandDefinition(RecordProofs, new { affected, Method, Version },
                transaction, cancellationToken: token));
        }
        await connection.ExecuteAsync(new CommandDefinition("DROP TABLE government_evidence, government_candidate_evidence", transaction: transaction,
            cancellationToken: token));
        if (readyNames.Length != 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM knowledge.government_identity_recheck WHERE normalized_name = ANY(@readyNames)
                """, new { readyNames }, transaction, cancellationToken: token));
        return new(affected.Length != 0, hasParliamentaryDossiers);
    }

    private const string EditionsAreCurrent = """
        SELECT count(*) = 3 AS ready FROM knowledge.source_projection AS edition
        WHERE edition.source IN ('dila', 'jorf', 'hatvp')
          AND read_model.source_edition_is_current(edition.source, edition.revision)
        """;

    private static readonly string RestrictToReadyDossiers = $"""
        WITH editions AS MATERIALIZED (
            {EditionsAreCurrent}
        ), pending_actor_sources AS MATERIALIZED (
            SELECT accepted.key
            FROM ingestion.source AS accepted
            LEFT JOIN knowledge.source_projection AS projected ON projected.source = accepted.key
            WHERE accepted.key IN ('senat', 'assemblee', 'assemblee-archives')
              AND accepted.revision > coalesce(projected.revision, 0)
        ), dossiers AS MATERIALIZED (
            SELECT DISTINCT * FROM unnest(@NormalizedNames, @CanonicalIds, @HatvpIds)
                AS dossier(normalized_name, canonical_id, hatvp_id)
        ), waiting_names AS MATERIALIZED (
            -- A previously confirmed parliamentary proof may be temporarily hidden by acceptance.
            SELECT DISTINCT dossier.normalized_name
            FROM dossiers AS dossier
            JOIN knowledge.hatvp_parliament_active_decision_evidence AS parliament ON parliament.alias_id = dossier.hatvp_id
            JOIN ingestion.observation AS actor ON actor.id = parliament.canonical_observation_id
            JOIN ingestion.batch AS batch ON batch.id = actor.batch_id
            WHERE parliament.state = 'confirmed' AND EXISTS (
                SELECT FROM pending_actor_sources AS pending
                WHERE pending.key = batch.source OR (batch.source = 'assemblee-archives' AND pending.key = 'assemblee')
            )
        ), waiting_claimants AS MATERIALIZED (
            SELECT DISTINCT canonical_id FROM dossiers JOIN waiting_names USING (normalized_name)
        ), discard_proofs AS (
            DELETE FROM government_evidence WHERE canonical_id IN (SELECT canonical_id FROM waiting_claimants)
        ), discard_candidates AS (
            DELETE FROM government_candidate_evidence WHERE canonical_id IN (SELECT canonical_id FROM waiting_claimants)
        )
        SELECT normalized_name
        FROM editions CROSS JOIN unnest(@scopeNames) AS scope(normalized_name)
        WHERE editions.ready AND NOT EXISTS (SELECT FROM waiting_names WHERE normalized_name = scope.normalized_name)
        """;

    private static Appointment? ReadAppointment(AppointmentCandidate candidate)
    {
        if (candidate.SignedOn is not { } signedOn || signedOn > candidate.PublishedOn
            || candidate.PublishedOn > candidate.ObservedOn
            || !candidate.JorfLocator.EndsWith($"({candidate.ArticleId})", StringComparison.Ordinal)
            || (candidate.ContextExcerpt is null) != (candidate.ContextLocator is null)
            || candidate.ContextLocator is { } context && (context == candidate.JorfLocator
                || !context.EndsWith($"({candidate.ArticleId})", StringComparison.Ordinal))
            || JorfConnector.ReadGovernmentAppointmentProof(candidate.Title, candidate.ArticleId,
                candidate.Excerpt, candidate.ContextExcerpt, signedOn) is not { GovernmentRole: { } governmentRole } fact
            || !JorfAppointmentEvidence.SameName(candidate.DilaName, fact.PersonName)
            || !JorfAppointmentEvidence.SameName(candidate.JorfName, fact.PersonName)
            || DateText(candidate.EffectiveOn) != fact.EffectiveAt)
        {
            return null;
        }

        var role = Office(governmentRole);
        var directoryRole = Office(candidate.DilaTitle);
        var directoryOrganization = Office(candidate.DilaOrganization);
        var portfolio = Portfolio(role);
        var primeMinister = role == "premier ministre";
        if (primeMinister ? directoryRole != role || directoryOrganization != role
            : !IsMinisterialPortfolio(portfolio) || !DirectoryTitleMatches(directoryRole, role, portfolio)
              || directoryOrganization != role)
        {
            return null;
        }

        var startsOn = candidate.EffectiveOn ?? (candidate.GovernmentActSilent ? signedOn : (DateOnly?)null);
        var reference = candidate.DilaReferences.Cast<string>().Order(StringComparer.Ordinal)
            .FirstOrDefault(url => NominalDocumentRule.ReferenceId(url) == candidate.ReferenceId);
        return reference is not null && startsOn is { } date && date <= candidate.ObservedOn
            ? new Appointment(candidate, fact.PersonName, portfolio, primeMinister, date, reference)
            : null;
    }

    private static bool Corroborates(Appointment appointment, MandateCandidate mandate)
    {
        if (mandate.EffectiveFrom != appointment.StartsOn
            || (!JorfAppointmentEvidence.SameName(mandate.HatvpName, appointment.PersonName)
                && !(appointment.PrimeMinister && JorfAppointmentEvidence.SameName(mandate.HatvpName,
                    RemoveAccents(appointment.PersonName)))))
        {
            return false;
        }

        var title = Portfolio(Office(mandate.HatvpTitle));
        var organization = Office(mandate.HatvpOrganization);
        if (appointment.PrimeMinister)
            return title == appointment.Portfolio && organization == appointment.Portfolio;

        return mandate.PositionKind == "public_mandate" && title == appointment.Portfolio
            && ObservationNames.Normalize(mandate.HatvpOrganization).StartsWith("ministere ", StringComparison.Ordinal)
            && Portfolio(organization) == appointment.Portfolio;
    }

    private static string Office(string value)
    {
        var normalized = ObservationNames.Normalize(value);
        if (normalized is "premier ministre" or "premiere ministre")
            return "premier ministre";

        if (normalized.StartsWith("ministere ", StringComparison.Ordinal))
            normalized = "ministre" + normalized["ministere".Length..];
        if (normalized.StartsWith("ministre deleguee ", StringComparison.Ordinal) || normalized == "ministre deleguee")
            normalized = "ministre delegue" + normalized["ministre deleguee".Length..];

        return normalized.Replace(" chargee ", " charge ", StringComparison.Ordinal);
    }

    private static string Portfolio(string office)
    {
        const string delegation = "ministre delegue aupres du premier ministre ";
        return office.StartsWith(delegation, StringComparison.Ordinal) ? "ministre delegue " + office[delegation.Length..] : office;
    }

    private static bool DirectoryTitleMatches(string title, string role, string portfolio) => title switch
    {
        "ministre" => true,
        "ministre delegue" or "ministre delegue aupres du premier ministre" => role.StartsWith(title + " ", StringComparison.Ordinal),
        _ => Portfolio(title) == portfolio
    };

    private static bool IsMinisterialPortfolio(string office)
    {
        const string minister = "ministre ";
        const string delegateMinister = "ministre delegue ";
        if (!office.StartsWith(minister, StringComparison.Ordinal))
            return false;

        var remit = office.StartsWith(delegateMinister, StringComparison.Ordinal)
            ? office[delegateMinister.Length..] : office[minister.Length..];
        var separator = remit.IndexOf(' ');
        return separator > 0 && remit[..separator] is "charge" or "de" or "d" or "du" or "des" or "aux" or "a" or "au";
    }

    private static string RemoveAccents(string name) =>
        string.Concat(name.Normalize(NormalizationForm.FormD)
            .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark));

    private static string? DateText(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed record AppointmentCandidate(Guid CanonicalId, Guid JorfId, long DilaObservationId,
        long JorfObservationId, string ReferenceId, Array DilaReferences, string DilaName, string JorfName,
        string NormalizedName, string DilaTitle, string DilaOrganization, DateOnly ObservedOn,
        string Title, string TextId, string ArticleId, string Excerpt, string JorfLocator, string? ContextExcerpt, string? ContextLocator,
        DateOnly PublishedOn, DateOnly? SignedOn, DateOnly? EffectiveOn, bool GovernmentActSilent);
    private sealed record Appointment(AppointmentCandidate Candidate, string PersonName, string Portfolio,
        bool PrimeMinister, DateOnly StartsOn, string OfficialReference);
    private sealed record MandateCandidate(Guid HatvpId, long HatvpObservationId, long HatvpDeclarationObservationId,
        string NormalizedName, string HatvpName, string HatvpTitle, string HatvpOrganization, string PositionKind, DateOnly EffectiveFrom);

    private const string PublishedDeclarations = """
        WITH government_names AS MATERIALIZED (
            SELECT normalized_name FROM knowledge.government_identity_claim
            UNION
            SELECT name.normalized_name FROM knowledge.government_identity_decision_name AS name
            JOIN knowledge.identity_candidate AS candidate USING (claim_observation_id, decision_observation_id)
            WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
        )
        SELECT DISTINCT person.normalized_name
        FROM ingestion.batch AS batch
        JOIN ingestion.position_observation AS mandate ON mandate.batch_id = batch.id
        JOIN ingestion.observation AS observation ON observation.id = mandate.observation_id
        JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (batch.id, mandate.person_key)
        JOIN government_names AS name ON name.normalized_name = person.normalized_name
        WHERE (batch.id = @ImportId OR (batch.source, batch.publication_scope, batch.revision) = (@Source, @scope, @previousRevision))
          AND observation.assertion_kind = 'declaration' AND mandate.position_kind IN ('public_mandate', 'professional')
          AND mandate.effective_from_precision = 'day'
        """;

    private const string HasNominalChanges = """
        SELECT EXISTS (SELECT FROM nominal_changed_name)
            OR EXISTS (SELECT FROM nominal_changed_claimant)
            OR EXISTS (SELECT FROM nominal_changed_reference)
        """;

    private const string ChangedNominalInputs = """
        WITH government_claims AS (
            SELECT claim.normalized_name, claim.claimant_id, claim.reference_id
            FROM knowledge.government_identity_claim AS claim
            UNION
            SELECT name.normalized_name, candidate.claimant_id, candidate.reference_id
            FROM knowledge.government_identity_decision_name AS name
            JOIN knowledge.identity_candidate AS candidate USING (claim_observation_id, decision_observation_id)
            WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
        )
        SELECT DISTINCT claim.normalized_name FROM government_claims AS claim
        WHERE EXISTS (SELECT FROM nominal_changed_name WHERE name = claim.normalized_name)
           OR EXISTS (SELECT FROM nominal_changed_claimant WHERE id = claim.claimant_id)
           OR EXISTS (
               SELECT FROM nominal_changed_reference AS reference
               WHERE reference.id IN (claim.reference_id, split_part(claim.reference_id, '#', 1), split_part(claim.reference_id, '#', 2))
           )
        """;

    private const string QueueParliamentaryChanges = """
        WITH dossiers AS MATERIALIZED (
            SELECT person.normalized_name
            FROM read_model.projected_identity AS person
            WHERE person.source = 'hatvp' AND person.kind = 'person' AND person.entity_id = ANY(@parliamentarySubjects)
              AND EXISTS (
                  SELECT FROM knowledge.government_identity_claim AS claim WHERE claim.normalized_name = person.normalized_name
              )
            UNION
            SELECT name.normalized_name
            FROM knowledge.government_identity_decision_name AS name
            JOIN knowledge.identity_candidate AS decision USING (claim_observation_id, decision_observation_id)
            WHERE (decision.method, decision.rule_version) = (@Method, @Version)
              AND decision.subject_id = ANY(@parliamentarySubjects) AND decision.state <> 'superseded'
        ), queued AS (
            INSERT INTO knowledge.government_identity_recheck (normalized_name)
            SELECT normalized_name FROM dossiers ON CONFLICT DO NOTHING
        )
        SELECT EXISTS (SELECT FROM dossiers);
        """;

    private const string DossierNames = """
        SELECT normalized_name FROM knowledge.government_identity_claim
        UNION
        SELECT name.normalized_name FROM knowledge.government_identity_decision_name AS name
        JOIN knowledge.identity_candidate AS candidate USING (claim_observation_id, decision_observation_id)
        WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
        """;

    private const string QueueAll = """
        INSERT INTO knowledge.government_identity_recheck (normalized_name)
        """ + "\n" + DossierNames + "\nON CONFLICT DO NOTHING";

    private const string ReadAppointments = """
        SELECT claim.claimant_id AS CanonicalId, decision.subject_id AS JorfId,
               claim.observation_id AS DilaObservationId, decision.observation_id AS JorfObservationId,
               claim.reference_id AS ReferenceId, assignment.document_references AS DilaReferences,
               claimant.display_name AS DilaName, decision.subject_name AS JorfName, claim.normalized_name AS NormalizedName,
               claim.assignment_title AS DilaTitle, office.display_name AS DilaOrganization, assignment.observed_on AS ObservedOn,
               decision.title, decision.text_id AS TextId, decision.article_id AS ArticleId, decision.excerpt, decision.locator AS JorfLocator,
               decision.context_excerpt AS ContextExcerpt, decision.context_locator AS ContextLocator,
               decision.published_on AS PublishedOn, decision.signed_on AS SignedOn,
               decision.effective_on AS EffectiveOn, decision.government_act_silent AS GovernmentActSilent
        FROM knowledge.government_identity_claim AS claim
        JOIN LATERAL read_model.nominal_decisions_by_reference(claim.reference_id, claim.normalized_name) AS subject
            ON subject.source = 'jorf' AND subject.article_id <> ''
            AND subject.text_id = split_part(claim.reference_id, '#', 1)
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.government_nominal_decision_proof
            WHERE observation_id = subject.observation_id
            LIMIT 1
        ) AS decision
        CROSS JOIN LATERAL (
            SELECT organization_id, document_id, observed_on, document_references
            FROM read_model.position
            WHERE observation_id = claim.observation_id AND person_id = claim.claimant_id
              AND source = 'dila' AND position_kind = 'administrative_assignment'
              AND assertion_kind = 'official_record' AND temporal_status = 'observed_current'
              AND observed_on IS NOT NULL AND btrim(locator) <> ''
            LIMIT 1
        ) AS assignment
        CROSS JOIN LATERAL (
            SELECT person.display_name FROM read_model.identity AS person
            JOIN ingestion.person_observation AS name ON name.observation_id = person.observation_id
            WHERE person.entity_id = claim.claimant_id AND person.source = 'dila'
              AND person.document_id = assignment.document_id
              AND btrim(name.given_name) <> '' AND btrim(name.family_name) <> ''
            LIMIT 1
        ) AS claimant
        CROSS JOIN LATERAL (
            SELECT display_name FROM read_model.identity
            WHERE entity_id = assignment.organization_id AND source = 'dila' AND document_id = assignment.document_id
            LIMIT 1
        ) AS office
        WHERE claim.normalized_name = ANY(@scopeNames)
        """;

    private const string ReadDeclarationEvidence = """
        SELECT person.entity_id AS HatvpId, mandate.observation_id AS HatvpObservationId,
               filing.observation_id AS HatvpDeclarationObservationId,
               person.normalized_name AS NormalizedName, person.display_name AS HatvpName,
               mandate.title AS HatvpTitle, organization.display_name AS HatvpOrganization,
               mandate.position_kind AS PositionKind, mandate.effective_from AS EffectiveFrom
        FROM read_model.projected_identity AS person
        CROSS JOIN LATERAL (
            SELECT declaration.observation_id, declaration.locator, declaration.external_id
            FROM read_model.declaration AS declaration
            WHERE declaration.person_id = person.entity_id AND declaration.source = 'hatvp'
              AND declaration.document_id = person.document_id
              AND declaration.declaration_kind IN ('DI', 'DIA') AND btrim(declaration.locator) <> ''
        ) AS filing
        CROSS JOIN LATERAL (
            SELECT position.* FROM read_model.projected_position AS holder
            JOIN ingestion.position_observation AS declared ON declared.observation_id = holder.observation_id
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.position AS position
                WHERE position.observation_id = holder.observation_id AND position.person_id = person.entity_id
                  AND position.assertion_kind = 'declaration'
                  AND position.effective_from IS NOT NULL AND declared.effective_from_precision = 'day'
                  AND NOT position.temporal_conflict
                  AND ((position.position_kind = 'public_mandate'
                        AND position.locator = filing.locator || '/general/organe/labelOrgane')
                    OR (position.position_kind = 'professional'
                        AND starts_with(position.locator, filing.locator || '/activProfCinqDerniereDto/items[')))
                LIMIT 1
            ) AS position
            WHERE holder.person_id = person.entity_id AND holder.source = 'hatvp'
              AND holder.document_id = person.document_id AND holder.source_record_id = filing.external_id
        ) AS mandate
        CROSS JOIN LATERAL (
            SELECT display_name FROM read_model.identity
            WHERE entity_id = mandate.organization_id AND source = 'hatvp' AND document_id = person.document_id
            LIMIT 1
        ) AS organization
        WHERE person.source = 'hatvp' AND person.kind = 'person'
        """;

    private const string ReadDeclarations = ReadDeclarationEvidence + " AND person.normalized_name = ANY(@names)";

    private const string ReadHatvpWithdrawalDeclarations = ReadDeclarationEvidence + """
         AND person.normalized_name IN (SELECT normalized_name FROM government_withdrawal_names)
        """;

    // The full typed inputs cover all plausible mandates for a dossier, including mandates that did not win a decision.
    private const string CaptureHatvpWithdrawal = """
        CREATE TEMP TABLE government_withdrawal_names ON COMMIT DROP AS
        SELECT names.normalized_name FROM (
        """ + "\n" + DossierNames + """

        ) AS names
        WHERE NOT EXISTS (
            SELECT FROM ingestion.withdrawal WHERE (source, scope, external_id) = ('hatvp', @scope, @key)
        );
        CREATE TEMP TABLE government_declarations_before_withdrawal ON COMMIT DROP AS
        """ + "\n" + ReadHatvpWithdrawalDeclarations + ";";

    private const string ChangedHatvpDeclarations = """
        WITH after_withdrawal AS MATERIALIZED (
        """ + "\n" + ReadHatvpWithdrawalDeclarations + """

        ), changed AS (
            (SELECT * FROM government_declarations_before_withdrawal EXCEPT ALL SELECT * FROM after_withdrawal)
            UNION ALL
            (SELECT * FROM after_withdrawal EXCEPT ALL SELECT * FROM government_declarations_before_withdrawal)
        )
        SELECT DISTINCT normalizedname FROM changed;
        """;

    private const string StageProofs = """
        CREATE TEMP TABLE government_evidence ON COMMIT DROP AS
        WITH evaluated AS MATERIALIZED (
            SELECT DISTINCT proof.* FROM unnest(@HatvpIds, @CanonicalIds, @JorfIds, @DilaObservations, @JorfObservations,
                @MandateObservations, @FilingObservations, @References, @OfficialReferences, @StartsOn, @UsesSignature)
            AS proof(hatvp_id, canonical_id, jorf_id, dila_observation_id, jorf_observation_id, hatvp_observation_id,
                hatvp_declaration_observation_id, reference_id, official_reference, starts_on, uses_signature)
        )
        SELECT proof.* FROM evaluated AS proof
        WHERE EXISTS (
            SELECT FROM evaluated AS competing WHERE competing.hatvp_id = proof.hatvp_id
              AND competing.canonical_id <> proof.canonical_id
        ) OR read_model.government_identity_allows_members(proof.canonical_id, proof.jorf_id, proof.hatvp_id);

        CREATE TEMP TABLE government_candidate_evidence ON COMMIT DROP AS
        SELECT canonical_id, hatvp_id, dila_observation_id, hatvp_declaration_observation_id,
               min(reference_id) AS reference_id,
               knowledge.identity_proof_fingerprint(jsonb_agg(DISTINCT item ORDER BY item)) AS proof_fingerprint
        FROM government_evidence AS proof
        CROSS JOIN LATERAL knowledge.government_identity_proof_item(
            proof.jorf_observation_id, proof.hatvp_observation_id, proof.jorf_id,
            proof.reference_id, proof.official_reference, proof.starts_on, proof.uses_signature) AS support(item)
        GROUP BY canonical_id, hatvp_id, dila_observation_id, hatvp_declaration_observation_id;
        """;

    private static readonly string ReadAffected = $"""
        WITH scoped_decisions AS MATERIALIZED (
            SELECT candidate.claimant_id, candidate.subject_id, candidate.claim_observation_id,
                   candidate.decision_observation_id, candidate.competition_scope, candidate.state
            FROM knowledge.government_identity_decision_name AS name
            JOIN knowledge.identity_candidate AS candidate USING (claim_observation_id, decision_observation_id)
            WHERE (candidate.method, candidate.rule_version) = (@Method, @Version)
              AND name.normalized_name = ANY(@scopeNames)
        ), active_candidates AS (
            SELECT claimant_id, subject_id, claim_observation_id, decision_observation_id, competition_scope
            FROM scoped_decisions
            WHERE state <> 'superseded'
        ), evaluated_candidates AS (
            SELECT canonical_id AS claimant_id, hatvp_id AS subject_id, dila_observation_id AS claim_observation_id,
                   hatvp_declaration_observation_id AS decision_observation_id, proof_fingerprint,
                   NULL::text AS competition_scope, false AS force_recheck
            FROM government_candidate_evidence
        ), recorded AS (
            SELECT proof.hatvp_id, proof.canonical_id, proof.jorf_id, proof.dila_observation_id, proof.jorf_observation_id,
                   proof.hatvp_observation_id, proof.hatvp_declaration_observation_id, proof.reference_id,
                   proof.official_reference, proof.starts_on, proof.uses_signature
            FROM knowledge.government_confirmed_decision_evidence AS proof
            WHERE EXISTS (
                SELECT FROM scoped_decisions AS decision
                WHERE (decision.claim_observation_id, decision.decision_observation_id) =
                      (proof.dila_observation_id, proof.hatvp_declaration_observation_id)
            )
        ), changed AS (
            (SELECT * FROM government_evidence EXCEPT SELECT * FROM recorded)
            UNION
            (SELECT * FROM recorded EXCEPT SELECT * FROM government_evidence)
        )
        {IdentityResolution.DocumentaryCandidateChanges}
        , decision_scope AS (
            SELECT canonical_id, hatvp_id FROM changed
            UNION
            SELECT claimant_id, subject_id FROM changed_documentary_candidates
        )
        SELECT canonical_id FROM decision_scope
        UNION
        SELECT proof.canonical_id FROM government_candidate_evidence AS proof JOIN decision_scope USING (hatvp_id)
        UNION
        SELECT decision.claimant_id FROM knowledge.identity_candidate AS decision
        JOIN decision_scope AS affected ON affected.hatvp_id = decision.subject_id
        WHERE (decision.method, decision.rule_version) = (@method, @version) AND decision.state <> 'superseded';
        """;

    private const string ReadCandidates = """
        SELECT canonical_id AS ClaimantId, hatvp_id AS SubjectId, dila_observation_id AS ClaimObservationId,
               hatvp_declaration_observation_id AS DecisionObservationId, reference_id AS ReferenceId,
               NULL::bigint AS ContradictionObservationId, proof_fingerprint AS ProofFingerprint
        FROM government_candidate_evidence
        WHERE canonical_id = ANY(@affected);
        """;

    private const string RecordProofs = """
        INSERT INTO knowledge.government_identity_decision_evidence (
            transition_id, dila_observation_id, jorf_observation_id, hatvp_observation_id,
            hatvp_declaration_observation_id, jorf_id, reference_id, official_reference, starts_on, uses_signature)
        SELECT transition.id, proof.dila_observation_id, proof.jorf_observation_id, proof.hatvp_observation_id,
            proof.hatvp_declaration_observation_id, proof.jorf_id, proof.reference_id, proof.official_reference,
            proof.starts_on, proof.uses_signature
        FROM government_evidence AS proof
        JOIN government_candidate_evidence AS candidate
            USING (canonical_id, hatvp_id, dila_observation_id, hatvp_declaration_observation_id)
        CROSS JOIN LATERAL knowledge.identity_proof_transition(@Method, @Version,
            proof.dila_observation_id, proof.hatvp_declaration_observation_id, candidate.proof_fingerprint) AS transition
        WHERE proof.canonical_id = ANY(@affected)
        ON CONFLICT DO NOTHING;
        """;
}
