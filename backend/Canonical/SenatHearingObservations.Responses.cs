namespace Demotrack.Canonical;

internal sealed record SenateHearingAnalysisParagraph(int Number, string Text);

internal sealed record SenateHearingAnalysisDocument(ObservationDocument Document, Uri Cover, Uri Anchor,
    DateOnly DepositedOn, IReadOnlyList<SenateHearingAnalysisParagraph> Paragraphs);

internal sealed record SenateHearingReading(string Person, string Organization, string Role, DateOnly HearingOn,
    int DateParagraph, int RoleParagraph, int? OrganizationParagraph = null);

internal sealed partial class SenatHearingObservations
{
    internal async Task<SenateHearingAnalysisDocument?> ReadForAnalysisAsync(string selector, string approvedSha256,
        IReadOnlySet<int> paragraphs, CancellationToken token)
    {
        if (paragraphs.Count == 0)
            return null;

        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        using var appendix = await ReadSelectedAppendixAsync(client, selector, timeout.Token);
        if (appendix.Document.Sha256 != approvedSha256)
            return null;

        var excerpts = new List<SenateHearingAnalysisParagraph>();
        var datedWitnesses = DatedWitnessesHeading(Text(appendix.Heading));
        var number = 0;
        // Match the source locators: the dated layout counts every paragraph, the other counts plain paragraphs.
        foreach (var (block, _) in HearingSectionBlocks(appendix.Heading, timeout.Token))
        {
            if (datedWitnesses ? block.LocalName != "p" : !IsPlainHearingParagraph(block))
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
        IReadOnlyList<SenateHearingReading> readings)
    {
        var authorizedParagraphs = source.Paragraphs.ToDictionary(paragraph => paragraph.Number, paragraph => Normalize(paragraph.Text));
        var affiliations = new List<Affiliation>(readings.Count);
        foreach (var reading in readings)
        {
            if (!authorizedParagraphs.ContainsKey(reading.DateParagraph) ||
                !authorizedParagraphs.TryGetValue(reading.RoleParagraph, out var evidence) ||
                !authorizedParagraphs.TryGetValue(reading.OrganizationParagraph ?? reading.RoleParagraph, out var organization) ||
                reading.HearingOn == default ||
                reading.DateParagraph >= reading.RoleParagraph ||
                (reading.OrganizationParagraph is { } organizationParagraph &&
                    (organizationParagraph < reading.DateParagraph || organizationParagraph > reading.RoleParagraph)) ||
                string.IsNullOrWhiteSpace(reading.Role) ||
                !evidence.Contains(Normalize(reading.Person), StringComparison.Ordinal) ||
                !organization.Contains(Normalize(reading.Organization), StringComparison.Ordinal) ||
                !evidence.Contains(Normalize(reading.Role), StringComparison.Ordinal))
            {
                throw new InvalidDataException("La lecture ne désigne pas les passages autorisés qui lui servent de preuve.");
            }

            affiliations.Add(new Affiliation(reading.Organization, reading.Person, reading.Role, reading.RoleParagraph,
                reading.HearingOn, HearingDateParagraph: reading.DateParagraph, OrganizationParagraph: reading.OrganizationParagraph));
        }

        return BuildSnapshot(source.Document.ExternalId, source.Document, source.Cover, source.Anchor, affiliations,
            source.DepositedOn);
    }
}
