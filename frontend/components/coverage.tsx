import { Building2, FileText, GitFork, IdCard, UsersRound } from "lucide-react";
import { type Publication, type SourceCheck, type Statistics } from "@/lib/canonical-publication";
import { formatDate, formatNumber } from "@/lib/format";
import { Empty } from "./directory";

const indicators = [
  { key: "organizations", title: "Fiches d’organisation", Icon: Building2 },
  { key: "persons", title: "Fiches individuelles", Icon: UsersRound },
  { key: "positions", title: "Fonctions", Icon: IdCard },
  { key: "hierarchyLinks", title: "Liens hiérarchiques", Icon: GitFork },
  { key: "sources", title: "Sources importées", Icon: FileText },
] as const;

const sourceNames: Record<string, string> = {
  dila: "DILA",
  hatvp: "Déclarations d’intérêts HATVP",
  "hatvp-parliament-proofs": "Identifiants parlementaires HATVP",
  lobbying: "Répertoire des représentants d’intérêts HATVP",
  jorf: "Journal officiel",
  entreprises: "Recherche d’entreprises",
  bodacc: "Mandats corroborés par le BODACC",
  decp: "Commande publique",
  ethics: "Avis déontologiques",
  recusals: "Registre des déports",
  "recusals-stock": "Décrets de déport au Journal officiel",
  assemblee: "Assemblée nationale",
  "assemblee-archives": "Archives de l’Assemblée nationale",
  senat: "Sénat",
  "assemblee-votes": "Votes de l’Assemblée nationale",
  "senat-votes": "Votes du Sénat",
  "assemblee-amendments": "Amendements de l’Assemblée nationale",
  "senat-amendments": "Amendements du Sénat",
  biographies: "Notices biographiques officielles",
  "ecologie-biographies": "Notices de la Transition écologique",
  "bercy-biographies": "Nominations de Bercy",
  "idf-regional-councillors": "Conseil régional d’Île-de-France",
  "rne-regional-councillors": "Conseillers régionaux (RNE)",
  "morbihan-energies-committee": "Comité syndical de Morbihan Énergies",
  "documented-transitions": "Parcours professionnels documentés",
};

const utcDateTime = new Intl.DateTimeFormat("fr-FR", { dateStyle: "medium", timeStyle: "short", timeZone: "UTC" });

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

export function latestPublication(items: Publication[]) {
  return items.reduce<string | null>((latest, item) => {
    const publication = item.publishedAt;
    if (publication && (!latest || Date.parse(publication) > Date.parse(latest))) return publication;
    return latest;
  }, null);
}

export function Publications({ items }: { items: Publication[] }) {
  if (items.length === 0) return <Empty>Aucune édition validée.</Empty>;
  return (
    <ul className="imports">
      {items.map((item) => (
        <li key={item.source}>
          <div className="card-title"><h3>{sourceNames[item.source] ?? item.source}</h3>
            <span className="tag">{item.publicationFailed ? "Publication en échec"
              : item.publicationAwaitingSend && item.projectionAwaitingReceipt ? "Envoi et mise à jour en attente"
              : item.projectionAwaitingReceipt ? "Mise à jour des données en attente"
                : item.projectionPending ? "En attente de publication" : "Publié"}</span></div>
          <dl className="metadata">
            <div><dt>Dernière édition validée</dt><dd>{formatDate(item.acceptedAt)}</dd></div>
            {item.projectionPendingSince && <div><dt>Publication en attente depuis</dt><dd>
              <time dateTime={item.projectionPendingSince}>{utcDateTime.format(new Date(item.projectionPendingSince))} UTC</time>
            </dd></div>}
            {item.editionOn && <div><dt>Date de cette édition à la source</dt><dd>{formatDate(item.editionOn)}</dd></div>}
            {item.publishedAt && <div><dt>Dernière publication sur Demotrack</dt><dd>{formatDate(item.publishedAt)}</dd></div>}
            {item.received != null && <div><dt>Lignes reçues</dt><dd>{formatNumber(item.received)}</dd></div>}
            {item.rejected != null && <div><dt>Lignes rejetées</dt><dd>{formatNumber(item.rejected)}</dd></div>}
          </dl>
        </li>
      ))}
    </ul>
  );
}

const checkStatuses: Record<SourceCheck["status"], string> = {
  running: "Contrôle en cours",
  interrupted: "Contrôle interrompu",
  "rate-limited": "Collecte différée par le producteur",
  pending: "Premier contrôle attendu",
  "catch-up": "Éditions en cours de rattrapage",
  incomplete: "Couverture incomplète",
  failed: "Contrôle en échec",
  late: "Contrôle en retard",
  checked: "Vérifiée",
};

export function SourceChecks({ checks }: { checks: SourceCheck[] }) {
  if (checks.length === 0) return <Empty>Aucun contrôle de source enregistré.</Empty>;
  return (
    <dl className="definitions">
      {checks.map((check) => (
        <div key={`${check.source}:${check.selector ?? ""}`}>
          <dt>{sourceNames[check.source] ?? check.source}{check.selector && check.selector !== "auto" && ` · ${check.selector}`}</dt>
          <dd>
            {check.checkedAt && <><time dateTime={check.checkedAt}>{formatDate(check.checkedAt)}</time> · </>}
            {checkStatuses[check.status]}
            {(check.status === "failed" || check.status === "incomplete" || check.status === "catch-up") && check.lastSuccessAt && (
              <> · Dernier contrôle réussi le <time dateTime={check.lastSuccessAt}>{formatDate(check.lastSuccessAt)}</time></>
            )}
            {check.nextDueAt && Number.isFinite(Date.parse(check.nextDueAt)) && (
              <> · Prochaine échéance <time dateTime={check.nextDueAt}>{utcDateTime.format(new Date(check.nextDueAt))} UTC</time></>
            )}
          </dd>
        </div>
      ))}
    </dl>
  );
}
