using System.Text.Json;
using Demotrack.Ingestion;
using Npgsql;
using NpgsqlTypes;

namespace Demotrack.Canonical.Ingestion;

internal static class ObservationStaging
{
    public const string Create = """
        CREATE TEMP TABLE observation_stage (
            observation_id bigint NOT NULL DEFAULT nextval('ingestion.observation_id_seq'::regclass),
            external_id text PRIMARY KEY, source_record_id text NOT NULL, kind text NOT NULL, locator text NOT NULL,
            assertion_kind text NOT NULL,
            visibility text NOT NULL, observed_on date, document_references text[] NOT NULL,
            entity_key text, first_label text, second_label text, normalized_label text, normalized_name_parts text[], business_kind text,
            sector text, original_type text, former_names text[], identifiers text[], invalid_siret boolean, acronym text,
            usage_name text,
            subject_key text, object_key text, temporal_status text, effective_from date, effective_to date,
            text_id text, article_id text, excerpt text, published_on date, signed_on date,
            context_locator text, context_excerpt text, government_act_silent boolean, government_act_article_ids text[], cabinet_issuer jsonb,
            extracted_role_title text, structure_locator text, holder_citations jsonb,
            withdrawal_scopes text[], withdrawal_ids text[], carry_withdrawals boolean[], withdrawal_group text,
            withdrawal_group_member text,
            effective_from_precision text, effective_to_precision text, effective_from_raw text, effective_to_raw text,
            temporal_conflict boolean, declared_retained boolean, source_published_on date,
            provider_id text, provider_version text, filed_value text, filed_precision text,
            employer_person_key text, employer_position_key text, municipality_code text, municipality_code_locator text,
            affiliation_identity_role text, affiliation_hearing_on date, affiliation_organization_label text,
            lobbying_exercise_id bigint, lobbying_published_at timestamp, lobbying_publication_value text,
            lobbying_domains text[], lobbying_former_client boolean, lobbying_expense_band_euro text, lobbying_actions jsonb,
            prevention_reference_url text, ethics_outcome text, ethics_publication_format text, recusal_scope text, recusal_transfer_to text,
            declaration_key text, capital_percentage numeric, share_count numeric, valuation_euro numeric,
            suppressed boolean NOT NULL DEFAULT false
        ) ON COMMIT DROP
        """;

    public const string RecordStagedCollaborationWithdrawals = """
        WITH members AS (
            SELECT withdrawal_group AS group_key, withdrawal_group_member AS member_key,
                   external_id, source_record_id, withdrawal_scopes, withdrawal_ids
            FROM observation_stage
            WHERE kind = 'position' AND withdrawal_group_member IS NOT NULL
              AND starts_with(withdrawal_group, 'assemblee:collaborations:')
        ), targets AS (
            SELECT DISTINCT member.group_key, member.member_key
            FROM members AS member
            JOIN LATERAL (
                SELECT member.external_id AS external_id
                UNION ALL SELECT member.source_record_id
                UNION ALL SELECT member.member_key
                UNION ALL
                SELECT alias.external_id
                FROM unnest(member.withdrawal_scopes, member.withdrawal_ids) AS alias(scope, external_id)
                WHERE alias.scope = 'observation'
            ) AS candidate_key ON starts_with(candidate_key.external_id, 'assemblee:collaboration')
            JOIN ingestion.withdrawal AS withdrawal
                ON withdrawal.source = @Source AND withdrawal.scope = 'observation'
               AND withdrawal.external_id = candidate_key.external_id
            LEFT JOIN ingestion.withdrawal_group AS guarded
                ON guarded.source = @Source AND guarded.group_key = member.group_key
            LEFT JOIN ingestion.withdrawal AS registered
                ON registered.source = @Source AND registered.scope = 'observation'
               AND registered.external_id = member.member_key
            -- A replay must not recalculate a cohort after this member has been withdrawn.
            WHERE guarded.group_key IS NULL OR registered.external_id IS NULL
        ), normalized AS (
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT @Source, 'observation', member_key FROM targets
            ON CONFLICT DO NOTHING
        )
        INSERT INTO ingestion.withdrawal_group (source, group_key, retained_keys)
        SELECT @Source, affected.group_key, ARRAY(
            SELECT DISTINCT sibling.member_key
            FROM members AS sibling
            WHERE sibling.group_key = affected.group_key
              AND NOT EXISTS (
                  SELECT FROM targets AS target
                  WHERE target.group_key = sibling.group_key AND target.member_key = sibling.member_key
              )
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawal AS withdrawal
                  WHERE withdrawal.source = @Source AND withdrawal.scope = 'observation'
                    AND withdrawal.external_id = sibling.member_key
              )
            ORDER BY sibling.member_key
        )
        FROM (SELECT DISTINCT group_key FROM targets) AS affected
        ON CONFLICT (source, group_key) DO UPDATE
        SET retained_keys = ARRAY(
            SELECT member_key
            FROM unnest(ingestion.withdrawal_group.retained_keys) AS retained(member_key)
            WHERE member_key = ANY (EXCLUDED.retained_keys)
        );
        """;

