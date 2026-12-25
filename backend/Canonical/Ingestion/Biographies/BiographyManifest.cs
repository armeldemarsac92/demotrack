using System.Text.Json;
using System.Security.Cryptography;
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
        DateTimeOffset collectedAt, CancellationToken token,
        IReadOnlyDictionary<string, BiographyNotice>? pending = null, Guid? resumedCapture = null)
    {
        await using var db = await database.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var source = Manifest.Source;
        var revision = await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var previous = await BiographyCaptureRepository.ReadCaptureAsync(db, tx, source, token);
        if (previous is not null && previous.CapturedAt > collectedAt.UtcDateTime)
            return new(null, revision, "superseded", 0);
        if (resumedCapture is { } captureId)
        {
            var current = await BiographyCaptureRepository.ReadPendingManifestAsync(db, tx, token);
            if (current is null || current.CaptureId != captureId)
                return new(null, revision, "superseded", 0);
            collection = collection with
            {
                Profiles = collection.Profiles.Where(p => current.Notices.Any(n => n.Notice.Id == p.Id &&
                    n.Sha256 == p.Document.Sha256)).ToArray(),
                Gone = collection.Gone.Where(url => current.Notices.Any(n => n.Notice.Url.AbsoluteUri == url)).ToArray()
            };
        }
        await BiographyCaptureRepository.WithdrawGoneAsync(db, tx, source, collection.Gone, token);
        List<BiographyFact> facts = [];
        List<(long DocumentId, BiographyNotice Notice)> waiting = [];
        foreach (var profile in collection.Profiles)
        {
            var document = profile.Document;
            var legacyKey = ProfileDocumentKey(source, profile);
            var aliases = new[] { profile.Id, document.Id, document.Url, document.ExternalId, legacyKey, document.Sha256 }.Distinct().ToArray();
            var id = await BiographyCaptureRepository.InsertDocumentAsync(db, tx, source, legacyKey, document, "manifest:" + document.Sha256,
                aliases, null, token);
            if (pending?.GetValueOrDefault(profile.Id) is { } notice)
                waiting.Add((id, notice));
            foreach (var position in profile.Positions)
            {
                var person = NoticePersonKey(profile.Id);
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
        var fingerprint = resumedCapture is not null && previous is not null && collection.Gone.Length == 0
            ? previous.Fingerprint
            : Digest(new { Notices = collection.Profiles.Select(p => new { p.Id, p.Document.Sha256 }), collection.Gone });
        var received = resumedCapture is not null && previous is not null ? previous.Received : collection.Received;
        var result = await BiographyPublication.PublishAsync(db, tx, Manifest, fingerprint, received, facts, collection.Gone, collectedAt, ParisDay(collectedAt), token);
        if (result.Outcome is "accepted" or "unchanged")
        {
            if (collection.Gone.Length != 0)
                await IdentityProjection.RecheckDocumentaryLinksAsync(db, tx, ProjectionChange.Anchors, "withdrawal", token);
            var hasPending = await BiographyCaptureRepository.ReplacePendingManifestAsync(db, tx, waiting, token);
            var gone = resumedCapture is not null && previous is not null
                ? previous.Gone.Concat(collection.Gone).Distinct().ToArray() : collection.Gone;
            await BiographyCaptureRepository.FinishManifestAsync(db, tx, source, collectedAt, fingerprint, gone, received, token, hasPending);
            await tx.CommitAsync(token);
            if (hasPending)
                return result with { Outcome = "analysis-queued" };
        }
        return result;
    }

    private static string ProfileDocumentKey(string source, BiographyProfile profile)
    {
        var fingerprint = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                projection = source == EcologieBiographyConnector.Source ? 6 : 4,
                profile.Id,
                profile.GivenName,
                profile.FamilyName,
                profile.UpdatedAt,
                Positions = profile.Positions.Select(position => position.OrganizationAttestation is { } attestation
                    ? position with
                    {
                        OrganizationAttestation = attestation with
                        {
                            Sources = attestation.Sources.Select(evidence => evidence with
                            {
                                Document = evidence.Document with { CollectedAt = "" }
                            }).ToArray()
                        }
                    }
                    : position),
                Document = profile.Document with { Id = "", CollectedAt = "" }
            });
        var version = Convert.ToHexStringLower(SHA256.HashData(fingerprint));
        return $"{source}:{version}";
    }
}
