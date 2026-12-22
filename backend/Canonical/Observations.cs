using System.Globalization;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed record ObservationDocument(
    string ExternalId, string Version, string Producer, string Title, string Url, string License,
    DateTimeOffset CollectedAt, DateOnly? PublishedOn, string Sha256, DateTimeOffset? ProviderUpdatedAt = null)
{
    public string[] WithdrawalAliases { get; init; } = [];
    public string? PublicKey { get; init; }
}

internal sealed record ObservationSnapshot(
    string Source, ObservationDocument Document, IReadOnlyList<Observation> Observations,
    int Received, int Rejected, IReadOnlyDictionary<string, int> MinimumCoverage)
{
    public const int ContractVersion = 1;
    public LegalUnitCheck? RegisterCheck { get; init; }
    // Only mappings that keep record keys, kinds and locators compatible
    // may use the same reference format for identical bytes.
    public string? ReferenceFormat { get; init; }
    public bool ReviewOnly { get; init; }
    public bool Overlapping { get; init; }
    public bool TrackDocumentCorrections { get; init; }
    // A complete directory can replace its current roster without retracting
    // previously attested episodes. A correction can also change the record key.
    public bool RetainPositionHistory { get; init; }
    public PositionCorrection[] Corrections { get; init; } = [];
    public Guid? SupplementOf { get; init; }
    public IReadOnlySet<string>? ChangedDocuments { get; init; }
    public IReadOnlyList<AssignmentProof> AssignmentProofs { get; init; } = [];
    public IReadOnlyDictionary<string, int>? RetainedCoverage { get; init; }

    // Each fact follows the proofs of its participants, including across SQL writes.
    public IEnumerable<Observation> WithParticipantProofs()
    {
        var people = Observations.OfType<PersonObservation>().ToDictionary(p => p.SourceEntityId, p => p.Evidence);
        var offices = Observations.OfType<OrganizationObservation>().ToDictionary(o => o.SourceEntityId, o => o.Evidence);
        foreach (var item in Observations.Where(o => o is PersonObservation or OrganizationObservation))
            yield return item;

        foreach (var item in Observations.Where(o => o is not (PersonObservation or OrganizationObservation)))
        {
            var proof = item.Evidence;
            ObservationEvidence?[] parties = item switch
            {
                NominalDecisionObservation decision => [people[decision.PersonKey]],
                PositionObservation position => [people[position.PersonKey],
                    position.OrganizationKey is { } org ? offices[org] : null,
                    position.EmployerPersonKey is { } employer ? people[employer] : null],
                RelationshipObservation link => [offices[link.SubjectKey], offices[link.ObjectKey]],
                _ => []
            };
            var aliases = new HashSet<string>(proof.WithdrawalAliases ?? []);
            var documents = new HashSet<string>(proof.DocumentAliases ?? []);
            if (item is OfficialHolderAttestationObservation attestation)
            {
                documents.Add(attestation.TextId);
                documents.Add(attestation.ArticleId);
            }
            if (item is NominalDecisionObservation { IdentifierAuthority: not null } act)
            {
                documents.Add(act.TextId);
                documents.Add(act.ArticleId);
            }
            foreach (var party in parties.OfType<ObservationEvidence>())
            {
                aliases.Add(party.ExternalId);
                aliases.Add(party.SourceRecordId ?? party.ExternalId);
                aliases.UnionWith(party.WithdrawalAliases ?? []);
                documents.UnionWith(party.DocumentAliases ?? []);
            }
            aliases.Remove(proof.ExternalId);
            aliases.Remove(proof.SourceRecordId ?? proof.ExternalId);
            yield return item with { Evidence = proof with { WithdrawalAliases = [.. aliases], DocumentAliases = [.. documents] } };
        }
    }
}

// The mapper verifies the holder and office against the source before issuing
// the key. An institution, when stated, still needs independent evidence.
internal sealed record AssignmentProof(string ExternalId, int Version, string Office, string[] References,
    string? Institution = null, string? RecordUrl = null);

internal sealed record PositionCorrection(string Source, string DocumentSha256, string ObsoleteKey,
    string ReplacementKey, string Reference);