    public const string SuppressWithdrawn = """
        UPDATE observation_stage AS stage SET suppressed = true
        FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source = @Source AND withdrawal.scope = 'observation'
          AND withdrawal.external_id IN (stage.external_id, stage.source_record_id);

        UPDATE observation_stage AS stage SET suppressed = true
        WHERE NOT stage.suppressed AND EXISTS (
            SELECT FROM unnest(stage.withdrawal_scopes, stage.withdrawal_ids) AS alias(scope, external_id)
            JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = @Source
                AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
        );

        UPDATE observation_stage AS stage SET suppressed = true
        FROM ingestion.withdrawal_group AS withdrawal
        WHERE NOT stage.suppressed AND withdrawal.source = @Source AND withdrawal.group_key = stage.withdrawal_group
          AND NOT (coalesce(stage.withdrawal_group_member, stage.external_id) = ANY (withdrawal.retained_keys));

        UPDATE observation_stage AS stage SET suppressed = true
        FROM ingestion.withdrawal AS withdrawal
        WHERE stage.kind = 'nominal_decision' AND withdrawal.source = @Source AND withdrawal.scope = 'document'
          AND withdrawal.external_id IN (stage.text_id, NULLIF(stage.article_id, ''));

        UPDATE observation_stage AS stage SET suppressed = true
        WHERE NOT stage.suppressed AND stage.source_record_id IN (
            SELECT source_record_id FROM observation_stage WHERE kind IN ('nominal_decision', 'declaration') AND suppressed
        );

        UPDATE observation_stage AS stage SET suppressed = true
        FROM observation_stage AS filing
        WHERE NOT stage.suppressed AND stage.kind = 'interest' AND filing.kind = 'declaration' AND filing.suppressed
          AND (stage.declaration_key, stage.subject_key) = (filing.external_id, filing.subject_key);

        WITH withdrawn_entities AS (
            SELECT entity_key FROM observation_stage WHERE suppressed AND entity_key IS NOT NULL
        )
        UPDATE observation_stage AS stage SET suppressed = true
        WHERE NOT stage.suppressed AND (
            stage.subject_key IN (SELECT entity_key FROM withdrawn_entities)
            OR stage.object_key IN (SELECT entity_key FROM withdrawn_entities)
        );

        UPDATE observation_stage AS stage SET suppressed = true
        WHERE NOT stage.suppressed AND stage.kind = 'position' AND (
            stage.employer_person_key IN (SELECT entity_key FROM observation_stage WHERE kind = 'person' AND suppressed)
            OR stage.employer_position_key IN (SELECT external_id FROM observation_stage WHERE kind = 'position' AND suppressed)
        )
        """;

