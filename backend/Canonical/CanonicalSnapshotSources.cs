using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed record CanonicalSnapshotSource(
    string Key, Type Observations, Type? Connector, string Provider, int IntervalHours, bool OwnHttpClient);

internal static class CanonicalSnapshotSources
{
    public static IReadOnlyList<CanonicalSnapshotSource> All { get; } =
    [
        Snapshot<DilaObservations, DilaConnector>(DilaConnector.Source, 24),
        Snapshot<AssembleeObservations, AssembleeConnector>(AssembleeConnector.Source, 12),
        Snapshot<SenatObservations, SenatConnector>(SenatConnector.Source, 12),
        Snapshot<HatvpObservations, HatvpConnector>(HatvpConnector.Source, 24),
        Snapshot<LobbyingPeopleObservations, LobbyingConnector>(LobbyingConnector.Source, 24, HatvpConnector.Source),
        Snapshot<EcologieBiographyObservations, EcologieBiographyConnector>(EcologieBiographyConnector.Source, 168),
        Snapshot<BercyBiographyObservations, BercyBiographyConnector>(BercyBiographyConnector.Source, 24),
        Snapshot<EthicsObservations, EthicsConnector>(EthicsConnector.Source, 24, HatvpConnector.Source),
        Snapshot<RecusalObservations, RecusalConnector>(RecusalConnector.Source, 24),
        Snapshot<RecusalArchiveObservations>(RecusalArchiveObservations.Source, 168, DilaConnector.Source, ownHttpClient: false),
        Snapshot<IleDeFranceCouncillorObservations>(IleDeFranceCouncillorObservations.Source, 24),
        Snapshot<RneRegionalCouncillorObservations>(RneRegionalCouncillorObservations.Source, 168),
        Snapshot<MorbihanEnergiesCommitteeObservations>(MorbihanEnergiesCommitteeObservations.Source, 168),
        Snapshot<AssembleeArchiveObservations>(AssembleeConnector.ArchiveSource, 168, AssembleeConnector.Source)
    ];

    public static CanonicalSnapshotSource? Find(string source) => All.FirstOrDefault(entry => entry.Key == source);

    private static CanonicalSnapshotSource Snapshot<TObservations>(string key, int intervalHours,
        string? provider = null, bool ownHttpClient = true) where TObservations : class, ISourceConnector =>
        new(key, typeof(TObservations), null, provider ?? key, intervalHours, ownHttpClient);

    private static CanonicalSnapshotSource Snapshot<TObservations, TConnector>(string key, int intervalHours,
        string? provider = null) where TObservations : class, ISourceConnector where TConnector : class =>
        Snapshot<TObservations>(key, intervalHours, provider) with { Connector = typeof(TConnector) };
}
