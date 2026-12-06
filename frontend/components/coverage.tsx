import { Building2, FileText, GitFork, IdCard, UsersRound } from "lucide-react";
import { type ImportRun, type SourceCheck, type Statistics } from "@/lib/api";
import { displayStatus, formatDate, formatNumber } from "@/lib/format";
import { Empty } from "./directory";

const indicators = [
  { key: "organizations", title: "Fiches d’organisation", Icon: Building2 },
  { key: "persons", title: "Fiches individuelles", Icon: UsersRound },
  { key: "positions", title: "Fonctions", Icon: IdCard },
  { key: "hierarchyLinks", title: "Liens hiérarchiques", Icon: GitFork },
  { key: "sources", title: "Sources importées", Icon: FileText },
] as const;

const importStates = {
  completed: "Terminé",
  success: "Réussi",
  succeeded: "Réussi",
  published: "Publié",
  failed: "Échoué",
  cancelled: "Annulé",
  rejected: "Rejeté",
  running: "En cours",
  started: "En cours",
  accepted: "Validé, en attente de projection",
  superseded: "Remplacé par une version plus récente",
  unchanged: "Sans changement",
};

const sourceNames: Record<string, string> = {
  dila: "DILA",
  hatvp: "Déclarations d’intérêts HATVP",
  jorf: "Journal officiel",
  "jorf-history": "Stock historique du Journal officiel",
  entreprises: "Recherche d’entreprises",
  decp: "Commande publique",
  ethics: "Avis déontologiques",
  recusals: "Registre des déports",
};

export function Indicators({ statistics }: { statistics: Statistics }) {
  return (
    <dl className="indicators">
      {indicators.map(({ key, title, Icon }) => (
        <div key={key}>
          <Icon size={20} strokeWidth={1.6} aria-hidden="true" />
          <dt>{title}</dt>
          <dd>{formatNumber(statistics[key])}</dd>
        </div>
      ))}
    </dl>
  );
}

export function latestSuccessfulImport(items: ImportRun[]) {
  return items.reduce<string | null>((latest, item) => {
    const publication = item.lastSuccessfulAt;
    if (publication && (!latest || Date.parse(publication) > Date.parse(latest))) return publication;
    return latest;
  }, null);
}

export function ImportRuns({ runs }: { runs: ImportRun[] }) {
  if (runs.length === 0) return <Empty>Aucun import enregistré.</Empty>;
  return (
    <ul className="imports">
      {runs.map((run, index) => (
        <li key={`${run.source}:${run.startedAt}:${index}`}>
          <div className="card-title"><h3>{sourceNames[run.source] ?? run.source}</h3><span className="tag">{displayStatus(run.status, importStates)}</span></div>
          <dl className="metadata">
            <div><dt>Début de l’import</dt><dd>{formatDate(run.startedAt)}</dd></div>
            <div><dt>Fin de l’import</dt><dd>{formatDate(run.finishedAt)}</dd></div>
            <div><dt>Version à la source</dt><dd>{formatDate(run.publishedAt)}</dd></div>
            <div><dt>{run.lastAcceptedAt ? "Dernière projection publiée" : "Dernier import réussi"}</dt><dd>{formatDate(run.lastSuccessfulAt)}</dd></div>
            {run.lastAcceptedAt && <div><dt>Dernière validation</dt><dd>{formatDate(run.lastAcceptedAt)}{run.projectionPending && " · En attente de projection"}</dd></div>}
            {run.projectionPending && run.acceptedPublishedAt && <div><dt>Date à la source de la version en attente</dt><dd>{formatDate(run.acceptedPublishedAt)}</dd></div>}
            <div><dt>Lignes reçues</dt><dd>{formatNumber(run.received)}</dd></div>
            <div><dt>Lignes valides</dt><dd>{formatNumber(run.valid)}</dd></div>
            <div><dt>Lignes rejetées</dt><dd>{formatNumber(run.rejected)}</dd></div>
            <div><dt>Éléments non résolus</dt><dd>{formatNumber(run.unresolved)}</dd></div>
            <div><dt>Doublons</dt><dd>{formatNumber(run.duplicates)}</dd></div>
            {run.contradictions != null && <div><dt>Périodes contradictoires</dt><dd>{formatNumber(run.contradictions)}</dd></div>}
          </dl>
        </li>
      ))}
    </ul>
  );
}

export function SourceChecks({ checks }: { checks: SourceCheck[] }) {
  if (checks.length === 0) return <Empty>Aucun contrôle de source enregistré.</Empty>;
  const dateTime = new Intl.DateTimeFormat("fr-FR", { dateStyle: "medium", timeStyle: "short", timeZone: "UTC" });
  return (
    <dl className="definitions">
      {checks.map((check) => (
        <div key={check.source}>
          <dt>{sourceNames[check.source] ?? check.source}</dt>
          <dd>
            {check.checkedAt && <><time dateTime={check.checkedAt}>{formatDate(check.checkedAt)}</time> · </>}
            {check.scheduleStatus === "running" ? "Contrôle en cours"
              : check.scheduleStatus === "interrupted" ? "Contrôle interrompu"
              : check.scheduleStatus === "late" ? "Contrôle en retard"
              : check.status === "checked" ? "Vérifiée"
              : check.status === "failed" ? "Contrôle en échec"
              : "Premier contrôle attendu"}
            {check.status === "failed" && check.lastSuccessAt && (
              <> · Dernier contrôle réussi le <time dateTime={check.lastSuccessAt}>{formatDate(check.lastSuccessAt)}</time></>
            )}
            {check.nextDueAt && Number.isFinite(Date.parse(check.nextDueAt)) && (
              <> · Prochaine échéance <time dateTime={check.nextDueAt}>{dateTime.format(new Date(check.nextDueAt))} UTC</time></>
            )}
          </dd>
        </div>
      ))}
    </dl>
  );
}