    public const string Persist = """
        INSERT INTO ingestion.observation (
            id, batch_id, external_id, source_record_id, kind, locator, assertion_kind, visibility,
            observed_on, document_references) OVERRIDING SYSTEM VALUE
        SELECT observation_id, @id, external_id, source_record_id, kind, locator, assertion_kind, visibility, observed_on, document_references
        FROM observation_stage WHERE NOT suppressed;

        INSERT INTO ingestion.person_observation (
            observation_id, batch_id, source_entity_id, given_name, family_name, normalized_name, normalized_name_parts)
        SELECT stage.observation_id, @id, stage.entity_key, stage.first_label, stage.second_label,
               stage.normalized_label, stage.normalized_name_parts
        FROM observation_stage AS stage
        WHERE NOT stage.suppressed AND stage.kind = 'person';

        INSERT INTO ingestion.organization_observation (
            observation_id, batch_id, source_entity_id, display_name, normalized_name, organization_kind,
            sector, original_type, former_names, registry_identifiers, invalid_siret, acronym, usage_name)
        SELECT stage.observation_id, @id, stage.entity_key, stage.first_label, stage.normalized_label, stage.business_kind,
               stage.sector, stage.original_type, stage.former_names, stage.identifiers, stage.invalid_siret, stage.acronym,
               stage.usage_name
        FROM observation_stage AS stage
        WHERE NOT stage.suppressed AND stage.kind = 'organization';

        INSERT INTO ingestion.position_observation (
            observation_id, batch_id, person_key, organization_key, title, normalized_title, position_kind, temporal_status,
            effective_from, effective_to, effective_from_precision, effective_to_precision,
            effective_from_raw, effective_to_raw, temporal_conflict, declared_retained, source_published_on,
            employer_person_key, employer_position_key, municipality_code, municipality_code_locator,
            affiliation_identity_role, affiliation_hearing_on, affiliation_organization_label)
        SELECT stage.observation_id, @id, stage.subject_key, stage.object_key, stage.first_label, stage.normalized_label,
               stage.business_kind, stage.temporal_status, stage.effective_from, stage.effective_to,
               stage.effective_from_precision, stage.effective_to_precision, stage.effective_from_raw,
               stage.effective_to_raw, stage.temporal_conflict, stage.declared_retained, stage.source_published_on,
               stage.employer_person_key, stage.employer_position_key, stage.municipality_code, stage.municipality_code_locator,
               stage.affiliation_identity_role, stage.affiliation_hearing_on, stage.affiliation_organization_label
        FROM observation_stage AS stage
        WHERE NOT stage.suppressed AND stage.kind = 'position';

        INSERT INTO ingestion.relationship_observation (
            observation_id, batch_id, subject_key, object_key, relationship_type)
        SELECT stage.observation_id, @id, stage.subject_key, stage.object_key, stage.business_kind
        FROM observation_stage AS stage
        WHERE NOT stage.suppressed AND stage.kind = 'relationship';

        INSERT INTO ingestion.nominal_decision_observation (
            observation_id, batch_id, person_key, decision_kind, text_id, article_id, title, excerpt, published_on,
            signed_on, effective_on, context_locator, context_excerpt, government_act_silent, government_act_article_ids,
            cabinet_issuer, extracted_role_title)
        SELECT stage.observation_id, @id, stage.subject_key, stage.business_kind, stage.text_id, stage.article_id,
               stage.first_label, stage.excerpt, stage.published_on, stage.signed_on, stage.effective_from,
               stage.context_locator, stage.context_excerpt, coalesce(stage.government_act_silent, false),
               coalesce(stage.government_act_article_ids, '{}'::text[]), stage.cabinet_issuer, stage.extracted_role_title
        FROM observation_stage AS stage
        WHERE NOT stage.suppressed AND stage.kind = 'nominal_decision';

        INSERT INTO ingestion.declaration_observation (
            observation_id, batch_id, person_key, provider_id, provider_version, declaration_kind, filed_value, filed_precision)
        SELECT stage.observation_id, @id, stage.subject_key, stage.provider_id, stage.provider_version, stage.business_kind,
               stage.filed_value, stage.filed_precision
        FROM observation_stage AS stage
        WHERE NOT stage.suppressed AND stage.kind = 'declaration';

        INSERT INTO ingestion.official_holder_attestation (
            observation_id, batch_id, text_id, article_id, normalized_name, authority_role, signed_on,
            article_excerpt, signature_excerpt, signature_locator, structure_locator, citations)
        SELECT observation_id, @id, text_id, article_id, normalized_label, first_label, signed_on, excerpt,
               context_excerpt, context_locator, structure_locator, holder_citations
        FROM observation_stage WHERE NOT suppressed AND kind = 'official_holder_attestation';

        INSERT INTO ingestion.interest_observation (
            observation_id, batch_id, person_key, declaration_observation_id, interest_kind, issuer_name,
            capital_percentage, share_count, valuation_euro)
        SELECT stage.observation_id, @id, stage.subject_key, filing.observation_id, stage.business_kind, stage.first_label,
               stage.capital_percentage, stage.share_count, stage.valuation_euro
        FROM observation_stage AS stage
        LEFT JOIN observation_stage AS filing ON filing.kind = 'declaration' AND NOT filing.suppressed
            AND (filing.external_id, filing.subject_key) = (stage.declaration_key, stage.subject_key)
        WHERE NOT stage.suppressed AND stage.kind = 'interest';

        INSERT INTO ingestion.lobbying_exercise_observation (
            observation_id, batch_id, organization_key, exercise_id, starts_on, ends_on, published_at, publication_value,
            expense_band_euro)
        SELECT observation_id, @id, subject_key, lobbying_exercise_id, effective_from, effective_to,
               lobbying_published_at, lobbying_publication_value, lobbying_expense_band_euro
        FROM observation_stage WHERE NOT suppressed AND kind = 'lobbying_exercise';

        INSERT INTO ingestion.lobbying_activity_observation (
            observation_id, batch_id, organization_key, exercise_id, activity_id, subject, domains,
            published_at, publication_value, search_text)
        SELECT observation_id, @id, subject_key, lobbying_exercise_id, second_label, first_label, lobbying_domains,
               lobbying_published_at, lobbying_publication_value, normalized_label
        FROM observation_stage WHERE NOT suppressed AND kind = 'lobbying_activity';

        INSERT INTO ingestion.lobbying_action_detail (
            activity_observation_id, ordinal, locator, types, decision_types, public_official_categories)
        SELECT stage.observation_id, action.ordinal, detail.locator, detail.types, detail."decisionTypes",
               detail."publicOfficialCategories"
        FROM observation_stage AS stage
        CROSS JOIN LATERAL jsonb_array_elements(stage.lobbying_actions) WITH ORDINALITY AS action(value, ordinal)
        CROSS JOIN LATERAL jsonb_to_record(action.value) AS detail(
            locator text, types text[], "decisionTypes" text[], "publicOfficialCategories" text[])
        WHERE NOT stage.suppressed AND stage.kind = 'lobbying_activity';

        INSERT INTO ingestion.lobbying_client_observation (
            observation_id, batch_id, organization_key, identifier_type, identifier, client_name, is_former, search_text)
        SELECT observation_id, @id, subject_key, original_type, second_label, first_label, lobbying_former_client,
               normalized_label
        FROM observation_stage WHERE NOT suppressed AND kind = 'lobbying_client';

        INSERT INTO ingestion.ethics_opinion_observation (
            observation_id, batch_id, opinion_number, opinion_on, category, outcome, reference_url, normalized_subject_name, publication_format)
        SELECT observation_id, @id, second_label, observed_on, first_label, ethics_outcome, prevention_reference_url,
               normalized_label, ethics_publication_format
        FROM observation_stage WHERE NOT suppressed AND kind = 'ethics_opinion';

        INSERT INTO ingestion.recusal_observation (
            observation_id, batch_id, act_number, role, signed_on, effective_on, scope, transfer_to, excerpt, reference_url)
        SELECT observation_id, @id, second_label, first_label, signed_on, effective_from, recusal_scope,
               recusal_transfer_to, excerpt, prevention_reference_url
        FROM observation_stage WHERE NOT suppressed AND kind = 'recusal';

        SELECT count(*)::integer FROM observation_stage WHERE NOT suppressed
        """;

