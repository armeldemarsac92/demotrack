using System.Globalization;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal interface ISnapshotReader
{
    Task<ObservationSnapshot> ReadAsync(CancellationToken token);
}

internal interface IFilingReader
{
    IReadOnlyList<string> SelectedKeys { get; }
    Task<IReadOnlyList<OrganizationFiling>> ReadAsync(string key, CancellationToken token);
}

internal sealed record ImportSelection(string? Archive, DateTimeOffset? ModifiedSince, int? Year, string? Period,
    string? ManifestPath = null, string? DocumentPath = null);

internal sealed record SourceAdapter(string Source, string MappingVersion, TimeSpan? Interval,
    Action<IServiceCollection> Register,
    Func<IServiceProvider, ImportSelection, CancellationToken, Task<SnapshotResult?>>? Import = null,
    string? Client = null)
{
    internal Func<ObservationDocument, string, DateTime?, bool>? Supersedes { get; init; }
    internal Func<string, int>? ReadMappingRevision { get; init; }
    internal Func<string, string?>? DocumentWithdrawalAlias { get; init; }
    internal Func<IServiceProvider, IConfiguration, DateTimeOffset, CancellationToken, Task<(TimeSpan Delay, string? Outcome)>>? Collect { get; init; }
    internal Func<IConfiguration, bool>? Enabled { get; init; }
    internal bool AcceptsArchive { get; init; }
    internal bool InstitutionalBiography { get; init; }
    internal string? OrganizationKeyAuthority { get; init; }
    internal HearingProofAdapter? HearingProof { get; init; }
    internal Func<RecordedBirth, AttestationOrigin?>? RestoreBirthOrigin { get; init; }

    internal Func<IServiceProvider, DocumentBatchSource>? DocumentBatch { get; init; }

    internal Func<string, bool>? ValidArchive { get; init; }
    internal Func<string, bool>? ImportSucceeded { get; init; }
    internal Func<string, string?>? ObservationWithdrawalAlias { get; init; }
    internal (string Url, string Key)? PublicationApi { get; init; }
    internal bool RequiresPiece { get; init; }
    internal (string Key, string Message)? ManualActivation { get; init; }

    internal bool IsEnabled(IConfiguration config) =>
        Enabled?.Invoke(config) ?? config.GetValue($"Sync:Sources:{Source}", true);
}

// Manual and scheduled collections must resolve the same adapter, mapping and HTTP client.
internal static class SourceCatalog
{
    private static readonly TimeSpan Daily = TimeSpan.FromDays(1);
    private static readonly TimeSpan Weekly = TimeSpan.FromDays(7);
    private static readonly TimeSpan TwiceDaily = TimeSpan.FromHours(12);
    private static readonly TimeSpan Monthly = TimeSpan.FromDays(30);

