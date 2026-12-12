namespace Demotrack.Canonical;

internal sealed record SenateHearingAnalysisParagraph(int Number, string Text);

internal sealed record SenateHearingAnalysisDocument(ObservationDocument Document, Uri Cover, Uri Anchor,
    DateOnly DepositedOn, IReadOnlyList<SenateHearingAnalysisParagraph> Paragraphs,
    IReadOnlyList<int>? HearingDateParagraphs = null);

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
        var dates = new List<int>();
        var datedWitnesses = DatedWitnessesHeading(Text(appendix.Heading));
        var number = 0;
        // Match the source locators: the dated layout counts every paragraph, the other counts plain paragraphs.
        foreach (var (block, text) in HearingSectionBlocks(appendix.Heading, timeout.Token))
        {
            if (datedWitnesses ? block.LocalName != "p" : !IsPlainHearingParagraph(block))
                continue;

            number++;
            if (AnalysisHearingDate(text, appendix.DepositedOn).HasValue)
                dates.Add(number);
            if (paragraphs.Contains(number))
                excerpts.Add(new SenateHearingAnalysisParagraph(number, InnerText(block)));
            if (excerpts.Count == paragraphs.Count)
                return new SenateHearingAnalysisDocument(appendix.Document, appendix.Cover, appendix.Anchor,
                    appendix.DepositedOn, excerpts.AsReadOnly(), dates.AsReadOnly());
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
            if (!authorizedParagraphs.TryGetValue(reading.DateParagraph, out var date) ||
                !authorizedParagraphs.TryGetValue(reading.RoleParagraph, out var evidence) ||
                !authorizedParagraphs.TryGetValue(reading.OrganizationParagraph ?? reading.RoleParagraph, out var organization) ||
                reading.DateParagraph >= reading.RoleParagraph ||
                AnalysisHearingDate(date, source.DepositedOn) != reading.HearingOn ||
                (reading.OrganizationParagraph is { } organizationParagraph &&
                    (organizationParagraph < reading.DateParagraph || organizationParagraph > reading.RoleParagraph ||
                     source.HearingDateParagraphs?.Any(number => number > reading.DateParagraph && number < reading.RoleParagraph) == true)) ||
                !evidence.Contains(Normalize(reading.Person), StringComparison.Ordinal) ||
                !organization.Contains(Normalize(reading.Organization), StringComparison.Ordinal) ||
                !ContainsCurrentRole(evidence, Normalize(reading.Role)))
            {
                throw new InvalidDataException("La lecture ne désigne pas des paragraphes autorisés et une date d’audition valide.");
            }

            affiliations.Add(new Affiliation(reading.Organization, reading.Person, reading.Role, reading.RoleParagraph,
                reading.HearingOn, HearingDateParagraph: reading.DateParagraph, OrganizationParagraph: reading.OrganizationParagraph));
        }

        return BuildSnapshot(source.Document.ExternalId, source.Document, source.Cover, source.Anchor, affiliations,
            source.DepositedOn);
    }

    private static DateOnly? AnalysisHearingDate(string text, DateOnly depositedOn) =>
        ParseHearingDate(text.Split([":", " - "], 2, StringSplitOptions.TrimEntries)[0], depositedOn);

    private static bool ContainsCurrentRole(string paragraph, string role)
    {
        var start = paragraph.IndexOf(role, StringComparison.Ordinal);
        if (role.Length == 0 || start < 0 || DatedRole().IsMatch(role))
            return false;

        // Keep the source's explicit qualifiers with the cited role.
        var cited = paragraph[..(start + role.Length)];
        return !new[] { "ancien ", "ancienne ", "futur ", "future " }.Any(qualifier =>
            role.StartsWith(qualifier, StringComparison.OrdinalIgnoreCase) ||
            cited.EndsWith(qualifier + role, StringComparison.OrdinalIgnoreCase));
    }
}
