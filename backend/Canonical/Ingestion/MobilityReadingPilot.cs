using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record MobilityTransferApproval(string Reference, string HolderName, IReadOnlyList<MobilityPublicPassage> PublicPassages);
internal sealed record MobilityAuthorizedTransfer(MobilityTransferApproval Approval, string? ExcerptInput = null);

internal sealed class MobilityReadingPilot(IConfiguration configuration, NpgsqlDataSource dataSource)
{
    private const string PilotPath = "Canonical:MobilityReadingPilot";
    private const string Section = PilotPath + ":";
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
    public bool CalibrateRoleEvidence => configuration.GetValue<bool>(Section + "CalibrateRoleEvidence");
    public string? ApiKey => configuration["OPENAI_API_KEY"];

    public MobilityAuthorizedTransfer? Authorize(MobilityDocumentReadingDocument document)
    {
        if (!Matches(document.Opinion.Evidence.ExternalId) || Region is not ("Europe" or "Global") ||
            ProjectId?.StartsWith("proj_", StringComparison.Ordinal) != true || document.Sha256 != approvedSha256 ||
            string.IsNullOrWhiteSpace(authorization) || document.Opinion.Evidence.Document is not { License.Length: > 0 })
            return null;

        var holder = configuration[Section + "HolderName"];
        if (string.IsNullOrWhiteSpace(holder) ||
            (document.Opinion.NormalizedSubjectName is { } catalogueName &&
             ObservationNames.Normalize(catalogueName) != ObservationNames.Normalize(holder)))
            return null;

        // A JSON key can be present without a scalar value or children.
        var settings = configuration.GetSection(PilotPath).GetChildren()
            .ToDictionary(child => child.Key, StringComparer.OrdinalIgnoreCase);
        var mode = settings.GetValueOrDefault("TransferMode");
        var transferPassages = settings.GetValueOrDefault("TransferPassages");
        var transferHash = settings.GetValueOrDefault("TransferSha256");
        var publicPassages = configuration.GetSection(Section + "PublicPassages");
        if (mode?.GetChildren().Any() == true)
            return null;

        if (mode is null || mode.Value == "Full")
        {
            if (transferPassages is not null || transferHash is not null ||
                publicPassages.Get<MobilityPublicPassage[]>() is not { Length: > 0 } fullPublicPassages)
                return null;

            return new(new(authorization, holder, fullPublicPassages));
        }

        if (mode.Value != "Excerpt" || transferHash?.Value is not { Length: 64 } transferSha256 ||
            transferHash.GetChildren().Any() || transferPassages is null ||
            ReadPassages(transferPassages) is not { Count: > 0 } excerpts ||
            ReadPassages(publicPassages) is not { Count: > 0 } excerptPublicPassages ||
            MobilityDocumentReading.BuildInput(document, excerpts, excerptPublicPassages) is not { } input ||
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input))) != transferSha256)
            return null;

        return new(new(authorization, holder, excerptPublicPassages), input);
    }

    private static List<MobilityPublicPassage>? ReadPassages(IConfigurationSection section)
    {
        if (section.Value is not null)
            return null;

        var passages = new List<MobilityPublicPassage>();
        foreach (var entry in section.GetChildren())
        {
            if (entry.Value is not null || entry.GetChildren().Count() != 3 ||
                !TryReadOffset(entry["Page"], out var page) || !TryReadOffset(entry["StartUtf8Offset"], out var start) ||
                !TryReadOffset(entry["EndUtf8Offset"], out var end))
                return null;

            passages.Add(new(page, start, end));
        }

        return passages;
    }

    private static bool TryReadOffset(string? value, out int offset) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out offset);
}
