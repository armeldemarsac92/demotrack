using System.Text.Json.Serialization;

namespace Demotrack.Canonical;

internal static partial class CanonicalSharedEmployers
{
    private sealed record EmploymentRow(long EvidenceId, Guid GroupId, string EmployerName, string EmployerKind,
        string? Siren, bool EmployerMatches, bool WorkerMatches, Guid PersonId, Guid WorkerId, string WorkerName, Guid SourceEmployerId,
        Guid? OrganizationId, string? OrganizationName, string Title, string PositionKind, string TemporalStatus,
        string? EffectiveFrom, string? EffectiveTo, string? EffectiveFromPrecision, string? EffectiveToPrecision,
        bool TemporalConflict, string? EffectiveFromRaw, string? EffectiveToRaw, bool? DeclaredRetained,
        string RelationType, Array EmployerProofs, Array CorroborationIds,
        long SourceIdentity, long WorkerIdentity, long? DeclarantId, long? FilingId, string Source, string ObservationKey)
    {
        public long[] SecondaryIds { get; init; } = [];
        public long ResponsibilityId { get; init; }
        public Guid ResponsibilityHolder { get; init; }

        public IEnumerable<(Guid Holder, Guid Member)> Links()
        {
            if (WorkerId != PersonId)
                yield return (WorkerId, PersonId);
            if (WorkerId != ResponsibilityHolder && PersonId != ResponsibilityHolder)
                yield return (WorkerId, ResponsibilityHolder);
            if (GroupId != SourceEmployerId)
                yield return (GroupId, SourceEmployerId);
        }

        public IEnumerable<long> EvidenceIds => [EvidenceId, SourceIdentity, WorkerIdentity, ResponsibilityId,
            .. CorroborationIds.Cast<long>(), .. SecondaryIds];

        public IEnumerable<Proof> Describe(ILookup<long, Proof> proofs)
        {
            var filing = FilingId is { } id ? proofs[id].Single() : null;
            return EvidenceIds.Distinct().SelectMany(key => proofs[key]).Select(proof => Describe(proof, filing));
        }

        private Proof Describe(Proof proof, Proof? filing)
        {
            var id = proof.EvidenceId;
            var employer = EmployerProofs.Cast<long>().Contains(id);
            var declared = RelationType == "declared-parliamentary-employment";
            var role = proof.ReferenceKind is null ? "employer"
                : id == ResponsibilityId ? "responsibility"
                : id == SourceIdentity || id == WorkerIdentity || id == DeclarantId ? "identity"
                : id == EvidenceId || proof.ReferenceKind == "declaration" || SecondaryIds.Contains(id)
                    ? "employment" : "employer";
            if (filing is not null && (id == EvidenceId || SecondaryIds.Contains(id)))
                proof = proof with
                {
                    RecordUrl = filing.RecordUrl,
                    FiledAt = filing.FiledAt,
                    DeclarationKey = filing.DeclarationKey,
                    DeclarationVersion = filing.DeclarationVersion
                };
            return proof with
            {
                ReferenceKind = declared && (id == EvidenceId || employer) ? CanonicalDeclaredCollaborations.ProofKind : proof.ReferenceKind,
                EvidenceRole = role
            };
        }
    }

    private sealed record Proof(long EvidenceId, string Source, long? Revision, [property: JsonIgnore] string? ReferenceKind,
        string AssertionKind, string ObservationKey, string Locator, string Producer, string Document, string DocumentUrl,
        string DocumentKey, string DocumentVersion, string DocumentSha256, string License, Array OtherReferences,
        string? ObservedOn, string? PublishedOn, DateTime CollectedAt, string? RecordUrl = null, string? FiledAt = null,
        string? DeclarationKey = null, string? DeclarationVersion = null)
    {
        public string EvidenceRole { get; init; } = "identity";
        [JsonIgnore] private string? IdentitySource { get; init; }
        public string? SourceReference => Revision is { } revision && ReferenceKind is not null
            ? CanonicalReads.Reference(ReferenceKind, Source, revision, ObservationKey) : IdentitySource;

        public static Proof From(CanonicalIdentityReads.MemberProof piece) =>
            new(piece.EvidenceId, piece.Source, piece.Revision, null, piece.AssertionKind, piece.Key, piece.Locator,
                piece.Producer, piece.Title, piece.Url, piece.DocumentKey, piece.Version, piece.Sha256, piece.License,
                piece.References, null, piece.PublishedOn, piece.CollectedAt)
            { IdentitySource = piece.SourceReference };
    }

    private sealed record Entity(Guid Id, string Name, string Kind, string? Siren = null);
    private sealed record Position([property: JsonIgnore] EmploymentRow Row, [property: JsonIgnore] Proof Primary, long FactId)
    {
        public long EvidenceId => Row.EvidenceId;
        public Guid PersonId => Row.PersonId;
        public string PersonName => Row.WorkerName;
        public Guid? OrganizationId => Row.OrganizationId;
        public string? OrganizationName => Row.OrganizationName;
        public string Title => Row.Title;
        public string PositionKind => Row.PositionKind;
        public string TemporalStatus => Row.TemporalStatus;
        public string? EffectiveFrom => Row.EffectiveFrom;
        public string? EffectiveTo => Row.EffectiveTo;
        public string? EffectiveFromPrecision => Row.EffectiveFromPrecision;
        public string? EffectiveToPrecision => Row.EffectiveToPrecision;
        public string? EffectiveFromRaw => Row.EffectiveFromRaw;
        public string? EffectiveToRaw => Row.EffectiveToRaw;
        public bool TemporalConflict => Row.TemporalConflict;
        public bool? DeclaredRetained => Row.DeclaredRetained;
        public string Source => Primary.Source;
        public long? Revision => Primary.Revision;
        public string AssertionKind => Primary.AssertionKind;
        public string ObservationKey => Primary.ObservationKey;
        public string Locator => Primary.Locator;
        public string Producer => Primary.Producer;
        public string Document => Primary.Document;
        public string DocumentUrl => Primary.DocumentUrl;
        public string DocumentKey => Primary.DocumentKey;
        public string DocumentVersion => Primary.DocumentVersion;
        public string DocumentSha256 => Primary.DocumentSha256;
        public string License => Primary.License;
        public Array OtherReferences => Primary.OtherReferences;
        public string? ObservedOn => Primary.ObservedOn;
        public string? PublishedOn => Primary.PublishedOn;
        public DateTime CollectedAt => Primary.CollectedAt;
        public string? SourceReference => Primary.SourceReference;
        public string? RecordUrl => Primary.RecordUrl;
        public string? FiledAt => Primary.FiledAt;
        public string? DeclarationKey => Primary.DeclarationKey;
        public string? DeclarationVersion => Primary.DeclarationVersion;
    }
    private sealed record Employment(Position Position, Entity Person, Proof[] Corroboration, string RelationType);
    private sealed record EmployerGroup(Guid Id, Entity Employer, int PersonCount, Employment[] Positions, int? PositionsNext)
    {
        public bool PositionsTruncated => PositionsNext.HasValue;
    }
    private sealed record EmployerPage(EmployerGroup[] Items, Guid? Next);
}
