import Link from "next/link";
import { ArrowUpRight, ChevronDown, FileText } from "lucide-react";
import { entityPath, externalLink, sourcePath, type AttestedPeriod, type Evidence, type PositionRevisionEvidence } from "@/lib/api";
import { displayStatus, formatCivilDate, formatDate, formatNumber } from "@/lib/format";
import { documentarySourceLabels, sourcePermalink } from "@/lib/source-evidence";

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

const datePrecisionLabels = {
  year: "à l’année près",
  month: "au mois près",
  day: "au jour près",
  second: "à la seconde près",
};

export function DeclaredDate({ value, raw, precision }: {
  value?: string | null;
  raw?: string | null;
  precision?: Evidence["declaredStartDatePrecision"];
}) {
  return <>{raw || formatCivilDate(value, precision)}{(raw || value) && precision && (
    <span className="muted"> · {datePrecisionLabels[precision]}</span>
  )}</>;
}

export function DeclaredRetention({ value }: { value?: boolean | null }) {
  return <div>
    <dt>Poursuite envisagée pendant le mandat</dt>
    <dd>{value == null ? "Case absente" : value ? "Case cochée" : "Case non cochée"}</dd>
  </div>;
}

export function AttestedPeriodDetails({ period, label, showLocators = false }: {
  period: AttestedPeriod;
  label: "du mandat" | "de la fonction";
  showLocators?: boolean;
}) {
  return <>
    <div><dt>Début {label}</dt><dd>
      <DeclaredDate value={period.startsOn} raw={period.startRaw} precision={period.startPrecision} />
      {showLocators && period.startLocator && <span className="muted"> · {period.startLocator}</span>}
    </dd></div>
    <div><dt>Fin {label}</dt><dd>
      {period.endsOn || period.endRaw ? <DeclaredDate value={period.endsOn} raw={period.endRaw} precision={period.endPrecision} /> : "Non renseignée"}
      {showLocators && period.endLocator && <span className="muted"> · {period.endLocator}</span>}
    </dd></div>
  </>;
}

function SourceLink({ value }: { value: string }) {
  if (!value?.trim()) return "Indisponible";
  const url = externalLink(value);
  if (!url) return value;
  return <a className="source-url" href={url}>{value} <ArrowUpRight size={14} aria-hidden="true" /></a>;
}

const correctedFieldLabels = {
  debut: "Début",
  fin: "Fin",
  fonction: "Fonction",
  organisme: "Organisme",
};

function CorrectionHistory({ pieces }: { pieces: PositionRevisionEvidence[] }) {
  return <section className="timing-proof" aria-label="Pièces de l’exercice rectifié">
    <p><strong>Exercice rectifié</strong></p>
    <p className="note">La pièce principale porte la rectification. Les pièces antérieures attestent les éléments qui restent valides.</p>
    <ul className="evidence-list">
      {pieces.map((piece, index) => <li key={`${piece.sha256}:${index}`}>
        <p><strong>{piece.title}</strong></p>
        <dl className="metadata">
          <div className="metadata-full"><dt>Champs rectifiés</dt><dd>{piece.correctedFields.map(field => correctedFieldLabels[field]).join(" · ")}</dd></div>
          <div><dt>Producteur</dt><dd>{piece.producer || "Non précisé"}</dd></div>
          <div><dt>Publication</dt><dd>{formatDate(piece.publishedAt)}</dd></div>
          <div><dt>Collecte</dt><dd>{formatDate(piece.collectedAt)}</dd></div>
          <div><dt>Version</dt><dd>{piece.version}</dd></div>
          <div className="metadata-full"><dt>Localisation dans le document</dt><dd>{piece.locator}</dd></div>
          <div className="metadata-full"><dt>Empreinte SHA-256 du document</dt><dd><code>{piece.sha256}</code></dd></div>
          <div className="metadata-full"><dt>Licence</dt><dd>{piece.license || "Non précisée"}</dd></div>
          <div className="metadata-full"><dt>URL originale</dt><dd><SourceLink value={piece.url} /></dd></div>
        </dl>
      </li>)}
    </ul>
  </section>;
}

