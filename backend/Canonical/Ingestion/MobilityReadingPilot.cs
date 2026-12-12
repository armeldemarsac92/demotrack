using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record MobilityTransferApproval(string Reference, string HolderName, IReadOnlyList<MobilityPublicPassage> PublicPassages);
internal sealed record MobilityAuthorizedTransfer(MobilityTransferApproval Approval, string ExcerptInput, bool FullDocument = false);

internal sealed class MobilityReadingPilot(IConfiguration configuration, NpgsqlDataSource dataSource)
{
    private const string PilotPath = "Canonical:MobilityReadingPilot";
    private const string Section = PilotPath + ":";
    public string? ProjectId => configuration[Section + "ProjectId"];
    public string? Region => configuration[Section + "Region"];
    public bool EuropeanRegion => Region == "Europe";
    public string? ApiKey => configuration["OPENAI_API_KEY"];

    public MobilityAuthorizedTransfer? Authorize(MobilityDocumentReadingDocument document)
    {
        if (Region is not ("Europe" or "Global") || ProjectId?.StartsWith("proj_", StringComparison.Ordinal) != true ||
            document.Opinion.Evidence.Document is not { License.Length: > 0 } ||
            FindEdition(document) is not { } settings ||
            settings["TransferAuthorization"] is not { Length: > 0 } authorization ||
            string.IsNullOrWhiteSpace(authorization))
            return null;

        var holder = settings["HolderName"];
        if (string.IsNullOrWhiteSpace(holder) ||
            (document.Opinion.NormalizedSubjectName is { } catalogueName &&
             ObservationNames.Normalize(catalogueName) != ObservationNames.Normalize(holder)))
            return null;

        // A JSON key can be present without a scalar value or children.
        var fields = settings.GetChildren()
            .ToDictionary(child => child.Key, StringComparer.OrdinalIgnoreCase);
        var mode = fields.GetValueOrDefault("TransferMode");
        var transferPassages = fields.GetValueOrDefault("TransferPassages");
        var transferHash = fields.GetValueOrDefault("TransferSha256");
        if (mode?.GetChildren().Any() == true ||
            ReadPassages(settings.GetSection("PublicPassages")) is not { Count: > 0 } publicPassages)
            return null;

        if (mode is null || mode.Value == "Full")
        {
            if (transferPassages is not null || transferHash is not null ||
                document.Pages.Any(string.IsNullOrWhiteSpace))
                return null;

            var pages = document.Pages.Select((text, index) =>
                new MobilityPublicPassage(index + 1, 0, Encoding.UTF8.GetByteCount(text))).ToArray();
            return MobilityDocumentReading.BuildInput(document, pages, publicPassages) is { } full
                ? new(new(authorization, holder, publicPassages), full, FullDocument: true) : null;
        }

        if (mode.Value != "Excerpt" || transferHash?.Value is not { Length: 64 } transferSha256 ||
            transferHash.GetChildren().Any() || transferPassages is null ||
            ReadPassages(transferPassages) is not { Count: > 0 } excerpts ||
            MobilityDocumentReading.BuildInput(document, excerpts, publicPassages) is not { } input ||
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input))) != transferSha256)
            return null;

        return new(new(authorization, holder, publicPassages), input);
    }

    private IConfigurationSection? FindEdition(MobilityDocumentReadingDocument document)
    {
        var settings = configuration.GetSection(PilotPath);
        var editions = settings.GetSection("Authorizations");
        var matched = editions.GetChildren().Where(Matches).Take(2).ToArray();
        if (matched.Length != 0)
            return matched.Length == 1 ? matched[0] : null;

        var database = settings["Database"];
        return Matches(settings) && database?.StartsWith("demotrack_qualification", StringComparison.Ordinal) == true &&
            new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database == database ? settings : null;

        bool Matches(IConfigurationSection entry) =>
            entry["RequestKey"] == document.Opinion.Evidence.ExternalId && entry["ApprovedSha256"] == document.Sha256;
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