    private static readonly SourceAdapter[] Adapters =
    [
        Snapshot<IleDeFranceCouncillorObservations>(IleDeFranceCouncillorObservations.Source,
            IleDeFranceCouncillorObservations.MappingVersion, Daily),
        Snapshot<RneRegionalCouncillorObservations>(RneRegionalCouncillorObservations.Source,
            RneRegionalCouncillorObservations.MappingVersion, Weekly)
            with { RestoreBirthOrigin = RneRegionalCouncillorObservations.RestoreBirthOrigin },
        Snapshot<MorbihanEnergiesCommitteeObservations>(MorbihanEnergiesCommitteeObservations.Source,
            MorbihanEnergiesCommitteeObservations.MappingVersion, Weekly),
        Snapshot<LobbyingPeopleObservations>(LobbyingConnector.Source, LobbyingPeopleObservations.MappingVersion,
            Daily, services => services.TryAddSingleton<LobbyingConnector>())
            with { ReadMappingRevision = LobbyingPeopleObservations.MappingRevision },
        Filings<AssociationAccountObservations>(AssociationAccountObservations.Source,
            AssociationAccountObservations.MappingVersion, AssociationAccountObservations.DepositsKey)
            with { PublicationApi = (AssociationAccountDeposit.DilaRecords, AssociationAccountObservations.Source) },
        Filings<BodaccAccountObservations>(BodaccAccountObservations.Source,
            BodaccAccountObservations.MappingVersion, BodaccAccountObservations.DepositsKey)
            with { PublicationApi = (BodaccAccountDeposit.Records, BodaccMandates.Source) },
        Snapshot<RecusalObservations>(RecusalConnector.Source, RecusalObservations.MappingVersion,
            Daily, services => services.TryAddSingleton<RecusalConnector>()),
        Snapshot<RecusalArchiveObservations>(RecusalArchiveObservations.Source, RecusalArchiveObservations.MappingVersion,
            Weekly, services => services.TryAddSingleton<RecusalConnector>(), RecusalConnector.Source)
            with
            {
                Supersedes = RecusalArchiveObservations.Supersedes,
                Enabled = config => config.GetValue($"Sync:Sources:{RecusalArchiveObservations.Source}",
                    config.GetValue($"Sync:Sources:{RecusalConnector.Source}", true))
            },

        new(DilaConnector.Source, DilaObservations.MappingVersion, Daily, services =>
        {
            services.TryAddSingleton<DilaConnector>();
            services.TryAddSingleton<DilaObservations>();
        }, async (services, selection, token) =>
        {
            var directory = services.GetRequiredService<DilaObservations>();
            return selection.Archive is { } day
                ? await directory.ImportAttachmentsAsync(DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture), token)
                : await directory.ImportAsync(token, selection.ModifiedSince);
        }) { ReadMappingRevision = DilaObservations.MappingRevision },
        new(JorfConnector.Source, JorfStock.MappingVersion, Daily, RegisterJournal,
            async (services, selection, token) => await services.GetRequiredService<JorfStock>().ImportAsync(selection.Archive, token))
        {
            Enabled = JorfStock.IsEnabled,
            Collect = (services, config, now, token) => services.GetRequiredService<JorfStock>().CollectAsync(config, now, token),
            DocumentBatch = services => JorfReading.BatchSource(services.GetRequiredService<NpgsqlDataSource>(),
                services.GetRequiredService<IConfiguration>())
        },
        new(JorfAttributions.Source, "", null, RegisterJournal, async (services, selection, token) =>
        {
            if (selection.Archive is not (null or "stock"))
                throw new ArgumentOutOfRangeException(nameof(selection));
            return await JorfAttributions.AcceptAsync(services.GetRequiredService<NpgsqlDataSource>(),
                await services.GetRequiredService<JorfConnector>().ReadAttributionsAsync(token), token);
        }, JorfConnector.Source),
        new(DecpConnector.Source, "", Daily, services => services.TryAddSingleton<DecpConnector>(),
            async (services, selection, token) => await PublicContracts.ImportAsync(
                services.GetRequiredService<NpgsqlDataSource>(), services.GetRequiredService<DecpConnector>(),
                services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<PostgreSqlOutbox>>(),
                selection.Period, token)),

        new(HatvpConnector.Source, HatvpObservations.MappingVersion, Daily, services => services.TryAddSingleton<HatvpConnector>(),
            async (services, _, token) => await HatvpDeclarationFields.ImportAsync(services, token))
        {
            DocumentBatch = services => HatvpDeclarationFields.BatchSource(services.GetRequiredService<IConfiguration>())
        },
        new(EthicsConnector.Source, EthicsObservations.MappingVersion, Daily, services =>
        {
            services.TryAddSingleton<EthicsConnector>();
            services.TryAddSingleton<EthicsObservations>();
        }, async (services, _, token) => await services.GetRequiredService<EthicsObservations>().ImportAsync(token))
        { DocumentBatch = services => MobilityAnalysisBinding.BatchSource(services.GetRequiredService<IConfiguration>()) },
        new(HatvpParliamentChecks.Source, "", TimeSpan.FromHours(1), services =>
        {
            services.TryAddSingleton<HatvpParliamentReferences>();
            services.TryAddSingleton<HatvpParliamentChecks>();
        }, Client: HatvpParliamentReferences.ClientName)
        {
            Enabled = config => HatvpEnabled(config, HatvpParliamentChecks.Source)
        },
        new(HatvpMunicipalChecks.Source, "", TimeSpan.FromMinutes(15), services =>
        {
            services.TryAddSingleton<HatvpMunicipalRegistryConnector>();
            services.TryAddSingleton<HatvpMunicipalChecks>();
        }) { Enabled = config => HatvpEnabled(config, HatvpMunicipalChecks.Source) },
        new(BodaccMandates.Source, "", TimeSpan.FromHours(1), services => services.TryAddSingleton<BodaccMandates>())
        {
            DocumentBatch = services => BodaccAdministration.BatchSource(services.GetRequiredService<NpgsqlDataSource>(),
                services.GetRequiredService<IConfiguration>()),
            Enabled = config => config.GetValue($"Sync:Sources:{BodaccMandates.Source}", HatvpEnabled(config, "hatvp-bodacc"))
        },