internal sealed record CapturedStatement(Ingestion.DocumentApproval Approval, string[] References,
    Ingestion.RawCitation[] Citations);

internal sealed record ObservationEvidence(
    string ExternalId, string Locator, string AssertionKind, DateOnly? ObservedOn,
    IReadOnlyList<string> References, bool IsPublic = true, string? SourceRecordId = null,
    CapturedStatement? Capture = null, string[]? WithdrawalAliases = null, string? WithdrawalGroup = null,
    string? WithdrawalMember = null, string[]? MemberAliases = null,
    string[]? DocumentAliases = null, string? CarryWithdrawal = null);

// The authority qualifies the act, independently of who publishes its proof.
internal sealed record ActIdentifier(string Authority, string Number, DateOnly IssuedOn)
{
    internal string Key => !string.IsNullOrWhiteSpace(Authority) && !Authority.Contains(':') &&
        !string.IsNullOrWhiteSpace(Number) && IssuedOn != default
        ? FormattableString.Invariant($"{Authority}:{Number}:{IssuedOn:yyyy-MM-dd}")
        : throw new InvalidDataException("Un acte exige une autorité, un identifiant et une date.");
}

internal sealed record NamedAct(ActIdentifier Act, string Capacity, IReadOnlyList<ActIdentifier> Citations,
    bool RequiresRegistration = false);

internal sealed record ActRegistration(ActIdentifier Act, string Url);

internal abstract record Observation(ObservationEvidence Evidence)
{
    internal ActRegistration? Registration { get; init; }
}

// A structured source attribute for internal disambiguation only. The public
// evidence locator and the identity key never contain the date.
internal sealed record PersonBirthDate(DateOnly Value, string Precision, string Locator)
{
    internal static bool Compatible(DateTime? first, string? firstPrecision, DateTime? second, string? secondPrecision)
    {
        if (first is not { } left || second is not { } right)
            return true;
        if (left.Year != right.Year)
            return false;
        if (firstPrecision == "year" || secondPrecision == "year")
            return true;
        return left.Month == right.Month &&
            (firstPrecision == "month" || secondPrecision == "month" || left.Day == right.Day);
    }

