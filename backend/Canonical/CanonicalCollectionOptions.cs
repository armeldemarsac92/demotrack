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
        JorfConnector.Source => DilaConnector.Source,
        CanonicalHatvpParliamentIdentity.Source => HatvpConnector.Source,
        AssembleeVotes.Source or AssembleeHearingConnector.Source
            or AmendmentsConnector.AssembleeSource => AssembleeConnector.Source,
        SenatVotes.Source or SenatAgasConnector.Source
            or AmendmentsConnector.SenatSource or SenatHearingObservations.Source => SenatConnector.Source,
        _ => CanonicalSnapshotSources.Find(source)?.Provider ?? source
    };

    private static CollectionSchedule Recurring(string source, int hours, string selector = "") =>
        new(source, selector, ProviderFor(source), TimeSpan.FromHours(hours));

    private static readonly CollectionSchedule[] DefaultSchedules =
    [
        ..CanonicalSnapshotSources.All.Select(source =>
            new CollectionSchedule(source.Key, "", source.Provider, TimeSpan.FromHours(source.IntervalHours))),
        Recurring(HatvpConnector.Source, 24),
        Recurring(EcologieBiographyConnector.Source, 168),
        Recurring(BercyBiographyConnector.Source, 24),
        Recurring(AssembleeHearingConnector.Source, 24, "auto"),
        Recurring(AssembleeHearingConnector.Source, 24, ArchivedPublicationWindow.ScheduleSelector),
        Recurring(SenatHearingObservations.Source, 24, "auto"),
        Recurring(FranceInvestStudiesConnector.Source, 168, "auto"),
        Recurring(FranceInvestStudiesConnector.Source, 24, ArchivedPublicationWindow.ScheduleSelector),
        Recurring(GroupeSosNewsConnector.Source, 168, "auto"),
        Recurring(GroupeSosNewsConnector.Source, 24, ArchivedPublicationWindow.ScheduleSelector),
        Recurring(CanonicalHatvpParliamentIdentity.Source, 1),
        new(CanonicalHatvpMunicipalRegistry.Source, "", CanonicalHatvpMunicipalRegistry.Source, TimeSpan.FromMinutes(15)),
        Recurring(AssembleeVotes.Source, 12),
        Recurring(SenatVotes.Source, 12),
        Recurring(AmendmentsConnector.AssembleeSource, 12),
        Recurring(AmendmentsConnector.SenatSource, 12),
        Recurring(DecpConnector.Source, 24),
        Recurring(JorfConnector.Source, 24, "auto")
    ];
}
