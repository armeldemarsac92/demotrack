using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal static class CanonicalCommands
{
    public static bool TryValidate(string[] args, out Guid retryEventId)
    {
        retryEventId = Guid.Empty;
        if (args is not (["migrate"] or ["import", _]
            or ["import", JorfConnector.Source or DecpConnector.Source or EntrepriseConnector.Source or InpiConnector.Source
                or AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource or CanonicalHatvpParliamentIdentity.Source
                or AssembleeHearingConnector.Source or SenatHearingObservations.Source or FranceInvestStudiesConnector.Source
                or GroupeSosNewsConnector.Source or JorfAttributionObservations.Source, _]
            or ["import", CadaConnector.Source, _, _]
            or ["rebuild", _]
            or ["collection-status"] or ["quality"] or ["retry-outbox", _]
            or ["retry-registry-followup", "directory" or "careers"]
            or ["identity", "revoke" or "restore"]
            or ["queue-concept-decision"]
            or ["enrich", EntrepriseConnector.Source or CanonicalBodaccMandates.Source or HatvpConnector.Source or HatvpMobilityOpinionObservations.Source
                or EmployerAffiliationConnector.Source or SenatHearingObservations.Source or SenateAffiliationEnrichment.Source
                or AssembleeHearingConnector.Source or AssembleeAffiliationEnrichment.Source or GroupeSosNewsConnector.Source
                or EcologieBiographyConnector.Source or BercyBiographyConnector.Source
                or ConceptDecisionStore.Kind]
            or ["withdraw", _, "document" or "observation"]))
        {
            Console.Error.WriteLine("Usage : Demotrack [api|worker|migrate|collection-status|quality|retry-outbox <event-id>|retry-registry-followup <directory|careers>|import <source> [archive JORF|période DECP|SIREN|année des amendements|nombre de preuves HATVP]|import jorf-attributions [stock]|import assemblee-hearings <auto|publication:YYYY-MM-DD..YYYY-MM-DD|YYYY-MM-DD[/clé du rapport]>|import senat-hearings <auto|YYYY-MM-DD..YYYY-MM-DD|/rap/rapport/page.html>|import <france-invest-studies|groupe-sos-news> <auto|YYYY-MM-DD..YYYY-MM-DD>|import cada <manifeste> <pièce>|enrich <bodacc|entreprises|hatvp|hatvp-mobility-opinions|employer-affiliation|senat-hearings|senate-affiliation-search|assemblee-hearings|assemblee-affiliation-search|groupe-sos-news|ecologie-biographies|bercy-biographies|concept-decisions>|queue-concept-decision|rebuild <source>|withdraw <source> <scope>|identity revoke|identity restore].");
            return false;
        }

        if (args is ["import", var retiredSource] && HistoricalManualSources.Contains(retiredSource))
        {
            Console.Error.WriteLine($"La source historique {retiredSource} conserve ses lots existants. Sa collecte est arrêtée.");
            return false;
        }

        if (args is ["import", AssembleeHearingConnector.Source, ..] &&
            (args.Length != 3 || !CanonicalImports.IsSupported(AssembleeHearingConnector.Source, args[2])))
        {
            Console.Error.WriteLine("Fournir auto, une fenêtre publication:YYYY-MM-DD..YYYY-MM-DD de 31 jours maximum ou la date de dépôt au format YYYY-MM-DD, suivie éventuellement de /<clé du rapport>.");
            return false;
        }

        if (args is ["import", SenatHearingObservations.Source, ..] &&
            (args.Length != 3 || !CanonicalImports.IsSupported(SenatHearingObservations.Source, args[2])))
        {
            Console.Error.WriteLine("Fournir auto, une fenêtre inclusive de 31 jours maximum au format YYYY-MM-DD..YYYY-MM-DD ou le chemin d’une annexe du Sénat.");
            return false;
        }

        if (args is ["import", FranceInvestStudiesConnector.Source or GroupeSosNewsConnector.Source, ..] &&
            (args.Length != 3 || !CanonicalImports.IsSupported(args[1], args[2])))
        {
            Console.Error.WriteLine("Fournir auto ou une fenêtre de publication inclusive de 31 jours maximum au format YYYY-MM-DD..YYYY-MM-DD.");
            return false;
        }

        if (args is ["import", JorfAttributionObservations.Source, var selector] &&
            !CanonicalImports.IsSupported(JorfAttributionObservations.Source, selector))
        {
            Console.Error.WriteLine("Fournir stock pour la collecte complète des attestations d’attributions du JORF.");
            return false;
        }

        if (args is ["retry-outbox", var eventId] && (!Guid.TryParse(eventId, out retryEventId) || retryEventId == Guid.Empty))
        {
            Console.Error.WriteLine("Fournir l’identifiant UUID de l’événement d’observation à remettre en attente de publication.");
            return false;
        }

        return true;
    }

    public static async Task<int> RunAsync(
        string[] args, Guid retryEventId, IServiceProvider services, ILogger logger, CancellationToken token)
    {
        if (args is ["quality"])
        {
            var report = await services.GetRequiredService<CanonicalMaintenance>().CheckIntegrityAsync(token);
            Console.WriteLine(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
            return 0;
        }

        await services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(token);
        if (args is ["migrate"])
        {
            return 0;
        }

        if (args is ["collection-status"])
        {
            var store = services.GetRequiredService<CollectionScheduleStore>();
            var schedules = await store.StatusAsync(token);
            var backlog = await store.ProjectionBacklogAsync(token);
            var maintenance = services.GetRequiredService<CanonicalMaintenance>();
            var documentaryReview = await maintenance.DocumentaryReviewStatusAsync(token);
            var registryFollowups = await maintenance.RegistryFollowupsStatusAsync(token);
            var outbox = services.GetRequiredService<PostgreSqlOutbox>();
            var failedObservations = await outbox.RecentFailedObservationsAsync(token);
            var failedProjections = await outbox.RecentFailedProjectionsAsync(token);
            var publishedWithoutReceipt = await outbox.PublishedWithoutReceiptAsync(token);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schedules,
                backlog.PendingProjections,
                backlog.ActivePendingProjections,
                failedObservations,
                failedProjections,
                documentaryReview,
                registryFollowups,
                publishedWithoutReceipt
            }, JsonSerializerOptions.Web));
            return 0;
        }

        if (args is ["retry-outbox", _])
        {
            var requeued = await services.GetRequiredService<PostgreSqlOutbox>()
                .RetryObservationAsync(retryEventId, token);
            if (!requeued)
            {
                Console.Error.WriteLine("Aucun événement d’observation de la version courante en échec définitif ou publié sans reçu de projection ne correspond à cet identifiant.");
                return 1;
            }

            logger.LogInformation("Événement {EventId} remis en attente de publication.", retryEventId);
            return 0;
        }

        if (args is ["retry-registry-followup", var followupKind])
        {
            if (!await services.GetRequiredService<CanonicalMaintenance>().RetryRegistryFollowupAsync(followupKind, token))
            {
                Console.Error.WriteLine("Aucun suivi en échec pour la révision active du registre.");
                return 1;
            }

            logger.LogInformation("Suivi du registre {Kind} remis en attente.", followupKind);
            return 0;
        }

        if (args is ["import", CadaConnector.Source, var manifest, var piece])
        {
            try
            {
                LogImport(CadaConnector.Source, await services.GetRequiredService<CanonicalImports>()
                    .ImportCadaAsync(manifest, piece, token));
                return 0;
            }
            catch (InvalidDataException error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        if (args is ["import", var source, ..])
        {
            var selector = args.Length == 3 ? args[2] : "";
            if (!CanonicalImports.IsSupported(source, selector))
            {
                Console.Error.WriteLine("Source ou paramètre de collecte invalide.");
                return 2;
            }

            SnapshotResult result;
            try
            {
                result = await services.GetRequiredService<CanonicalImports>().ImportAsync(source, selector, token);
            }
            catch (ArgumentOutOfRangeException error) when (error.ParamName == nameof(selector))
            {
                Console.Error.WriteLine("Le paramètre de collecte est hors limites.");
                return 2;
            }
            catch (Exception error) when (source == InpiConnector.Source
                && error is InvalidOperationException or InvalidDataException)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
            catch (Exception error) when ((source is AssembleeHearingConnector.Source or SenatHearingObservations.Source
                or FranceInvestStudiesConnector.Source or GroupeSosNewsConnector.Source or JorfAttributionObservations.Source)
                && !token.IsCancellationRequested
                && error is InvalidDataException or HttpRequestException or OperationCanceledException
                    or IOException)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }

            LogImport(source, result);
            if (source == JorfConnector.Source && selector == "auto" &&
                result.Outcome is "partial" or "invalid-edition")
                return 1;
            if (source is AssembleeHearingConnector.Source or SenatHearingObservations.Source or FranceInvestStudiesConnector.Source
                or GroupeSosNewsConnector.Source or JorfAttributionObservations.Source
                && result.Outcome is "partial" or "invalid-edition")
                return 1;
            return source == EntrepriseConnector.Source && result.Revision == 0 &&
                result.Outcome is not ("no-result" or "withdrawn" or "superseded") ? 1 : 0;
        }

        if (args is ["rebuild", var rebuildSource])
        {
            var rebuilt = await services.GetRequiredService<CanonicalMaintenance>().RebuildAsync(rebuildSource, token);
            return rebuilt ? 0 : 1;
        }

        if (args is ["identity", var action])
        {
            try
            {
                var changed = await services.GetRequiredService<CanonicalIdentityExclusions>()
                    .ApplyAsync(restore: action == "restore", Console.In, token);
                logger.LogInformation("Associations d’identité mises à jour. {Count} exclusions modifiées.", changed);
                return 0;
            }
            catch (InvalidDataException error)
            {
                Console.Error.WriteLine(error.Message);
                return 2;
            }
        }

        if (args is ["queue-concept-decision"])
        {
            if (!services.GetRequiredService<ConceptDecisionEnrichment>().CanQualify)
            {
                Console.Error.WriteLine("Une base et un projet de qualification Decisions sont requis.");
                return 2;
            }

            try
            {
                var line = await Console.In.ReadLineAsync(token);
                var pair = line is null ? null : JsonSerializer.Deserialize<ConceptDecisionPair>(line, JsonSerializerOptions.Web);
                if (pair is null)
                    throw new InvalidDataException("Fournir une paire de descriptions professionnelles anonymes.");
                var key = await services.GetRequiredService<ConceptDecisionStore>().QueueAsync(pair, token);
                Console.WriteLine(key);
                return 0;
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            {
                Console.Error.WriteLine("Fournir une paire JSON de descriptions professionnelles anonymes left et right, avec label et scope.");
                return 2;
            }
        }

        if (args is ["enrich", var kind])
        {
            var provider = services.GetServices<IEnrichmentProvider>().Single(candidate => candidate.Kind == kind);
            var outcome = await services.GetRequiredService<CanonicalEnrichment>()
                .RunOneAsync(provider, EnrichmentExecution.CommandLine, token);
            logger.LogInformation("Enrichissement {Source} {Outcome}.", kind, outcome ?? "empty");
            return 0;
        }

        if (args is ["withdraw", var withdrawalSource, var scope])
        {
            var key = await Console.In.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(key))
            {
                Console.Error.WriteLine("Fournir la clé de la source sur l’entrée standard.");
                return 2;
            }

            await services.GetRequiredService<CanonicalMaintenance>().WithdrawAsync(
                withdrawalSource, scope, key, token);
            return 0;
        }

        throw new InvalidOperationException("La commande canonique doit être validée avant son exécution.");

        void LogImport(string source, SnapshotResult result) =>
            logger.LogInformation("Import {Source} {BatchId} révision {Revision} {Outcome}. {Count} observations.",
                source, result.BatchId, result.Revision, result.Outcome, result.Observations);
    }
}
