using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed record CanonicalCollectionOptions(
    CollectionSchedule[] Schedules, int Parallelism, TimeSpan PollInterval, TimeSpan RunTimeout,
    int MaxAttempts, TimeSpan RetryInterval, int MaxPendingProjections)
{
    public static CanonicalCollectionOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("Canonical:Collection");
        var entries = section.GetSection("Jobs").GetChildren().ToArray();
        var schedules = entries.Length == 0 ? DefaultSchedules : entries
            .Where(entry => !HistoricalManualSources.Contains(entry["Source"] ?? ""))
            .Select(ParseSchedule).ToArray();
        if (schedules.Select(schedule => (schedule.Source, schedule.Selector)).Distinct().Count() != schedules.Length)
            throw new InvalidOperationException("Une collecte est configurée plusieurs fois.");

        return new CanonicalCollectionOptions(schedules,
            ReadInt(section, "Parallelism", 1, 1, 8),
            TimeSpan.FromSeconds(ReadInt(section, "PollSeconds", 30, 1, 3600)),
            TimeSpan.FromSeconds(ReadInt(section, "RunTimeoutSeconds", 3600, 10, 14_400)),
            ReadInt(section, "MaxAttempts", 5, 1, 12),
            TimeSpan.FromSeconds(ReadInt(section, "RetrySeconds", 60, 1, 3600)),
            ReadInt(section, "MaxPendingProjections", 8, 1, 1000));
    }

    private static CollectionSchedule ParseSchedule(IConfigurationSection entry)
    {
        var source = entry["Source"] ?? "";
        var selector = entry["Selector"] ?? "";
        if (source == EntrepriseConnector.Source)
            throw new InvalidOperationException("La collecte automatique des entreprises utilise la file d’enrichissement.");
        var archive = selector == ArchivedPublicationWindow.ScheduleSelector && ArchivedPublicationWindow.DaysFor(source) > 0;
        if (source == AssembleeHearingConnector.Source && selector != "auto" && !archive
            && !CanonicalImports.ParseHearingPublicationWindow(selector).HasValue)
            throw new InvalidOperationException("La collecte planifiée des auditions de l’Assemblée utilise auto, archive ou une fenêtre de publication web.");
        if (!archive && !CanonicalImports.IsSupported(source, selector))
            throw new InvalidOperationException($"La collecte configurée sous {entry.Path} est invalide.");

        var intervalSeconds = entry.GetValue<int?>("IntervalSeconds");
        if (intervalSeconds is < 1)
            throw new InvalidOperationException($"L’intervalle de collecte sous {entry.Path} doit être positif.");

        return new CollectionSchedule(source, selector, ProviderFor(source),
            intervalSeconds is int interval ? TimeSpan.FromSeconds(interval) : null);
    }

    private static int ReadInt(IConfiguration section, string name, int fallback, int minimum, int maximum)
    {
        var value = section.GetValue(name, fallback);
        if (value < minimum || value > maximum)
            throw new InvalidOperationException($"La valeur Canonical:Collection:{name} doit être comprise entre {minimum} et {maximum}.");
        return value;
    }

    private static string ProviderFor(string source) => source switch
    {
        DilaConnector.Source or JorfConnector.Source or RecusalArchiveObservations.Source => DilaConnector.Source,
        HatvpConnector.Source or CanonicalHatvpParliamentIdentity.Source or LobbyingConnector.Source
            or EthicsConnector.Source => HatvpConnector.Source,
        AssembleeConnector.Source or AssembleeConnector.ArchiveSource or AssembleeVotes.Source or AssembleeHearingConnector.Source
            or AmendmentsConnector.AssembleeSource => AssembleeConnector.Source,
        SenatConnector.Source or SenatVotes.Source or SenatAgasConnector.Source
            or AmendmentsConnector.SenatSource or SenatHearingObservations.Source => SenatConnector.Source,
        _ => source
    };

    private static CollectionSchedule Recurring(string source, int hours, string selector = "") =>
        new(source, selector, ProviderFor(source), TimeSpan.FromHours(hours));

    private static readonly CollectionSchedule[] DefaultSchedules =
    [
        Recurring(DilaConnector.Source, 24),
        Recurring(AssembleeConnector.Source, 12),
        Recurring(AssembleeHearingConnector.Source, 24, "auto"),
        Recurring(AssembleeHearingConnector.Source, 24, ArchivedPublicationWindow.ScheduleSelector),
        Recurring(SenatConnector.Source, 12),
        Recurring(SenatHearingObservations.Source, 24, "auto"),
        Recurring(FranceInvestStudiesConnector.Source, 168, "auto"),
        Recurring(FranceInvestStudiesConnector.Source, 24, ArchivedPublicationWindow.ScheduleSelector),
        Recurring(GroupeSosNewsConnector.Source, 168, "auto"),
        Recurring(GroupeSosNewsConnector.Source, 24, ArchivedPublicationWindow.ScheduleSelector),
        Recurring(HatvpConnector.Source, 24),
        Recurring(CanonicalHatvpParliamentIdentity.Source, 1),
        new(CanonicalHatvpMunicipalRegistry.Source, "", CanonicalHatvpMunicipalRegistry.Source, TimeSpan.FromMinutes(15)),
        Recurring(LobbyingConnector.Source, 24),
        Recurring(AssembleeVotes.Source, 12),
        Recurring(SenatVotes.Source, 12),
        Recurring(AmendmentsConnector.AssembleeSource, 12),
        Recurring(AmendmentsConnector.SenatSource, 12),
        Recurring(DecpConnector.Source, 24),
        Recurring(EcologieBiographyConnector.Source, 168),
        Recurring(BercyBiographyConnector.Source, 24),
        Recurring(EthicsConnector.Source, 24),
        Recurring(RecusalConnector.Source, 24),
        Recurring(RecusalArchiveObservations.Source, 168),
        Recurring(IleDeFranceCouncillorObservations.Source, 24),
        Recurring(RneRegionalCouncillorObservations.Source, 168),
        Recurring(AssembleeConnector.ArchiveSource, 168),
        Recurring(JorfConnector.Source, 24, "auto")
    ];
}
