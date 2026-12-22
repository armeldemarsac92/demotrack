using System.Globalization;
using System.Text;

namespace Demotrack.Canonical;

internal static partial class CanonicalSharedEmployers
{
    private static Dictionary<string, object?> LegacyEntity(Entity entity) => new()
    {
        ["id"] = entity.Id.ToString(),
        ["kind"] = entity.Kind,
        ["name"] = entity.Name,
        ["siren"] = entity.Siren
    };

    private static Dictionary<string, object?> LegacyProof(Proof proof) => new()
    {
        ["id"] = proof.SourceReference ?? proof.DocumentKey,
        ["publicReference"] = proof.SourceReference is not null,
        ["evidenceRole"] = proof.EvidenceRole,
        ["sourceReference"] = proof.SourceReference,
        ["producer"] = proof.Producer,
        ["dataset"] = proof.Source,
        ["title"] = proof.Document,
        ["externalId"] = proof.DeclarationKey ?? proof.DocumentKey,
        ["observationKey"] = proof.ObservationKey,
        ["url"] = proof.DocumentUrl,
        ["recordUrl"] = proof.RecordUrl,
        ["filedAt"] = proof.FiledAt,
        ["version"] = proof.DeclarationVersion ?? proof.DocumentVersion,
        ["sha256"] = proof.DocumentSha256,
        ["license"] = proof.License,
        ["collectedAt"] = proof.CollectedAt.ToString("O", CultureInfo.InvariantCulture),
        ["observedAt"] = proof.ObservedOn,
        ["publishedAt"] = proof.PublishedOn,
        ["locator"] = proof.Locator,
        ["references"] = proof.OtherReferences,
        ["nature"] = CanonicalReads.EvidenceNature(proof.AssertionKind)
    };

    private static Dictionary<string, object?> LegacyGroup(EmployerGroup group) => new()
    {
        ["id"] = group.Id.ToString(),
        ["employer"] = LegacyEntity(group.Employer),
        ["personCount"] = group.PersonCount,
        ["positions"] = group.Positions.Select(employment =>
        {
            var role = employment.Position;
            return new Dictionary<string, object?>
            {
                ["id"] = role.EvidenceId.ToString(CultureInfo.InvariantCulture),
                ["factId"] = role.FactId,
                ["kind"] = role.PositionKind,
                ["person"] = LegacyEntity(employment.Person),
                ["employer"] = LegacyEntity(group.Employer),
                ["organization"] = role.OrganizationId is { } id && role.OrganizationName is { } name
                    ? LegacyEntity(new Entity(id, name, "organization")) : null,
                ["title"] = role.Title,
                ["relationType"] = employment.RelationType == "declared-parliamentary-employment"
                    ? "declared-parliamentary-collaboration" : employment.RelationType,
                ["status"] = role.AssertionKind == "declaration" ? "declared" : role.TemporalStatus,
                ["startDate"] = role.EffectiveFrom,
                ["startPrecision"] = role.EffectiveFromPrecision,
                ["endDate"] = role.EffectiveTo,
                ["endPrecision"] = role.EffectiveToPrecision,
                ["observedAt"] = role.ObservedOn,
                ["dateConflict"] = role.TemporalConflict,
                ["sources"] = employment.Corroboration.Prepend(role.Primary).Select(LegacyProof).ToArray()
            };
        }).ToArray()
    };

    private static IResult ExportCsv(EmployerPage page, object criteria, int size, DateTimeOffset generatedAt, bool truncated, bool legacy)
    {
        if (legacy)
            return SearchExport.SharedEmployersCsv(page.Items.Select(LegacyGroup).ToArray(), criteria, generatedAt,
                "shared-employer-search", size, truncated);

        string[] columns = ["employer_id", "employer_name", "employer_kind", "siren", "person_count", "positions_truncated", "positions_next",
            "person_id", "person_name", "source_person_id", "organization_id", "organization_name", "employment_observation_id",
            "title", "relation_type", "effective_from", "effective_from_precision", "effective_to", "effective_to_precision",
            "observed_on", "published_on", "next_cursor", "evidence_role", "source", "producer", "document", "document_url",
            "document_version", "license", "assertion_kind", "locator", "observation_key", "source_reference", "other_references",
            "temporal_conflict", "effective_from_raw", "effective_to_raw", "document_key", "document_sha256", "proof_role", "fact_id",
            "record_url", "filed_at", "declaration_key", "declaration_version"];
        var csv = SearchExport.CreateCsv(columns);
        var metadata = SearchExport.ExportMetadata(criteria, generatedAt, "canonical-shared-employers", size, truncated);
        if (page.Items.Length == 0)
            SearchExport.WriteRow(csv, "metadata", metadata, new string?[columns.Length]);

        foreach (var group in page.Items)
            foreach (var employment in group.Positions)
            {
                var role = employment.Position;
                WriteProof(role.Primary, "employment");
                foreach (var proof in employment.Corroboration)
                    WriteProof(proof, "corroboration");

                void WriteProof(Proof proof, string evidenceRole) => SearchExport.WriteRow(csv, "result", metadata,
                    [group.Id.ToString(), group.Employer.Name, group.Employer.Kind, group.Employer.Siren,
                    group.PersonCount.ToString(CultureInfo.InvariantCulture), group.PositionsTruncated ? "true" : "false",
                    group.PositionsNext?.ToString(CultureInfo.InvariantCulture), employment.Person.Id.ToString(), employment.Person.Name,
                    role.PersonId.ToString(), role.OrganizationId?.ToString(), role.OrganizationName,
                    role.EvidenceId.ToString(CultureInfo.InvariantCulture), role.Title, employment.RelationType,
                    role.EffectiveFrom, role.EffectiveFromPrecision, role.EffectiveTo, role.EffectiveToPrecision, role.ObservedOn,
                    role.PublishedOn, page.Next?.ToString(), evidenceRole, proof.Source, proof.Producer, proof.Document, proof.DocumentUrl,
                    proof.DocumentVersion, proof.License, proof.AssertionKind, proof.Locator, proof.ObservationKey, proof.SourceReference,
                    string.Join(" · ", proof.OtherReferences.Cast<string>()), role.TemporalConflict ? "true" : "false",
                    role.EffectiveFromRaw, role.EffectiveToRaw, proof.DocumentKey, proof.DocumentSha256,
                    proof.EvidenceRole, role.FactId.ToString(CultureInfo.InvariantCulture), proof.RecordUrl, proof.FiledAt,
                    proof.DeclarationKey, proof.DeclarationVersion]);
            }
        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", ExportName + ".csv");
    }
}