    public const string PersistWithdrawalKeys = """
        INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id, carry_forward)
        SELECT stage.observation_id, alias.scope, alias.external_id, alias.carry_forward
        FROM observation_stage AS stage
        CROSS JOIN LATERAL unnest(stage.withdrawal_scopes, stage.withdrawal_ids, stage.carry_withdrawals)
            AS alias(scope, external_id, carry_forward)
        WHERE NOT stage.suppressed;

        INSERT INTO ingestion.observation_exclusion_group (observation_id, group_key, member_key)
        SELECT stage.observation_id, stage.withdrawal_group, stage.withdrawal_group_member
        FROM observation_stage AS stage
        WHERE NOT stage.suppressed AND stage.withdrawal_group IS NOT NULL
        """;

    public static string Kind(Observation observation) => observation switch
    {
        PersonObservation => "person",
        OrganizationObservation => "organization",
        PositionObservation => "position",
        RelationshipObservation => "relationship",
        NominalDecisionObservation => "nominal_decision",
        OfficialHolderAttestationObservation => "official_holder_attestation",
        DeclarationObservation => "declaration",
        InterestObservation => "interest",
        LobbyingExerciseObservation => "lobbying_exercise",
        LobbyingActivityObservation => "lobbying_activity",
        LobbyingClientObservation => "lobbying_client",
        EthicsOpinionObservation => "ethics_opinion",
        RecusalObservation => "recusal",
        WikidataClaimObservation => "wikidata_claim",
        AdministrativeDocumentObservation => "administrative_document",
        AdministrativeAssertionObservation => "administrative_assertion",
        RegistryUnitObservation => "registry_unit",
        RegistryMandateObservation => "registry_mandate",
        _ => throw new ArgumentOutOfRangeException(nameof(observation))
    };

