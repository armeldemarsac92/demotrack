import Link from "next/link";
import { ArrowUpRight, ChevronDown, FileText } from "lucide-react";
import { externalLink, sourcePath, type Evidence } from "@/lib/api";
import { displayStatus, formatDate, formatNumber } from "@/lib/format";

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
  const url = externalLink(value);
  if (!url) return value;
  return <a className="source-url" href={url}>{value} <ArrowUpRight size={14} aria-hidden="true" /></a>;
}

export function EvidenceDetails({ evidence, permalink = false }: { evidence: Evidence; permalink?: boolean }) {
  return (
    <>
      <dl className="metadata">
        <div><dt>Producteur</dt><dd>{evidence.producer}</dd></div>
        <div><dt>Jeu de données</dt><dd>{evidence.dataset}</dd></div>
        <div><dt>Identifiant source</dt><dd>{evidence.externalId}</dd></div>
        <div><dt>Nature</dt><dd>{evidence.nature ? displayStatus(evidence.nature, natureLabels) : "Non précisée"}</dd></div>
        <div><dt>Publication</dt><dd>{formatDate(evidence.publishedAt)}</dd></div>
        {evidence.updatedAt && <div><dt>Mise à jour de la source</dt><dd>{formatDate(evidence.updatedAt)}</dd></div>}
        {evidence.filedAt && <div><dt>Dépôt de la déclaration</dt><dd>{formatDate(evidence.filedAt)}</dd></div>}
        {typeof evidence.declaredRetained === "boolean" && <div>
          <dt>Poursuite envisagée pendant le mandat</dt>
          <dd>{evidence.declaredRetained ? "Case cochée" : "Case non cochée"}</dd>
        </div>}
        {evidence.declaredStartDate && <div><dt>Début déclaré</dt><dd>{formatDate(evidence.declaredStartDate)}</dd></div>}
        {evidence.declaredEndDate && <div><dt>Fin déclarée</dt><dd>{formatDate(evidence.declaredEndDate)}</dd></div>}
        {evidence.version && <div><dt>Version</dt><dd>{evidence.version}</dd></div>}
        <div><dt>Collecte</dt><dd>{formatDate(evidence.collectedAt)}</dd></div>
        <div><dt>Licence</dt><dd>{evidence.license}</dd></div>
        <div><dt>Fichier</dt><dd>{evidence.filename || "Non précisé"}</dd></div>
        <div className="metadata-full"><dt>Localisation dans le document</dt><dd>
          {evidence.locators && evidence.locators.length > 1 ? evidence.locators.join(" · ") : evidence.locator || "Non précisée"}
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
      {permalink && evidence.publicReference !== false && (
        <Link className="text-link" href={sourcePath(evidence.id)} prefetch={evidence.id.startsWith("pg1:edge-") ? false : undefined}>Lien vers la référence <ArrowUpRight size={15} aria-hidden="true" /></Link>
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
