namespace Demotrack.Ingestion;

internal sealed partial class EcologieBiographyConnector
{
    internal const string NoticeProducer = "Ministères de la Transition écologique et de l’Aménagement du territoire (ecologie.gouv.fr)";
    internal const string NoticeLicense = License;
    internal async Task<(IReadOnlyList<Notice> Notices, int Received, string IndexSha256, string[] Gone)> CaptureAsync(
        CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient(Source);
        Page index;
        MinisterLink[] links;
        using (var activity = Telemetry.Activities.StartActivity("biography.discover"))
        {
            index = await ReadPageAsync(client, Index, cancellationToken)
                ?? throw new InvalidDataException("L’index des ministres n’est plus publié.");
            links = ReadIndex(index.Content);
            activity?.SetTag("source", Source);
            activity?.SetTag("biography.notices", links.Length);
        }
        var notices = new List<Notice>(links.Length);
        var gone = new List<string>();
        foreach (var link in links)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), clock, cancellationToken);
            var page = await ReadPageAsync(client, link.Url, cancellationToken);
            if (page is null)
                gone.Add(link.Url.AbsoluteUri);
            else
            {
                var (section, items) = ReadCareer(link, page);
                notices.Add(CaptureNotice(link, page, section, items));
            }
        }

        return (notices, links.Length, index.Hash, gone.Order(StringComparer.Ordinal).ToArray());
    }

    private static (string Section, string[] Items) ReadCareer(MinisterLink link, Page page)
    {
        if (!MinisterPage().IsMatch(page.Content) || Text(PageTitle().Match(page.Content).Groups[1].Value) != link.Name)
        {
            throw new InvalidDataException("L’identité de la notice du ministère n’a pas été retrouvée.");
        }

        var career = CareerList().Matches(page.Content);
        if (career.Count != 1)
        {
            throw new InvalidDataException("La section professionnelle de la notice n’a pas été retrouvée.");
        }

        var items = ListItems().Matches(career[0].Groups[3].Value);
        if (items.Count is 0 or > MaxCareerItems)
        {
            throw new InvalidDataException("La liste professionnelle de la notice est invalide.");
        }

        var section = Text(career[0].Groups[2].Value);
        return (section, items.Select(item => Text(item.Groups[1].Value)).ToArray());
    }

    private Notice CaptureNotice(MinisterLink link, Page page, string section, IReadOnlyList<string> items)
    {
        var updatedAt = ReadEditorialDate(page.Content, "Mis à jour le ");
        var publishedAt = ReadEditorialDate(page.Content, "Publié le ");
        if (updatedAt is null && publishedAt is null)
        {
            throw new InvalidDataException("La date éditoriale de la notice n’a pas été retrouvée.");
        }
        var slug = link.Url.AbsolutePath[1..];
        var id = $"ecologie-{slug}";
        var document = new SourceDocument($"{Source}:{id}:{page.Hash}",
            NoticeProducer,
            "Notices biographiques des ministres", slug, link.Url.AbsoluteUri, link.Name, clock.GetUtcNow().ToString("O"),
            publishedAt, slug, License, page.Hash);
        var space = link.Name.IndexOf(' ');
        return new Notice(id, link.Name[..space], link.Name[(space + 1)..], document, updatedAt, section, items);
    }

    internal sealed record Notice(string Id, string GivenName, string FamilyName, SourceDocument Document,
        string? UpdatedAt, string Section, IReadOnlyList<string> CareerItems);

}