    public static async Task CopyAsync(
        NpgsqlConnection connection, IReadOnlyList<Observation> observations, CancellationToken cancellationToken)
    {
        await using var import = await connection.BeginBinaryImportAsync(
            """
            COPY observation_stage (
                external_id, source_record_id, kind, locator, assertion_kind, visibility, observed_on, document_references,
                entity_key, first_label, second_label, normalized_label, normalized_name_parts, business_kind, sector, original_type,
                former_names, identifiers, invalid_siret, acronym, usage_name, subject_key, object_key, temporal_status,
                effective_from, effective_to, text_id, article_id, excerpt, published_on, signed_on,
                context_locator, context_excerpt, government_act_silent, government_act_article_ids, cabinet_issuer,
                extracted_role_title, structure_locator, holder_citations,
                withdrawal_scopes, withdrawal_ids, carry_withdrawals, withdrawal_group, withdrawal_group_member,
                effective_from_precision, effective_to_precision, effective_from_raw, effective_to_raw,
                temporal_conflict, declared_retained, source_published_on, provider_id, provider_version, filed_value, filed_precision,
                employer_person_key, employer_position_key, municipality_code, municipality_code_locator,
                affiliation_identity_role, affiliation_hearing_on, affiliation_organization_label,
                lobbying_exercise_id, lobbying_published_at,
                lobbying_publication_value, lobbying_domains, lobbying_former_client, lobbying_expense_band_euro, lobbying_actions,
                prevention_reference_url, ethics_outcome, ethics_publication_format, recusal_scope, recusal_transfer_to,
                declaration_key, capital_percentage, share_count, valuation_euro)
            FROM STDIN (FORMAT BINARY)
            """, cancellationToken);

        foreach (var observation in observations)
        {
            var evidence = observation.Evidence;
            var attributes = Attributes.From(observation);
            var organization = observation as OrganizationObservation;
            var opinion = observation as EthicsOpinionObservation;
            var recusal = observation as RecusalObservation;
            await import.StartRowAsync(cancellationToken);
            await WriteTextAsync(evidence.ExternalId);
            await WriteTextAsync(evidence.SourceRecordId ?? evidence.ExternalId);
            await WriteTextAsync(Kind(observation));
            await WriteTextAsync(evidence.Locator);
            await WriteTextAsync(evidence.AssertionKind);
            await WriteTextAsync(evidence.IsPublic ? "public" : "restricted");
            await WriteDateAsync(opinion?.OpinionOn ?? evidence.ObservedOn);
            await WriteListAsync(evidence.References);
            await WriteTextAsync(attributes.EntityKey);
            await WriteTextAsync(attributes.FirstLabel);
            await WriteTextAsync(attributes.SecondLabel);
            await WriteTextAsync(attributes.NormalizedLabel);
            await WriteListAsync(observation is PersonObservation person
                ? [ObservationNames.Normalize(person.GivenName), ObservationNames.Normalize(person.FamilyName)]
                : null);
            await WriteTextAsync(attributes.BusinessKind);
            await WriteTextAsync(attributes.Sector);
            await WriteTextAsync(attributes.OriginalType);
            await WriteListAsync(attributes.FormerNames);
            await WriteListAsync(attributes.Identifiers);
            await WriteBooleanAsync(attributes.InvalidSiret);
            await WriteTextAsync(organization?.Acronym);
            await WriteTextAsync(organization?.UsageName);
            await WriteTextAsync(attributes.SubjectKey);
            await WriteTextAsync(attributes.ObjectKey);
            await WriteTextAsync(attributes.TemporalStatus);
            await WriteDateAsync(attributes.EffectiveFrom);
            await WriteDateAsync(attributes.EffectiveTo);
            var decision = observation as NominalDecisionObservation;
            var attestation = observation as OfficialHolderAttestationObservation;
            await WriteTextAsync(decision?.TextId ?? attestation?.TextId);
            await WriteTextAsync(decision?.ArticleId ?? attestation?.ArticleId);
            await WriteTextAsync(decision?.Excerpt ?? attestation?.ArticleExcerpt ?? recusal?.Excerpt);
            await WriteDateAsync(decision?.PublishedOn);
            await WriteDateAsync(decision?.SignedOn ?? attestation?.SignedOn ?? recusal?.SignedOn);
            await WriteTextAsync(decision?.ContextLocator ?? attestation?.SignatureLocator);
            await WriteTextAsync(decision?.ContextExcerpt ?? attestation?.SignatureExcerpt);
            await WriteBooleanAsync(decision?.GovernmentActSilent);
            var governmentActArticleIds = decision?.GovernmentActArticleIds;
            if (decision is not null && governmentActArticleIds is { Count: > 0 } &&
                (!decision.GovernmentActSilent || !governmentActArticleIds.Contains(decision.ArticleId, StringComparer.Ordinal) ||
                    governmentActArticleIds.Any(id => !JorfConnector.IsArticleId(id))))
            {
                throw new InvalidDataException("La preuve JORF du silence du décret ne correspond pas à ses articles.");
            }
            await WriteListAsync(governmentActArticleIds);
            if (decision?.CabinetIssuer is { } cabinetIssuer)
                await import.WriteAsync(JsonSerializer.Serialize(cabinetIssuer, JsonSerializerOptions.Web),
                    NpgsqlDbType.Jsonb, cancellationToken);
            else
                await import.WriteNullAsync(cancellationToken);
            await WriteTextAsync(decision?.ExtractedRoleTitle?.Replace("\0", "\\u0000", StringComparison.Ordinal));
            await WriteTextAsync(attestation?.StructureLocator);
            if (attestation is not null)
                await import.WriteAsync(JsonSerializer.Serialize(attestation.Citations, JsonSerializerOptions.Web),
                    NpgsqlDbType.Jsonb, cancellationToken);
            else
                await import.WriteNullAsync(cancellationToken);
            var withdrawalKeys = evidence.WithdrawalKeys?.GroupBy(key => (key.Scope, key.Key))
                .Select(group => group.MaxBy(key => key.CarryForward)!).ToArray();
            await WriteListAsync(withdrawalKeys?.Select(key => key.Scope).ToArray());
            await WriteListAsync(withdrawalKeys?.Select(key => key.Key).ToArray());
            if (withdrawalKeys is null)
            {
                await import.WriteNullAsync(cancellationToken);
            }
            else
            {
                await import.WriteAsync(withdrawalKeys.Select(key => key.CarryForward).ToArray(),
                    NpgsqlDbType.Array | NpgsqlDbType.Boolean, cancellationToken);
            }
            await WriteTextAsync(evidence.WithdrawalGroup);
            await WriteTextAsync(evidence.WithdrawalGroupMember);
            var position = observation as PositionObservation;
            await WriteTextAsync(position?.EffectiveFromPrecision);
            await WriteTextAsync(position?.EffectiveToPrecision);
            await WriteTextAsync(position?.EffectiveFromRaw);
            await WriteTextAsync(position?.EffectiveToRaw);
            await WriteBooleanAsync(position?.TemporalConflict);
            await WriteBooleanAsync(position?.DeclaredRetained);
            await WriteDateAsync(position?.SourcePublishedOn);
            var declaration = observation as DeclarationObservation;
            await WriteTextAsync(declaration?.ProviderId);
            await WriteTextAsync(declaration?.ProviderVersion);
            await WriteTextAsync(declaration?.FiledValue);
            await WriteTextAsync(declaration?.FiledPrecision);
            await WriteTextAsync(position?.EmployerPersonKey);
            await WriteTextAsync(position?.EmployerPositionKey);
            await WriteTextAsync(position?.MunicipalityCode);
            await WriteTextAsync(position?.MunicipalityCodeLocator);
            await WriteTextAsync(position?.AffiliationIdentityRole switch
            {
                AffiliationIdentityRole.Reference => "reference",
                AffiliationIdentityRole.Mention => "mention",
                null => null,
                _ => throw new ArgumentOutOfRangeException(nameof(PositionObservation.AffiliationIdentityRole))
            });
            await WriteDateAsync(position?.AffiliationHearingOn);
            await WriteTextAsync(position?.AffiliationOrganizationLabel);
            var exercise = observation as LobbyingExerciseObservation;
            var lobbyingActivity = observation as LobbyingActivityObservation;
            if ((exercise?.ExerciseId ?? lobbyingActivity?.ExerciseId) is { } exerciseId)
                await import.WriteAsync(exerciseId, NpgsqlDbType.Bigint, cancellationToken);
            else
                await import.WriteNullAsync(cancellationToken);
            if ((exercise?.PublishedAt ?? lobbyingActivity?.PublishedAt) is { } publishedAt)
                await import.WriteAsync(publishedAt, NpgsqlDbType.Timestamp, cancellationToken);
            else
                await import.WriteNullAsync(cancellationToken);
            await WriteTextAsync(exercise?.PublicationValue ?? lobbyingActivity?.PublicationValue);
            await WriteListAsync(lobbyingActivity?.Domains);
            await WriteBooleanAsync((observation as LobbyingClientObservation)?.IsFormer);
            await WriteTextAsync(exercise?.ExpenseBandEuro);
            if (lobbyingActivity is { Actions.Length: > 0 })
                await import.WriteAsync(JsonSerializer.Serialize(lobbyingActivity.Actions, JsonSerializerOptions.Web),
                    NpgsqlDbType.Jsonb, cancellationToken);
            else
                await import.WriteNullAsync(cancellationToken);
            await WriteTextAsync(opinion?.ReferenceUrl ?? recusal?.ReferenceUrl);
            await WriteTextAsync(opinion?.Outcome);
            await WriteTextAsync(opinion?.PublicationFormat);
            await WriteTextAsync(recusal?.Scope);
            await WriteTextAsync(recusal?.TransferTo);
            var interest = observation as InterestObservation;
            await WriteTextAsync(interest?.DeclarationKey);
            await WriteNumericAsync(interest?.CapitalPercentage);
            await WriteNumericAsync(interest?.ShareCount);
            await WriteNumericAsync(interest?.ValuationEuro);
        }

        await import.CompleteAsync(cancellationToken);

        Task WriteTextAsync(string? value) => value is null
            ? import.WriteNullAsync(cancellationToken)
            : import.WriteAsync(value, NpgsqlDbType.Text, cancellationToken);

        Task WriteDateAsync(DateOnly? value) => value is null
            ? import.WriteNullAsync(cancellationToken)
            : import.WriteAsync(value.Value, NpgsqlDbType.Date, cancellationToken);

        Task WriteBooleanAsync(bool? value) => value is null
            ? import.WriteNullAsync(cancellationToken)
            : import.WriteAsync(value.Value, NpgsqlDbType.Boolean, cancellationToken);

        Task WriteNumericAsync(decimal? value) => value is null
            ? import.WriteNullAsync(cancellationToken)
            : import.WriteAsync(value.Value, NpgsqlDbType.Numeric, cancellationToken);

        Task WriteListAsync(IReadOnlyList<string>? values) => values is null
            ? import.WriteNullAsync(cancellationToken)
            : import.WriteAsync(values as string[] ?? values.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, cancellationToken);
    }