    internal static PersonBirthDate? ParseIso(string? raw, string locator)
    {
        if (raw is null)
            return null;
        var (format, precision) = raw.Length switch
        {
            4 => ("yyyy", "year"),
            7 => ("yyyy-MM", "month"),
            _ => ("yyyy-MM-dd", "day")
        };
        return DateOnly.TryParseExact(raw, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? new PersonBirthDate(value, precision, locator)
            : null;
    }

    public override string ToString() => nameof(PersonBirthDate);
}

// The dossier cited by a register can belong to a different authority.
internal sealed record FilingReference(string Authority, string Url, string Locator);

// A registration is scoped to the issuing authority. Any publication can
// reproduce the identifier. Only a register can attest the primary record.
internal record RegisterEntry(string Authority, string Identifier, bool IsPrimary);
internal sealed record PersonRegistration(string Authority, string Identifier, bool IsPrimary, FilingReference? Dossier = null)
    : RegisterEntry(Authority, Identifier, IsPrimary);

// A name cited in the staff list relies on the referenced position and
// the holder's mandate. It must not be published as a stand-alone record.
internal sealed record PersonObservation(
    ObservationEvidence Evidence, string SourceEntityId, string GivenName, string FamilyName,
    string? CoverageKind = null, PersonRegistration? OfficialId = null,
    NamedAct? NamedAct = null, string? MentionPositionKey = null,
    [property: System.Text.Json.Serialization.JsonIgnore] PersonBirthDate? BirthDate = null) : Observation(Evidence)
{
    // An actor identifier may be original even when the civil status is copied.
    internal AttestationOrigin? BirthOrigin { get; init; }
}

internal sealed record EthicsOpinionObservation(
    ObservationEvidence Evidence, string Number, DateOnly OpinionOn, string Category,
    string? Outcome, string ReferenceUrl, string? NormalizedSubjectName, string? PublicationFormat) : Observation(Evidence);

internal sealed record DeclarationObservation(
    ObservationEvidence Evidence, string PersonKey, string ProviderId, string ProviderVersion, string DeclarationKind,
    string? FiledValue, string? FiledPrecision, string? FilingAuthority = null) : Observation(Evidence);

internal sealed record InterestObservation(
    ObservationEvidence Evidence, string PersonKey, string IssuerName, decimal? CapitalPercentage,
    decimal? ShareCount, decimal? ValuationEuro) : Observation(Evidence);

internal sealed record InstitutionalAttachmentObservation(
    ObservationEvidence Evidence, string OfficeKey, string? AlternateKey, string OfficeName,
    string? ParentKey, string? Institution, DateOnly? UpdatedOn = null) : Observation(Evidence);

// AppointmentRoles carries the two complete offices attested together by this
// article and signature. A display title alone does not establish that mapping.
internal sealed record OfficialHolderAttestationObservation(
    ObservationEvidence Evidence, string IdentifierAuthority, string TextId, string ArticleId, string PersonName,
    string AuthorityRole, DateOnly SignedOn, string Title, string Excerpt, string SignatureExcerpt,
    string SignatureLocator, string StructureLocator, OfficialDecisionCitation[] Citations,
    string[]? AppointmentRoles = null) : Observation(Evidence)
{
    // Independent editions preserve earlier signatures when a later collection omits them.
    internal void Validate(ObservationSnapshot edition)
    {
        if (!edition.Overlapping || edition.Document.PublishedOn is null || Evidence.ObservedOn is null ||
            SignedOn == default || string.IsNullOrWhiteSpace(IdentifierAuthority) ||
            string.IsNullOrWhiteSpace(Evidence.Locator) || Evidence.References.Count == 0 ||
            Evidence.References.Any(string.IsNullOrWhiteSpace) || Citations is not { Length: > 0 } ||
            Citations.Any(c => c.SignedAt == default || string.IsNullOrWhiteSpace(c.TextId) || string.IsNullOrWhiteSpace(c.Locator)))
            throw new InvalidDataException("Une attestation exige une édition indépendante datée et des preuves référencées.");
        if (AppointmentRoles is { } roles && (roles.Length != 2 || roles.Any(string.IsNullOrWhiteSpace) ||
            string.Equals(roles[0], roles[1], StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Une attribution composée exige deux fonctions distinctes et attestées.");
    }
}

// A document and the acts it cites share the same identifier authority.
internal sealed record OfficialDecisionCitation(string TextId, DateOnly SignedAt, string Locator);

internal enum GovernmentCapacity { Member, Head }

internal sealed record NominalDecisionObservation(
    ObservationEvidence Evidence, string PersonKey, string DecisionKind, string TextId, string ArticleId,
    string Title, string Excerpt, DateOnly PublishedOn, DateOnly? SignedOn = null, DateOnly? EffectiveOn = null,
    string? ContextLocator = null, string? ContextExcerpt = null, string? Nor = null,
    string? ExtractedRoleTitle = null, string? GovernmentRole = null,
    System.Text.Json.JsonElement? CabinetIssuer = null, string? IdentifierAuthority = null,
    GovernmentCapacity? Capacity = null) : Observation(Evidence);

// Set only by a mapping that has verified the legal unit and the issuing register.
internal enum SirenEvidence { Register, Attestation }

// A scoped check can also report a restriction without naming the unit.
internal sealed record LegalUnitCheck(string Siren, string Outcome, string? LegalForm = null,
    string? ActivityCode = null, string? AdministrativeState = null, DateOnly? CreatedOn = null,
    DateOnly? ClosedOn = null, string? HeadquartersSiret = null);

internal sealed record OrganizationObservation(
    ObservationEvidence Evidence, string SourceEntityId, string DisplayName, string OrganizationKind,
    string Sector, string? OriginalType, string[] FormerNames, string[] RegistryIdentifiers, bool? InvalidSiret = null,
    SirenEvidence? SirenEvidence = null, string? Acronym = null, string? Mission = null, string? Website = null,
    string? UsageName = null, string[]? LobbyingSectors = null, string[]? LobbyingCategories = null, string[]? LobbyingLocators = null,
    bool RegistryAuthority = false, RegisterEntry? OfficialId = null)
    : Observation(Evidence)
{
    internal OrganizationPresence? Presence { get; init; }
    internal AttestationOrigin? IdentifierOrigin { get; init; }
}

internal sealed record LobbyingExerciseObservation(
    ObservationEvidence Evidence, string OrganizationKey, long ExerciseId, DateOnly StartsOn, DateOnly EndsOn,
    DateTime? PublishedAt, string? PublicationValue, string? ExpenseBandEuro) : Observation(Evidence);

internal sealed record LobbyingActivityObservation(
    ObservationEvidence Evidence, string OrganizationKey, long ExerciseId, string ActivityId, string Subject,
    string[] Domains, DateTime? PublishedAt, string? PublicationValue, LobbyingActionDetails[] Actions) : Observation(Evidence);

internal sealed record LobbyingActionDetails(
    string[] Types, string[] PublicOfficialCategories, string[] DecisionTypes, string[] Beneficiaries, string Locator);

internal sealed record LobbyingClientObservation(
    ObservationEvidence Evidence, string OrganizationKey, string IdentifierType, string Identifier,
    string Name, bool? IsFormer, DateTime? AddedAt, DateTime? DeactivatedAt, DateOnly? CeasedOn) : Observation(Evidence)
{
    internal AttestationOrigin? IdentifierOrigin { get; init; }
}

internal sealed record RelationshipObservation(
    ObservationEvidence Evidence, string SubjectKey, string ObjectKey, string RelationshipType) : Observation(Evidence);

// Only an independently verified, day-precise mandate carries these matching keys.
internal enum MandateBasis { Appointment, Register, Exercise }

internal sealed record MandateEvidence(MandateBasis Basis, string Role, string[] Authorities);

// An attested mandate interval is separate from the function it contextualizes.
internal sealed record AttestedPeriod(DateOnly? StartsOn, DateOnly? EndsOn, string? StartRaw, string? EndRaw,
    string? StartPrecision, string? EndPrecision, string? StartLocator, string? EndLocator)
{
    internal static AttestedPeriod? FromJson(string? value) => value is null ? null :
        JsonSerializer.Deserialize<AttestedPeriod>(value, JsonSerializerOptions.Web);
}

internal sealed record PositionObservation(
    ObservationEvidence Evidence, string PersonKey, string? OrganizationKey, string Title,
    string PositionKind, string TemporalStatus, DateOnly? EffectiveFrom = null, DateOnly? EffectiveTo = null,
    MandateEvidence? Mandate = null, string? EffectiveFromPrecision = null, string? EffectiveToPrecision = null,
    bool AffiliationReference = false, DateOnly? SourcePublishedOn = null,
    string? EmployerPersonKey = null, string? EmployerPositionKey = null,
    bool TemporalConflict = false, DateOnly? ElectedAt = null, string? SourceStatus = null,
    string? EffectiveFromRaw = null, string? EffectiveToRaw = null, bool? DeclaredRetained = null,
    string? MunicipalityCode = null, string? MunicipalityCodeLocator = null,
    AttestedPeriod? MandatePeriod = null, string? FunctionStartLocator = null, string? FunctionEndLocator = null,
    string? PositionTypeLabel = null, bool TitleIsPlaceholder = false)
    : Observation(Evidence);

internal static class ObservationNames
{
    // Keep the published label and its search key. Only the comparison of
    // institutions may ignore a separately written terminal acronym.
    public static string? InstitutionalVariant(string label)
    {
        var core = OrganizationNames.WithoutAcronym(label);
        return core == label ? null : Normalize(core);
    }

    public static string Institution(string label) => Normalize(OrganizationNames.WithoutAcronym(label));

    public static string Normalize(string original)
    {
        var result = new StringBuilder(original.Length);
        var separator = false;
        foreach (var rune in original.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            if (!Rune.IsLetterOrDigit(rune))
            {
                separator = result.Length > 0;
                continue;
            }

            if (separator)
            {
                result.Append(' ');
                separator = false;
            }

            result.Append(rune.Value switch
            {
                'Œ' or 'œ' => "oe",
                'Æ' or 'æ' => "ae",
                _ => Rune.ToLowerInvariant(rune).ToString()
            });
        }

        return result.ToString();
    }
}
