using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class MobilityReadingPilot(IConfiguration configuration, NpgsqlDataSource dataSource)
{
    private const string Section = "Canonical:MobilityReadingPilot:";
    private readonly string? requestKey = configuration[Section + "RequestKey"];
    private readonly string? approvedSha256 = configuration[Section + "ApprovedSha256"];
    private readonly string? authorization = configuration[Section + "TransferAuthorization"];
    private readonly string? qualificationDatabase = configuration[Section + "Database"];

    public bool Matches(string key) => requestKey == key;
    public bool EuropeanRegion => configuration.GetValue<bool>(Section + "EuropeanRegion");
    public string? ApiKey => configuration["OPENAI_API_KEY"];

    public string? Authorize(MobilityDocumentReadingDocument document)
    {
        var database = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database;
        if (string.IsNullOrWhiteSpace(qualificationDatabase) || database != qualificationDatabase ||
            !database.StartsWith("demotrack_qualification", StringComparison.Ordinal))
            return null;

        return document.Sha256 == approvedSha256 && !string.IsNullOrWhiteSpace(authorization) &&
            document.Opinion.Evidence.Document is { License.Length: > 0 }
                ? authorization : null;
    }
}
