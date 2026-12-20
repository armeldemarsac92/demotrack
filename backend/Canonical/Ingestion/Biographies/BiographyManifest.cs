using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

internal static class BiographyManifest
{
    private static readonly BiographyPublicationMapping Manifest = new(BiographyConnector.Source, "urn:demotrack:biographies", BiographyEpisodeAnchor.ManifestPosition);

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlDataSource database, BiographyCollection collection,
        DateTimeOffset collectedAt, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var source = Manifest.Source;
        var revision = await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var previous = await BiographyCaptureRepository.ReadCaptureAsync(db, tx, source, token);
        if (previous is not null && previous.CapturedAt > collectedAt.UtcDateTime)
            return new(null, revision, "superseded", 0);
        await BiographyCaptureRepository.WithdrawGoneAsync(db, tx, source, collection.Gone, token);
        List<BiographyFact> facts = [];
        foreach (var profile in collection.Profiles)
        {
            var document = profile.Document;
            var legacyKey = BiographyImport.ProfileDocumentKey(source, profile);
            var aliases = new[] { profile.Id, document.Id, document.Url, document.ExternalId, legacyKey, document.Sha256 }.Distinct().ToArray();
            var id = await BiographyCaptureRepository.InsertDocumentAsync(db, tx, source, legacyKey, document, "manifest:" + document.Sha256,
                aliases, null, token);
            foreach (var position in profile.Positions)
            {
                var person = "biographies:person:" + profile.Id;
                var employer = "biographies:org:" + profile.Id + ":" + position.OrganizationId;
                facts.Add(new BiographyFact
                {
                    PersonKey = person,
                    OrganizationKey = employer,
                    RoleKey = "biographies:position:" + profile.Id + ":" + position.Id,
                    GivenName = profile.GivenName,
                    FamilyName = profile.FamilyName,
                    Title = position.Title,
                    Organization = position.OrganizationName,
                    Sector = position.Sector,
                    OrganizationType = position.OrganizationType,
                    Kind = position.Kind ?? "documented_position",
                    Start = position.StartsAt,
                    End = position.EndsAt,
                    Observed = profile.UpdatedAt ?? document.PublishedAt,
                    Published = document.PublishedAt,
                    Locator = position.Locator,
                    PersonLocator = "Titre de la notice",
                    OrganizationLocator = position.Locator,
                    Url = document.Url,
                    Sha256 = document.Sha256,
                    DocumentId = id,
                    DocumentAliases = aliases,
                    Attestation = position.OrganizationAttestation
                });
            }
        }
        var fingerprint = Digest(new { Notices = collection.Profiles.Select(p => new { p.Id, p.Document.Sha256 }), collection.Gone });
        var result = await BiographyPublication.PublishAsync(db, tx, Manifest, fingerprint, collection.Received, facts, collection.Gone, collectedAt, ParisDay(collectedAt), token);
        if (result.Outcome is "accepted" or "unchanged")
        {
            await BiographyCaptureRepository.FinishManifestAsync(db, tx, source, collectedAt, fingerprint, collection.Gone, collection.Received, token);
            if (collection.Gone.Length != 0)
                await IdentityProjection.RecheckDocumentaryLinksAsync(db, tx, ProjectionChange.Anchors, "withdrawal", token);
            await tx.CommitAsync(token);
        }
        return result;
    }
}
