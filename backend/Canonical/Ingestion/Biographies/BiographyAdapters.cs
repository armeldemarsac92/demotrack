using System.Globalization;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyNotices;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

internal sealed record BiographyNoticeCollection(BiographyCaptureNotice[] Notices, string[] Gone, int Received, string IndexHash);

internal static class BiographyAdapters
{
    internal static readonly ReadingAdapter Ecologie = new(
        new(EcologieBiographyConnector.Source, EcologieBiographyConnector.Index.AbsoluteUri, BiographyEpisodeAnchor.CareerEntry),
        CaptureEcologieAsync, new([BiographyPositionNature.Exercise, BiographyPositionNature.Appointment], RequiresSingleDatedRole: false), "élément ", _ => [])
    {
        Corroborate = CheckAssociationsAsync
    };

    internal static readonly ReadingAdapter Bercy = new(
        new(BercyBiographyConnector.Source, BercyBiographyConnector.Feed.AbsoluteUri, BiographyEpisodeAnchor.AppointmentPublication),
        CaptureBercyAsync, new([BiographyPositionNature.Appointment], RequiresSingleDatedRole: true),
        "paragraphe ", id => ["biographies:position:" + id + ":nomination"])
    {
        ReserveAliases = ReserveBercyPermalinksAsync
    };

    private static async Task<BiographyNoticeCollection> CaptureEcologieAsync(IServiceProvider services, DateTimeOffset collectedAt, CancellationToken token)
    {
        var capture = await services.GetRequiredService<EcologieBiographyConnector>().CaptureAsync(token);
        return new(capture.Notices.Select(n => new BiographyCaptureNotice(n.Id, n.Document, n.UpdatedAt,
            n.GivenName + " " + n.FamilyName, n.Section, [n.Document.Title, .. n.CareerItems],
            Enumerable.Range(0, n.CareerItems.Count + 1).ToArray())).ToArray(), capture.Gone, capture.Received, capture.IndexSha256);
    }

    private static async Task<BiographyNoticeCollection> CaptureBercyAsync(IServiceProvider services, DateTimeOffset collectedAt, CancellationToken token)
    {
        var capture = await services.GetRequiredService<BercyBiographyConnector>().CaptureAsync(token);
        var notices = capture.Publications.Select(p => new BiographyCaptureNotice("bercy-nomination-" + p.ExternalId,
            new SourceDocument(BercyBiographyConnector.Source + ":notice:" + p.ExternalId + ":" + p.Sha256, BercyBiographyConnector.Producer,
                "Communiqués de nomination", p.ExternalId, p.Url, p.Title, collectedAt.ToString("O"),
                p.PublishedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "", "Faits et attribution de la publication", p.Sha256),
            null, null, "RSS, content:encoded", [p.Title, .. p.Paragraphs.Where(p => !string.IsNullOrWhiteSpace(p.Text)).Select(p => p.Text)],
            [0, .. p.Paragraphs.Where(p => !string.IsNullOrWhiteSpace(p.Text)).Select(p => p.Number)])).ToArray();
        return new(notices, [], capture.Received, Digest(notices.Select(n => n.Document.Sha256).Order(StringComparer.Ordinal).ToArray()));
    }

    // Before transfer approval the registry retains only the permalink fingerprint.
    internal static string? PermalinkAlias(string key) =>
        Uri.TryCreate(key, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? "permalink:" + BercyBiographyConnector.PermalinkKey(key) : null;

    private static async Task<Dictionary<string, string[]>?> ReserveBercyPermalinksAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        BiographyCaptureNotice[] notices, ILookup<string, (string Id, string Url, string Key)> history, CancellationToken token)
    {
        if (notices.Any(n => history.Any(h => h.Key != n.Id &&
            h.Any(item => BercyBiographyConnector.PermalinkKey(item.Url) == BercyBiographyConnector.PermalinkKey(n.Document.Url)))))
            return null;
        var registered = await BiographyCaptureRepository.ReadBercyPermalinksAsync(db, tx, token);
        var keys = notices.Select(n => (Permalink: BercyBiographyConnector.PermalinkKey(n.Document.Url),
            Publication: BercyBiographyConnector.PublicationKey(n.Document.ExternalId))).ToArray();
        if (keys.Any(key => registered.Any(r => r.Permalink == key.Permalink && r.Publication != key.Publication)))
            return null;
        await BiographyCaptureRepository.ReserveBercyPermalinksAsync(db, tx, keys, token);
        return notices.ToDictionary(n => n.Id, n =>
        {
            var key = BercyBiographyConnector.PublicationKey(n.Document.ExternalId);
            return new[] { "publication:" + key, "permalink:" + BercyBiographyConnector.PermalinkKey(n.Document.Url) }
                .Concat(registered.Where(r => r.Publication == key).Select(r => "permalink:" + r.Permalink)).ToArray();
        }, StringComparer.Ordinal);
    }

    private static async Task<BiographyFact[]> CheckAssociationsAsync(IEnumerable<BiographyFact> facts, IHttpClientFactory clients, TimeProvider clock,
        CancellationToken token)
    {
        var selected = await BiographyAssociationEvidence.ReadManifestAsync(token);
        using var client = clients.CreateClient(EcologieBiographyConnector.Source);
        var results = new List<BiographyFact>();
        foreach (var fact in facts)
        {
            var entries = selected[fact.Url].Where(e => ObservationNames.Normalize(e.PositionTitle) == ObservationNames.Normalize(fact.Title) &&
                (ObservationNames.Normalize(e.Designation) == ObservationNames.Normalize(fact.Organization) ||
                 ObservationNames.Normalize(e.LegalName) == ObservationNames.Normalize(fact.Organization) &&
                 fact.Capture?.Citations.Any(c => ObservationNames.Normalize(c.Quote).Contains(ObservationNames.Normalize(e.Designation), StringComparison.Ordinal)) == true)).ToArray();
            if (entries is not [var entry])
            {
                results.Add(fact);
                continue;
            }
            var position = new BiographyPosition(fact.RoleKey, entry.OrganizationId, fact.Organization, "Association",
                entry.PositionTitle, "private", fact.Start, fact.End, fact.Locator)
            { Kind = "management", OrganizationDesignation = entry.Designation };
            BiographyOrganizationAttestation? proof = null;
            try
            {
                if (BiographyAssociationEvidence.Matches(entry, position))
                    proof = await BiographyAssociationEvidence.ObserveAsync(client, clock, entry, token, verifyAct: true);
            }
            catch (Exception error) when (BiographyConnector.IsDiscoveryFailure(error, token) || error is System.Text.Json.JsonException or IOException)
            {
                // The independent role remains eligible when the corroboration cannot be obtained.
            }
            results.Add(proof?.IsEligible() == true ? fact with
            {
                Attestation = proof
            } : fact);
        }
        return results.ToArray();
    }
}
