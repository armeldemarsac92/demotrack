import Link from "next/link";
import { ArrowUpRight, ChevronDown, FileText } from "lucide-react";
import { externalLink, type Evidence } from "@/lib/api";
import { displayStatus, formatCivilDate, formatDate, formatNumber } from "@/lib/format";
import { sourcePermalink } from "@/lib/source-evidence";

const natureLabels = {
  fact: "Fait documenté",
  declaration: "Déclaration publiée",
  match: "Rapprochement",
  observation: "Observation documentaire",
  observed: "Observation documentaire",
  administrative: "Document administratif",
  "municipal-archive": "Correspondance communale archivée",
  "municipal-geography": "Code officiel géographique",
  "municipal-current": "Fiche communale BANATIC",
  "official-act": "Acte officiel",
  "legal-register": "Registre d’entreprises",
  "parliamentary-record": "Document parlementaire",
  "institutional-identifier": "Identifiant parlementaire attesté",
  "institutional-biography": "Notice institutionnelle",
  "procurement-record": "Donnée de la commande publique",
  "ethics-opinion": "Référence d’un avis déontologique",
  recusal: "Mesure officielle de prévention",
};

function SourceLink({ value }: { value: string }) {
  if (!value?.trim()) return "Indisponible";
  const url = externalLink(value);
  if (!url) return value;
  return <a className="source-url" href={url}>{value} <ArrowUpRight size={14} aria-hidden="true" /></a>;
}

export function EvidenceDetails({ evidence, permalink = false }: { evidence: Evidence; permalink?: boolean }) {
  const href = permalink ? sourcePermalink(evidence) : null;
  return (
    <>
      <dl className="metadata">
        <div><dt>Producteur</dt><dd>{evidence.producer || "Non précisé"}</dd></div>
        <div><dt>Jeu de données</dt><dd>{evidence.dataset || "Non précisé"}</dd></div>
        <div><dt>{evidence.observationKey ? "Référence du document" : "Identifiant source"}</dt><dd>{evidence.externalId || "Non précisé"}</dd></div>
        {evidence.observationKey && <div><dt>Identifiant de l’observation</dt><dd>{evidence.observationKey}</dd></div>}
        <div><dt>Nature</dt><dd>{evidence.nature ? displayStatus(evidence.nature, natureLabels) : "Non précisée"}</dd></div>
        <div><dt>Publication</dt><dd>{formatDate(evidence.publishedAt)}</dd></div>
        {evidence.observedAt && <div><dt>Observation</dt><dd>{formatDate(evidence.observedAt)}</dd></div>}
        {evidence.electedAt && <div><dt>Date d’élection</dt><dd>{formatDate(evidence.electedAt)}</dd></div>}
        {evidence.sourceStatus && <div><dt>Statut dans la source</dt><dd>{evidence.sourceStatus}</dd></div>}
        {evidence.updatedAt && <div><dt>Mise à jour de la source</dt><dd>{formatDate(evidence.updatedAt)}</dd></div>}
        {evidence.declarationId && <div className="metadata-full"><dt>Identifiant HATVP</dt><dd>{evidence.declarationId}</dd></div>}
        {evidence.declarationVersion && <div><dt>Version HATVP</dt><dd>{evidence.declarationVersion}</dd></div>}
        {evidence.filedAt && <div><dt>Dépôt de la déclaration</dt><dd>{formatCivilDate(evidence.filedAt)}</dd></div>}
        {typeof evidence.declaredRetained === "boolean" && <div>
          <dt>Poursuite envisagée pendant le mandat</dt>
          <dd>{evidence.declaredRetained ? "Case cochée" : "Case non cochée"}</dd>
        </div>}
        {evidence.declaredStartDate && <div><dt>Début déclaré</dt><dd>{formatCivilDate(evidence.declaredStartDate)}</dd></div>}
        {evidence.declaredEndDate && <div><dt>Fin déclarée</dt><dd>{formatCivilDate(evidence.declaredEndDate)}</dd></div>}
        {evidence.version && <div><dt>{evidence.declarationVersion ? "Version du document" : "Version"}</dt><dd>{evidence.version}</dd></div>}
        {evidence.revision != null && <div><dt>Révision</dt><dd>{evidence.revision}</dd></div>}
        <div><dt>Collecte</dt><dd>{formatDate(evidence.collectedAt)}</dd></div>
        <div><dt>Licence</dt><dd>{evidence.license || "Non précisée"}</dd></div>
        <div><dt>Fichier</dt><dd>{evidence.filename || "Non précisé"}</dd></div>
        <div className="metadata-full"><dt>Localisation dans le document</dt><dd>
          {evidence.locators?.join(" · ") || evidence.locator || "Non précisée"}
        </dd></div>
        <div className="metadata-full"><dt>URL originale</dt><dd><SourceLink value={evidence.url} /></dd></div>
        {evidence.recordUrl && evidence.recordUrl !== evidence.url && <div className="metadata-full">
          <dt>URL de la notice</dt><dd><SourceLink value={evidence.recordUrl} /></dd>
        </div>}
      </dl>
      {evidence.excerpt && <blockquote>{evidence.excerpt}</blockquote>}
      {!!evidence.references?.length && <div className="metadata-full">
        <p>Textes cités par la source</p>
        <ul>{evidence.references.map((reference) => <li key={reference}><SourceLink value={reference} /></li>)}</ul>
      </div>}
      {href && (
        <Link className="text-link" href={href} prefetch={false}>Lien vers la référence <ArrowUpRight size={15} aria-hidden="true" /></Link>
      )}
    </>
  );
}

export function EvidenceList({ sources, label, open }: { sources: Evidence[]; label?: string; open?: boolean }) {
  if (sources.length === 0) return <p className="muted note">Aucune référence associée.</p>;
  return (
    <details className="evidence" open={open}>
      <summary>
        <FileText size={17} aria-hidden="true" />
        {label || (sources.length === 1 ? "Voir la preuve" : `Voir les ${formatNumber(sources.length)} preuves`)}
        <ChevronDown className="evidence-chevron" size={17} aria-hidden="true" />
      </summary>
      <div className="evidence-body">
        <ul className="evidence-list">
          {sources.map((evidence, index) => (
            <li key={`${evidence.id}:${index}`}>
              <h4>{evidence.title}</h4>
              <EvidenceDetails evidence={evidence} permalink />
            </li>
          ))}
        </ul>
      </div>
    </details>
  );
}
