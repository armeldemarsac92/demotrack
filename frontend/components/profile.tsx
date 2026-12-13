import Link from "next/link";
import { ArrowLeft, ArrowRight, Network } from "lucide-react";
import { entityPath, graphPath, type Decision, type Entity, type Position, withQuery } from "@/lib/api";
import { displayStatus, formatCivilDate, formatDate } from "@/lib/format";
import { Empty, EntityIcon, kindLabels } from "./directory";
import { EvidenceList } from "./evidence";

const statusLabels = {
  observed: "Fonction observée",
  current: "Fonction en cours",
  ended: "Fonction terminée",
  historical: "Fonction passée",
  appointed: "Nomination",
  declared: "Fonction déclarée",
  "parliamentary-mandate": "Mandat parlementaire",
  documented: "Fonction documentée",
  planned: "Fonction envisagée",
  unknown: "Statut inconnu",
};

const sectorLabels = { public: "Secteur public", private: "Secteur privé" };

export function ProfileHeader({ entity }: { entity: Entity }) {
  return (
    <>
      <Link className="back-link" href={entity.kind === "person" ? "/personnes" : "/annuaire"}><ArrowLeft size={17} aria-hidden="true" /> {entity.kind === "person" ? "Les personnes" : "L’annuaire"}</Link>
      <header className="page-heading profile-heading">
        <div>
          <div className="overline"><EntityIcon kind={entity.kind} /> {kindLabels[entity.kind]}</div>
          <h1>{entity.name}</h1>
          {entity.subtitle && <p>{entity.subtitle}</p>}
        </div>
        <Link className="button button-outline" href={graphPath(entity)}><Network size={18} aria-hidden="true" /> Explorer les liens</Link>
      </header>
    </>
  );
}

export function Timeline({ positions, entity, preserveOrder = false }: { positions: Position[]; entity: Entity; preserveOrder?: boolean }) {
  if (positions.length === 0) return <Empty>Aucune fonction documentée sur cette fiche.</Empty>;
  const chronology = preserveOrder ? positions : [...positions].sort((a, b) => {
    const knownA = a.startDate ?? "";
    const knownB = b.startDate ?? "";
    return knownB.localeCompare(knownA) || (b.observedAt ?? "").localeCompare(a.observedAt ?? "");
  });

  return (
    <ol className="timeline">
      {chronology.map((position) => {
        const counterpart = entity.kind === "person" ? position.employer ?? position.organization : position.person;
        const legalUnitPath = position.municipalMandate && entityPath({ id: position.municipalMandate.legalUnitId, kind: "organization" });
        const appointmentDates = [...new Set(position.sources.flatMap(({ appointmentEffectiveOn }) =>
          appointmentEffectiveOn ? [appointmentEffectiveOn] : [],
        ))];
        return (
          <li key={`${position.id}:${position.employer?.id ?? position.organization?.id}:${position.startDate}:${position.endDate}:${position.title}`}>
            <div className="position-tags">
              <span className="tag">{displayStatus(position.status, statusLabels)}</span>
              {position.sector && <span className="tag">{displayStatus(position.sector, sectorLabels)}</span>}
              {position.sources.some((evidence) => evidence.corporateMandateCorroboration) && <span className="tag">Mandat social corroboré</span>}
            </div>
            <h3>{position.title}</h3>
            {counterpart && <Link className="text-link" href={entityPath(counterpart)}>{counterpart.name} <ArrowRight size={16} aria-hidden="true" /></Link>}
            {position.municipalMandate && legalUnitPath && <p>
              <Link className="text-link" href={legalUnitPath}>Commune · SIREN {position.municipalMandate.siren}</Link>
              {" · "}<Link className="text-link" href={withQuery(`${legalUnitPath}/marches`, { role: "buyer" })}>Marchés publics de la commune</Link>
            </p>}
            <dl className="position-dates">
              <div><dt>Début</dt><dd>{formatCivilDate(position.startDate)}</dd></div>
              <div><dt>Fin</dt><dd>{formatCivilDate(position.endDate)}</dd></div>
              <div><dt>Observation</dt><dd>{formatDate(position.observedAt)}</dd></div>
              {position.affiliationHearingOn && <div>
                <dt>Audition</dt>
                <dd>{formatCivilDate(position.affiliationHearingOn)}</dd>
              </div>}
              {appointmentDates.length > 0 && <div>
                <dt>Prise d’effet de la nomination</dt>
                <dd>{appointmentDates.map(formatCivilDate).join(" · ")}</dd>
              </div>}
            </dl>
            {position.dateConflict && <p className="note">Les dates déclarées sont contradictoires.</p>}
            <EvidenceList sources={position.sources} />
          </li>
        );
      })}
    </ol>
  );
}

const decisionLabels: Partial<Record<string, string>> = {
  nomination: "Nomination",
  fin_fonctions: "Fin de fonctions",
  delegation_signature: "Délégation de signature",
  maintien_detachement: "Maintien en détachement",
};

export function Decisions({ decisions }: { decisions: Decision[] }) {
  return (
    <ol className="timeline">
      {decisions.map((decision) => (
        <li key={decision.id}>
          <div className="position-tags">
            <span className="tag">{decisionLabels[decision.kind] ?? "Mesure officielle"}</span>
          </div>
          <h3>{decision.title}</h3>
          {decision.extractedRoleTitle && <p><strong>Fonction extraite</strong> {decision.extractedRoleTitle}</p>}
          {decision.contextExcerpt && <blockquote>{decision.contextExcerpt}</blockquote>}
          {decision.excerpt && <blockquote>{decision.excerpt}</blockquote>}
          <dl className="position-dates">
            <div><dt>Signature</dt><dd>{formatDate(decision.signedAt)}</dd></div>
            <div><dt>Publication</dt><dd>{formatDate(decision.publishedAt)}</dd></div>
            <div><dt>Prise d’effet</dt><dd>{formatDate(decision.effectiveAt)}</dd></div>
          </dl>
          <EvidenceList sources={decision.sources} />
        </li>
      ))}
    </ol>
  );
}
