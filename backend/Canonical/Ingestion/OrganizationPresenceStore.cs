using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class OrganizationPresenceStore
{
    internal static async Task SaveAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid batchId,
        ObservationSnapshot snapshot, CancellationToken token)
    {
        var entries = snapshot.Observations.OfType<OrganizationObservation>()
            .Where(item => item.Evidence.IsPublic && item.Presence is not null)
            .SelectMany(item => Entries(item.Evidence.ExternalId, item.Presence!)).ToArray();
        if (entries.Length == 0)
            return;

        // A withdrawal can omit individual observations from this batch. The join
        // attaches sites only to the records actually admitted by SnapshotStore.
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.organization_presence
                (observation_id, reference_id, homepage, address_fingerprint, extent,
                 original_authority, original_reference, is_original)
            SELECT o.observation_id, p.reference_id, p.homepage, p.fingerprint, p.extent,
                   p.authority, p.reference, p.is_original
            FROM unnest(@keys::text[], @sites::text[], @homepages::text[], @fingerprints::text[],
                        @extents::text[], @authorities::text[], @references::text[], @originals::boolean[])
                p(key, reference_id, homepage, fingerprint, extent, authority, reference, is_original)
            JOIN ingestion.observation proof ON proof.batch_id = @batchId AND proof.external_id = p.key
            JOIN ingestion.organization_observation o ON o.observation_id = proof.id
            """, new
        {
            batchId,
            keys = entries.Select(e => e.Key).ToArray(),
            sites = entries.Select(e => e.Site).ToArray(),
            homepages = entries.Select(e => e.Homepage).ToArray(),
            fingerprints = entries.Select(e => e.Fingerprint).ToArray(),
            extents = entries.Select(e => e.Extent.ToString()).ToArray(),
            authorities = entries.Select(e => e.Origin.Authority).ToArray(),
            references = entries.Select(e => e.Origin.Reference).ToArray(),
            originals = entries.Select(e => e.Origin.IsOriginal).ToArray()
        }, tx, cancellationToken: token));
    }

    private static IEnumerable<Entry> Entries(string key, OrganizationPresence presence)
    {
        foreach (var group in presence.Websites.GroupBy(site => site.Key, StringComparer.Ordinal))
        {
            // A service URL competes for the host, without identifying its owner.
            var homepage = group.Distinct().ToArray() is [{ IsHomepage: true } site] ? site.Host : null;
            var address = homepage is not null && presence.Extent == OrganizationExtent.Whole
                ? presence.Address?.Fingerprint : null;
            yield return new Entry(key, group.Key, homepage, address, presence.Extent, presence.Origin);
        }
    }

    private sealed record Entry(string Key, string Site, string? Homepage, string? Fingerprint,
        OrganizationExtent Extent, AttestationOrigin Origin);
}