        new(BiographyConnector.Source, BiographyNotices.CaptureVersion, Monthly, BiographyNotices.Register,
            (services, selection, token) => BiographyNotices.ImportManifestAsync(services, selection.Archive, token))
        {
            AcceptsArchive = true,
            InstitutionalBiography = true,
            Enabled = config => config.GetValue($"Sync:Sources:{BiographyConnector.Source}", false),
            Collect = (services, _, now, token) => BiographyNotices.CollectAsync(services, BiographyConnector.Source, Monthly, now,
                ct => BiographyNotices.ImportManifestAsync(services, null, ct), token, pendingInterval: TimeSpan.FromHours(1))
        },
        Biography(BiographyNotices.Ecologie, Weekly),
        Biography(BiographyNotices.Bercy, Daily) with { DocumentWithdrawalAlias = BiographyAdapters.PermalinkAlias },

        Assembly(AssembleeConnector.Source, AssembleeObservations.MappingVersion, TwiceDaily),
        Assembly(AssembleeConnector.ArchiveSource,
            AssembleeObservations.ArchiveVersion(Path.GetFileName(AssembleeConnector.ArchiveUrl)), Weekly),
        new(AssembleeVotes.Source, Path.GetFileName(AssembleeConnector.VotesUrl) + ":", TwiceDaily, services =>
        {
            services.TryAddSingleton<AssembleeConnector>();
            services.TryAddSingleton<AssembleeVotes>();
        }, async (services, _, token) => await ParliamentBallots.ImportAsync(services.GetRequiredService<SnapshotStore>(),
            AssembleeVotes.Source, services.GetRequiredService<AssembleeVotes>().ReadAsync(token), token), AssembleeConnector.Source),
        new(SenatConnector.Source, SenatObservations.MappingVersion, TwiceDaily, services =>
        {
            services.TryAddSingleton<SenatConnector>();
            services.TryAddSingleton<SenatObservations>();
        }, async (services, _, token) => await services.GetRequiredService<SenatObservations>().ImportAsync(token))
        { RestoreBirthOrigin = SenatObservations.RestoreBirthOrigin },
        new(SenatVotes.Source, "dosleg.sql:", TwiceDaily, services =>
        {
            services.TryAddSingleton<SenatConnector>();
            services.TryAddSingleton<SenatVotes>();
        }, async (services, _, token) => await ParliamentBallots.ImportAsync(services.GetRequiredService<SnapshotStore>(),
            SenatVotes.Source, services.GetRequiredService<SenatVotes>().ReadAsync(token), token), SenatConnector.Source),
        new(SenatAgasConnector.Source, "", Daily, services =>
        {
            services.TryAddSingleton<SenatConnector>();
            services.TryAddSingleton<SenatAgasConnector>();
        }, async (services, _, token) => await SenatAgasReview.AcceptAsync(services.GetRequiredService<NpgsqlDataSource>(),
            await services.GetRequiredService<SenatAgasConnector>().ReadAsync(token), token), SenatConnector.Source)
        {
            ManualActivation = (SenatAgasConnector.EnabledKey, CanonicalHost.SenatAgasActivationRequired),
            Enabled = config => config.GetValue<bool>(SenatAgasConnector.EnabledKey) &&
                config.GetValue($"Sync:Sources:{SenatAgasConnector.Source}", true)
        },
        .. HearingSource.BuiltIn.Select(Hearings),
        new(CadaConnector.Source, "", null, RegisterDocumentaryReview,
            async (services, selection, token) => await services.GetRequiredService<DocumentaryReviewImport>().ImportCadaAsync(
                selection.ManifestPath ?? throw new ArgumentException("Indiquer le manifeste de la pièce administrative."),
                selection.DocumentPath ?? throw new ArgumentException("Indiquer la pièce administrative."), token))
        {
            RequiresPiece = true,
            ObservationWithdrawalAlias = CanonicalCadaObservations.StableAssertionKey
        },
        new(WikidataConnector.Source, "", Weekly, RegisterDocumentaryReview,
            async (services, _, token) => DocumentaryReviewImport.Summarize(
                await services.GetRequiredService<DocumentaryReviewImport>().ImportWikidataAsync(token)))
        {
            ManualActivation = (WikidataConnector.EnabledKey, "Configurer Wikidata__Enabled=true et les sélections autorisées."),
            Enabled = config => config.GetValue<bool>(WikidataConnector.EnabledKey) &&
                config.GetValue($"Sync:Sources:{WikidataConnector.Source}", true),
            Collect = (services, _, now, token) => services.GetRequiredService<DocumentaryReviewImport>()
                .CollectWikidataAsync(now, Weekly, token)
        },
        Amendments(AmendmentsConnector.AssembleeSource, AmendmentsConnector.AssembleeUrl),
        Amendments(AmendmentsConnector.SenatSource, AmendmentsConnector.SenatUrl),
        .. ProfessionalPublisher.BuiltIn.Select(Publication)
    ];

    private static readonly Dictionary<string, SourceAdapter> BySource = Adapters.ToDictionary(a => a.Source, StringComparer.Ordinal);

    private static readonly Dictionary<string, string> PublicationProviders = Adapters
        .Select(adapter => adapter.PublicationApi)
        .OfType<(string Url, string Key)>()
        .ToDictionary(api => api.Url, api => api.Key, StringComparer.Ordinal);

    internal static string? PublicationProvider(Uri url) => PublicationProviders.GetValueOrDefault(url.GetLeftPart(UriPartial.Path));

    internal static IEnumerable<SourceAdapter> Scheduled => Adapters.Where(a => a.Interval.HasValue);

    internal static void RegisterDocumentBatches(IServiceCollection services, IConfiguration configuration)
    {
        foreach (var adapter in Adapters)
            if (adapter.DocumentBatch is { } factory)
                services.AddTransient(factory);
        foreach (var policy in DocumentQualification.Sources(configuration))
            services.AddSingleton(policy);
    }

    private static bool HatvpEnabled(IConfiguration config, string source) =>
        config.GetValue($"Sync:Sources:{source}", config.GetValue($"Sync:Sources:{HatvpConnector.Source}", true));

    internal static bool SupportsImport(string source) => BySource.TryGetValue(source, out var adapter) && adapter.Import is not null;

    // The historical selector for official notices also covers their individual publishers.
    internal static string[]? CareerSources(string? source) => source switch
    {
        null => null,
        BiographyConnector.Source => Adapters.Where(adapter => adapter.InstitutionalBiography)
            .Select(adapter => adapter.Source).ToArray(),
        _ => [source]
    };

    // Native SIREN readings include the on-demand official register, which has no scheduled snapshot.
    private static readonly Dictionary<string, Func<RecordedOrganizationIdentifier, RecoveredOrganizationIdentifier?>> IdentifierRestorers = new(StringComparer.Ordinal)
    {
        [EntrepriseConnector.Source] = LegalUnitObservation.RestoreIdentifierOrigin,
        [DilaConnector.Source] = DilaObservations.RestoreIdentifierOrigin,
        [LobbyingConnector.Source] = LobbyingPeopleObservations.RestoreIdentifierOrigin,
        [IleDeFranceCouncillorObservations.Source] = IleDeFranceCouncillorObservations.RestoreCouncil,
        [RneRegionalCouncillorObservations.Source] = RneRegionalCouncillorObservations.RestoreCouncil
    };

    internal static RecoveredOrganizationIdentifier? RestoreIdentifierOrigin(RecordedOrganizationIdentifier record) =>
        IdentifierRestorers.GetValueOrDefault(record.Source)?.Invoke(record);

    internal static SourceAdapter? Find(string source) => BySource.GetValueOrDefault(source);

    internal static SourceAdapter Get(string source) => Find(source)
        ?? throw new ArgumentOutOfRangeException(nameof(source), source, "Source d’import inconnue.");

    private static SourceAdapter Biography(BiographyNotices.ReadingAdapter adapter, TimeSpan interval) =>
        new(adapter.Source, BiographyNotices.CaptureVersion, interval, BiographyNotices.Register,
            (services, _, token) => BiographyNotices.ImportAsync(services, adapter, token))
        {
            InstitutionalBiography = true,
            Collect = (services, _, now, token) => BiographyNotices.CollectAsync(services, adapter.Source, interval, now,
                ct => BiographyNotices.ImportAsync(services, adapter, ct), token),
            DocumentBatch = services => BiographyNotices.BatchSource(services.GetRequiredService<NpgsqlDataSource>(),
                services.GetRequiredService<IConfiguration>(), adapter, services.GetRequiredService<IHttpClientFactory>(),
                services.GetRequiredService<TimeProvider>())
        };

    private static SourceAdapter Filings<T>(string source, string mapping, string selection) where T : class, IFilingReader =>
        new(source, mapping, Weekly, services => services.TryAddSingleton<T>(), async (services, _, token) =>
            (await FilingSchedule.CollectAsync(services, source, services.GetRequiredService<T>(), Weekly, null, token)).Result)
        {
            Enabled = config => config.GetValue<bool>($"Sync:Sources:{source}") && config.GetSection(selection).GetChildren().Any(),
            Collect = async (services, _, now, token) =>
            {
                var (delay, result) = await FilingSchedule.CollectAsync(services, source, services.GetRequiredService<T>(), Weekly, now, token);
                return (delay, result?.Outcome);
            }
        };

    private static SourceAdapter Snapshot<T>(string source, string mapping, TimeSpan interval,
        Action<IServiceCollection>? register = null, string? client = null) where T : class, ISnapshotReader =>
        new(source, mapping, interval, services =>
        {
            register?.Invoke(services);
            services.TryAddSingleton<T>();
        }, async (services, _, token) =>
        {
            var snapshot = await services.GetRequiredService<T>().ReadAsync(token);
            if (snapshot.Source != source)
                throw new InvalidDataException("La source du lot diffère de celle de l’adaptateur.");
            return await services.GetRequiredService<SnapshotStore>().AcceptAsync(snapshot, token);
        }, client);

    private static void RegisterDocumentaryReview(IServiceCollection services)
    {
        services.TryAddSingleton<CadaConnector>();
        services.TryAddSingleton<WikidataConnector>();
        services.TryAddSingleton<DocumentaryReviewImport>();
    }

    private static void RegisterJournal(IServiceCollection services)
    {
        services.TryAddSingleton<JorfConnector>();
        services.TryAddSingleton<JorfCatalogueReader>();
        services.TryAddSingleton<JorfStock>();
    }

    private static SourceAdapter Assembly(string source, string mapping, TimeSpan interval) =>
        new(source, mapping, interval, services =>
        {
            services.TryAddSingleton<AssembleeConnector>();
            services.TryAddSingleton<AssembleeObservations>();
        }, async (services, _, token) => await services.GetRequiredService<AssembleeObservations>().ImportAsync(source, token))
        {
            OrganizationKeyAuthority = AssembleeConnector.Source,
            RestoreBirthOrigin = AssembleeObservations.RestoreBirthOrigin
        };

    internal static SourceAdapter Hearings(HearingSource reader) =>
        new(reader.Source, "", Daily, services =>
        {
            ParliamentaryHearingImport.Register(services);
            reader.Register(services);
        },
            (services, selection, token) => services.GetRequiredService<ParliamentaryHearingImport>()
                .ImportAsync(reader.Source, selection.Archive ?? "auto", token))
        {
            AcceptsArchive = true,
            ValidArchive = reader.IsSelector,
            HearingProof = reader.Proof,
            DocumentBatch = services => ParliamentaryHearingImport.BatchSource(services.GetRequiredService<IConfiguration>(), reader),
            Collect = (services, config, _, token) => services.GetRequiredService<ParliamentaryHearingImport>()
                .CollectAsync(reader.Source, config, Daily, token)
        };

    private static SourceAdapter Amendments(string source, string url) =>
        new(source, Path.GetFileName(url) + ":", TwiceDaily, services => services.TryAddSingleton<AmendmentsConnector>(),
            async (services, selection, token) => await ParliamentAmendments.ImportAsync(
                services.GetRequiredService<SnapshotStore>(), services.GetRequiredService<AmendmentsConnector>(), source,
                selection.Year ?? services.GetRequiredService<TimeProvider>().GetUtcNow().Year, token));

    internal static SourceAdapter Publication(ProfessionalPublisher publisher)
    {
        void Register(IServiceCollection services)
        {
            services.AddSingleton(publisher);
            publisher.Register(services);
        }

        DocumentBatchSource Batch(IServiceProvider services) =>
            ProfessionalPublication.BatchSource(services.GetRequiredService<IConfiguration>(), publisher.Source);

        if (publisher.Import is not { } import)
            return new(publisher.Source, ProfessionalPublication.MappingVersion, null, Register) { DocumentBatch = Batch };
        return new(publisher.Source, ProfessionalPublication.MappingVersion, Daily, Register,
            (services, selection, token) => import(services, selection.Archive, token))
        {
            AcceptsArchive = true,
            DocumentBatch = Batch,
            ValidArchive = ProfessionalPublicationWindows.ValidSelector,
            ImportSucceeded = outcome => DocumentExtraction.AwaitingBatch(outcome) ||
                outcome is "catalogue-collected" or "catalogue-current" or "archive-complete" or "no-eligible-leads" or
                "publication-pending" or "evidence-pending" or "transfer-pending" or "unverified" or "no-anchored-fact",
            Collect = (services, _, now, token) => ProfessionalPublicationWindows.CollectAsync(services, publisher.Source, import, now, token)
        };
    }
}