export function EvidenceDetails({ evidence, permalink = false }: { evidence: Evidence; permalink?: boolean }) {
  const href = permalink && evidence.publicReference !== false && evidence.id
    ? sourcePermalink(evidence) : null;
  const showsDeclaredRetention = evidence.dataset !== "lobbying" &&
    ((!evidence.isDeclarationReading && evidence.isDeclaredPosition) || typeof evidence.declaredRetained === "boolean");
  const appointment = evidence.positionEvidenceKind === "appointment";
  const hearing = evidence.isHearing || !!evidence.hearingAt;
  const declared = evidence.isDeclaredPosition || evidence.nature === "declaration";
  const positionDates = evidence.positionTitle && !appointment && !hearing && !evidence.functionPeriod;
  const showsDeclaredStart = evidence.declaredStartDate || evidence.declaredStartDateRaw;
  const showsDeclaredEnd = evidence.declaredEndDate || evidence.declaredEndDateRaw;
  const effectiveOn = evidence.positionEffectiveOn ?? evidence.effectiveOn;
  return (
    <>
      <dl className="metadata">
        {evidence.positionEvidenceKind && <div><dt>Rôle de la pièce</dt><dd>{displayStatus(evidence.positionEvidenceKind, {
          position: "Pièce principale", "corroborating-position": "Pièce d’appui", appointment: "Nomination citée",
        })}</dd></div>}
        <div><dt>Producteur</dt><dd>{evidence.producer || "Non précisé"}</dd></div>
        <div><dt>Jeu de données</dt><dd>{(documentarySourceLabels[evidence.dataset] ?? evidence.dataset) || "Non précisé"}</dd></div>
        <div><dt>{evidence.observationKey ? "Référence du document" : "Identifiant source"}</dt><dd>{evidence.externalId || "Non précisé"}</dd></div>
        {evidence.observationKey && <div><dt>Identifiant de l’observation</dt><dd>{evidence.observationKey}</dd></div>}
        <div><dt>Nature</dt><dd>{evidence.nature ? displayStatus(evidence.nature, natureLabels) : "Non précisée"}</dd></div>
        {evidence.depositType?.trim() && <div><dt>Type de dépôt</dt><dd>{evidence.depositType}</dd></div>}
        {evidence.closure?.date && <>
          <div><dt>Date de clôture des comptes</dt><dd><DeclaredDate value={evidence.closure.date} precision={evidence.closure.precision} /></dd></div>
          {evidence.closure.raw?.trim() && <div><dt>Valeur de clôture dans la source</dt><dd>{evidence.closure.raw}</dd></div>}
          {evidence.closure.locator?.trim() && <div className="metadata-full"><dt>Localisation de la date de clôture dans le document</dt><dd>{evidence.closure.locator}</dd></div>}
        </>}
        <div><dt>Publication</dt><dd>{formatDate(evidence.publishedAt)}</dd></div>
        {evidence.observedAt && <div><dt>Observation</dt><dd>{formatDate(evidence.observedAt)}</dd></div>}
        {evidence.electedAt && <div><dt>Date d’élection</dt><dd>{formatDate(evidence.electedAt)}</dd></div>}
        {evidence.sourceStatus && <div><dt>Statut dans la source</dt><dd>{evidence.sourceStatus}</dd></div>}
        {evidence.updatedAt && <div><dt>Mise à jour de la source</dt><dd>{formatDate(evidence.updatedAt)}</dd></div>}
        {evidence.declarationId && <div className="metadata-full"><dt>Identifiant de la déclaration</dt><dd>{evidence.declarationId}</dd></div>}
        {evidence.declarationVersion && <div><dt>Version de la déclaration</dt><dd>{evidence.declarationVersion}</dd></div>}
        {evidence.filedAt && <div><dt>Dépôt de la déclaration</dt><dd><DeclaredDate value={evidence.filedAt} precision={evidence.filedPrecision} /></dd></div>}
        {showsDeclaredRetention && (
          <DeclaredRetention value={evidence.declaredRetained} />
        )}
        {showsDeclaredStart && <div>
          <dt>Début déclaré</dt>
          <dd><DeclaredDate value={evidence.declaredStartDate} raw={evidence.declaredStartDateRaw} precision={evidence.declaredStartDatePrecision} /></dd>
        </div>}
        {showsDeclaredEnd && <div>
          <dt>Fin déclarée</dt>
          <dd><DeclaredDate value={evidence.declaredEndDate} raw={evidence.declaredEndDateRaw} precision={evidence.declaredEndDatePrecision} /></dd>
        </div>}
        {evidence.mandatePeriod && <AttestedPeriodDetails period={evidence.mandatePeriod} label="du mandat" showLocators />}
        {evidence.functionPeriod && <AttestedPeriodDetails period={evidence.functionPeriod} label="de la fonction" showLocators />}
        {evidence.positionSector && <div><dt>Secteur</dt><dd>{displayStatus(evidence.positionSector, {
          public: "Public", private: "Privé", unknown: "Non précisé",
        })}</dd></div>}
        {evidence.positionSiren && <div><dt>SIREN de l’organisme</dt><dd>{evidence.positionSiren}</dd></div>}
        {evidence.positionTitle && <div><dt>{appointment ? "Décision citée" : "Fonction citée"}</dt><dd>{evidence.positionTitle}</dd></div>}
        {evidence.positionOrganization && <div><dt>Organisation citée</dt><dd>{evidence.positionOrganizationId
          ? <Link className="text-link" href={entityPath({ kind: "organization", id: evidence.positionOrganizationId })} prefetch={false}>{evidence.positionOrganization}</Link>
          : evidence.positionOrganization}</dd></div>}
        {positionDates && !showsDeclaredStart && <div>
          <dt>{declared ? "Début déclaré" : "Début de la fonction"}</dt>
          <dd><DeclaredDate value={evidence.positionStartDate} raw={evidence.positionStartRaw} precision={evidence.positionStartPrecision} /></dd>
        </div>}
        {positionDates && !showsDeclaredEnd && <div>
          <dt>{declared ? "Fin déclarée" : "Fin de la fonction"}</dt>
          <dd><DeclaredDate value={evidence.positionEndDate} raw={evidence.positionEndRaw} precision={evidence.positionEndPrecision} /></dd>
        </div>}
        {hearing && <div><dt>Date de l’audition</dt><dd>{evidence.hearingAt ? formatCivilDate(evidence.hearingAt) : "Non établie"}</dd></div>}
        {(appointment || evidence.positionSignedAt) && <div><dt>Signature</dt><dd>{formatCivilDate(evidence.positionSignedAt)}</dd></div>}
        {(appointment || effectiveOn) && <div><dt>Prise d’effet</dt><dd>{formatCivilDate(effectiveOn)}</dd></div>}
        {!appointment && !hearing && evidence.positionStatus && <div><dt>Statut dans la pièce</dt><dd>{displayStatus(evidence.positionStatus, {
          "observed-current": "En cours lors de l’observation", ended: "Terminée", planned: "Envisagée", unknown: "Inconnu",
        })}</dd></div>}
        {evidence.version && <div><dt>{evidence.declarationVersion ? "Version du document" : "Version"}</dt><dd>{evidence.version}</dd></div>}
        {evidence.sha256 && <div className="metadata-full"><dt>Empreinte SHA-256 du document</dt><dd><code>{evidence.sha256}</code></dd></div>}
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
      {hearing && <p className="note">Période d’exercice indéterminée dans cette pièce.</p>}
      {evidence.positionDateConflict && !evidence.declaredDateConflict && <p className="note">{declared ? "Les dates déclarées sont contradictoires." : "Les dates de cette pièce sont contradictoires."}</p>}
      {evidence.declaredDateConflict && <p className="note">Les dates déclarées sont contradictoires.</p>}
      {evidence.originalSourceReference && (
        <p><Link className="text-link" href={sourcePath(evidence.originalSourceReference)} prefetch={false}>Ligne d’origine de la déclaration</Link></p>
      )}
      {evidence.declarationReference && (
        <p><Link className="text-link" href={sourcePath(evidence.declarationReference)} prefetch={false}>Preuve du dépôt de la déclaration</Link></p>
      )}
      {evidence.authorityExcerpt && <blockquote>{evidence.authorityExcerpt}</blockquote>}
      {evidence.contextExcerpt && <blockquote>{evidence.contextExcerpt}</blockquote>}
      {evidence.excerpt && <blockquote>{evidence.excerpt}</blockquote>}
      {evidence.signatureExcerpt && <blockquote>{evidence.signatureExcerpt}</blockquote>}
      {!!evidence.references?.length && <div className="metadata-full">
        <p>Textes cités par la source</p>
        <ul>{evidence.references.map((reference) => <li key={reference}><SourceLink value={reference} /></li>)}</ul>
      </div>}
      {!!evidence.correctionHistory?.length && <CorrectionHistory pieces={evidence.correctionHistory} />}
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
