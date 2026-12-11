using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record MobilityTransferApproval(string Reference, string HolderName, IReadOnlyList<MobilityPublicPassage> PublicPassages);

internal sealed class MobilityReadingPilot(IConfiguration configuration, NpgsqlDataSource dataSource)
{
    private const string Section = "Canonical:MobilityReadingPilot:";
    private readonly string? requestKey = configuration[Section + "RequestKey"];
    private readonly string? approvedSha256 = configuration[Section + "ApprovedSha256"];
    private readonly string? authorization = configuration[Section + "TransferAuthorization"];
    private readonly string? qualificationDatabase = configuration[Section + "Database"];

    public bool Matches(string key) => requestKey == key &&
        qualificationDatabase?.StartsWith("demotrack_qualification", StringComparison.Ordinal) == true &&
        new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database == qualificationDatabase;

    public string? ProjectId => configuration[Section + "ProjectId"];
    public string? Region => configuration[Section + "Region"];
    public bool EuropeanRegion => Region == "Europe";
    public string? ApiKey => configuration["OPENAI_API_KEY"];

    public MobilityTransferApproval? Authorize(MobilityDocumentReadingDocument document)
    {
        if (!Matches(document.Opinion.Evidence.ExternalId) || Region is not ("Europe" or "Global") ||
            ProjectId?.StartsWith("proj_", StringComparison.Ordinal) != true || document.Sha256 != approvedSha256 ||
            string.IsNullOrWhiteSpace(authorization) || document.Opinion.Evidence.Document is not { License.Length: > 0 })
            return null;

        var publicPassages = configuration.GetSection(Section + "PublicPassages").Get<MobilityPublicPassage[]>() ?? [];
        var holder = configuration[Section + "HolderName"];
        if (publicPassages.Length == 0 || string.IsNullOrWhiteSpace(holder) ||
            (document.Opinion.NormalizedSubjectName is { } catalogueName &&
             ObservationNames.Normalize(catalogueName) != ObservationNames.Normalize(holder)))
            return null;

        return new MobilityTransferApproval(authorization, holder, publicPassages);
    }
}
