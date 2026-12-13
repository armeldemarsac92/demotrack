namespace Demotrack.Canonical;

internal sealed record SenateHearingAnalysisParagraph(int Number, string Text);

internal sealed record SenateHearingAnalysisDocument(ObservationDocument Document, Uri Cover, Uri Anchor,
    DateOnly DepositedOn, IReadOnlyList<SenateHearingAnalysisParagraph> Paragraphs);

internal sealed record SenateHearingAnalysisSelection(string Sha256, IReadOnlySet<int> Paragraphs);

internal sealed record SenateHearingReading(string Person, string? Organization, string Role, DateOnly? HearingOn,
    int? DateParagraph, int RoleParagraph, int? OrganizationParagraph = null);

internal sealed partial class SenatHearingObservations
{
    private static bool IsDatedWitnessLayout(string title) =>
        title.Equals("liste des personnes auditionnées", StringComparison.OrdinalIgnoreCase);

    internal async Task<SenateHearingAnalysisDocument?> ReadForAnalysisAsync(string selector, string approvedSha256,
        IReadOnlySet<int> paragraphs, CancellationToken token, string? archiveSession = null)
    {
        if (paragraphs.Count == 0)
            return null;

        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        using var appendix = await ReadSelectedAppendixAsync(client, selector, timeout.Token, archiveSession);
        return ReadAnalysisInput(appendix, new SenateHearingAnalysisSelection(approvedSha256, paragraphs), timeout.Token);
    }

    private static SenateHearingAnalysisDocument? ReadAnalysisInput(VerifiedAppendix appendix,
        SenateHearingAnalysisSelection selection, CancellationToken token)
    {
        var paragraphs = selection.Paragraphs;
        if (paragraphs.Count == 0 || appendix.Document.Sha256 != selection.Sha256)
            return null;

        var excerpts = new List<SenateHearingAnalysisParagraph>();
        var datedLayout = IsDatedWitnessLayout(Text(appendix.Heading));
        var number = 0;
        // Match the source locators: the dated layout counts every paragraph, the other counts plain paragraphs.
        foreach (var (block, _) in HearingSectionBlocks(appendix.Heading, token))
        {
            if (datedLayout ? block.LocalName != "p" : !IsPlainHearingParagraph(block))
                continue;

            number++;
            if (paragraphs.Contains(number))
                excerpts.Add(new SenateHearingAnalysisParagraph(number, InnerText(block)));
            if (excerpts.Count == paragraphs.Count)
                return new SenateHearingAnalysisDocument(appendix.Document, appendix.Cover, appendix.Anchor,
                    appendix.DepositedOn, excerpts.AsReadOnly());
        }

        return null;
    }

    internal static ObservationSnapshot BuildAnalysisSnapshot(SenateHearingAnalysisDocument source,
        IReadOnlyList<SenateHearingReading> readings, bool allowUndated = false)
    {
        var authorizedParagraphs = source.Paragraphs.ToDictionary(paragraph => paragraph.Number, paragraph => Normalize(paragraph.Text));
        var affiliations = new List<Affiliation>(readings.Count);
        foreach (var reading in readings)
        {
            if (reading.HearingOn.HasValue != reading.DateParagraph.HasValue ||
                reading.HearingOn == default(DateOnly) ||
                (!allowUndated && reading.HearingOn is null) ||
                (reading.DateParagraph is { } dateParagraph &&
                    (!authorizedParagraphs.ContainsKey(dateParagraph) || dateParagraph >= reading.RoleParagraph)) ||
                !authorizedParagraphs.TryGetValue(reading.RoleParagraph, out var evidence) ||
                !authorizedParagraphs.TryGetValue(reading.OrganizationParagraph ?? reading.RoleParagraph, out var organization) ||
                (reading.OrganizationParagraph is { } organizationParagraph &&
                    (organizationParagraph < reading.DateParagraph || organizationParagraph > reading.RoleParagraph)) ||
                string.IsNullOrWhiteSpace(reading.Person) || string.IsNullOrWhiteSpace(reading.Role) ||
                !evidence.Contains(Normalize(reading.Person), StringComparison.Ordinal) ||
                !evidence.Contains(Normalize(reading.Role), StringComparison.Ordinal))
            {
                throw new InvalidDataException("La lecture ne désigne pas les passages autorisés qui lui servent de preuve.");
            }

            if (reading.Organization is { } label
                ? string.IsNullOrWhiteSpace(label) || !organization.Contains(Normalize(label), StringComparison.Ordinal)
                : reading.OrganizationParagraph is not { } contextParagraph ||
                    contextParagraph <= reading.DateParagraph || contextParagraph >= reading.RoleParagraph ||
                    organization.Length == 0)
            {
                throw new InvalidDataException("La lecture ne désigne pas le passage autorisé qui atteste l’organisme.");
            }

            affiliations.Add(new Affiliation(reading.Organization ?? organization, reading.Person, reading.Role, reading.RoleParagraph,
                reading.HearingOn, HearingDateParagraph: reading.DateParagraph, OrganizationParagraph: reading.OrganizationParagraph));
        }

        return BuildSnapshot(source.Document.ExternalId, source.Document, source.Cover, source.Anchor, affiliations,
            source.DepositedOn);
    }
}