    private sealed record Attributes(
        string? EntityKey = null, string? FirstLabel = null, string? SecondLabel = null, string? NormalizedLabel = null,
        string? BusinessKind = null, string? Sector = null, string? OriginalType = null,
        string[]? FormerNames = null, string[]? Identifiers = null, string? SubjectKey = null, string? ObjectKey = null,
        string? TemporalStatus = null, DateOnly? EffectiveFrom = null, DateOnly? EffectiveTo = null, bool? InvalidSiret = null)
    {
        public static Attributes From(Observation observation) => observation switch
        {
            PersonObservation person => new Attributes(person.SourceEntityId, person.GivenName, person.FamilyName,
                ObservationNames.Normalize($"{person.GivenName} {person.FamilyName}")),
            OrganizationObservation organization => new Attributes(organization.SourceEntityId, organization.DisplayName,
                NormalizedLabel: ObservationNames.Normalize(organization.DisplayName), BusinessKind: organization.OrganizationKind,
                Sector: organization.Sector, OriginalType: organization.OriginalType, FormerNames: organization.FormerNames,
                Identifiers: organization.RegistryIdentifiers, InvalidSiret: organization.InvalidSiret),
            PositionObservation position => new Attributes(FirstLabel: position.Title,
                NormalizedLabel: ObservationNames.Normalize(position.Title), BusinessKind: position.PositionKind,
                SubjectKey: position.PersonKey, ObjectKey: position.OrganizationKey, TemporalStatus: position.TemporalStatus,
                EffectiveFrom: position.EffectiveFrom, EffectiveTo: position.EffectiveTo),
            RelationshipObservation relationship => new Attributes(BusinessKind: relationship.RelationshipType,
                SubjectKey: relationship.SubjectKey, ObjectKey: relationship.ObjectKey),
            NominalDecisionObservation decision => new Attributes(FirstLabel: decision.Title, BusinessKind: decision.DecisionKind,
                SubjectKey: decision.PersonKey, EffectiveFrom: decision.EffectiveOn),
            OfficialHolderAttestationObservation attestation => new Attributes(FirstLabel: attestation.AuthorityRole,
                NormalizedLabel: ObservationNames.Normalize(attestation.PersonName)),
            DeclarationObservation declaration => new Attributes(BusinessKind: declaration.DeclarationKind,
                SubjectKey: declaration.PersonKey),
            InterestObservation interest => new Attributes(FirstLabel: interest.IssuerName, BusinessKind: interest.InterestKind,
                SubjectKey: interest.PersonKey),
            LobbyingExerciseObservation exercise => new Attributes(SubjectKey: exercise.OrganizationKey,
                EffectiveFrom: exercise.StartsOn, EffectiveTo: exercise.EndsOn),
            LobbyingActivityObservation activity => new Attributes(FirstLabel: activity.Subject, SecondLabel: activity.ActivityId,
                NormalizedLabel: ObservationNames.Normalize($"{activity.Subject} {string.Join(' ', activity.Domains)}"),
                SubjectKey: activity.OrganizationKey),
            LobbyingClientObservation client => new Attributes(FirstLabel: client.Name, SecondLabel: client.Identifier,
                NormalizedLabel: ObservationNames.Normalize($"{client.Name} {client.Identifier}"),
                OriginalType: client.IdentifierType, SubjectKey: client.OrganizationKey),
            EthicsOpinionObservation opinion => new Attributes(FirstLabel: opinion.Category, SecondLabel: opinion.Number,
                NormalizedLabel: opinion.NormalizedSubjectName),
            RecusalObservation recusal => new Attributes(FirstLabel: recusal.Role, SecondLabel: recusal.ActNumber,
                EffectiveFrom: recusal.EffectiveOn),
            DocumentaryReviewObservation => new Attributes(),
            _ => throw new ArgumentOutOfRangeException(nameof(observation))
        };
    }
}
