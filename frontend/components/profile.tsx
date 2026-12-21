import Link from "next/link";
import { ArrowLeft, ArrowRight, ArrowUpRight, Network } from "lucide-react";
import { entityPath, externalLink, graphPath, isCanonicalEntityId, sourcePath, type CanonicalEntity, type Decision, type Entity, type Position, type Related } from "@/lib/api";
import { displayStatus, formatCivilDate, formatDate } from "@/lib/format";
import { Empty, EntityIcon, kindLabels } from "./directory";
import { AttestedPeriodDetails, DeclaredDate, DeclaredRetention, EvidenceList } from "./evidence";

const statusLabels = {
  observed: "Fonction observée",
  "observed-current": "Fonction observée en cours",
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
const canonicalIdentityLabels = { corroborated: "Identité corroborée", provisional: "Identité provisoire" };
export const declaredPositionLabels: Record<string, string> = {
  declared_profession: "Profession déclarée",
  professional: "Activité professionnelle déclarée",
  parliamentary_collaboration: "Collaboration parlementaire déclarée",
  elected_mandate: "Mandat déclaré",
  public_mandate: "Mandat déclaré",
};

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
        <Link className="button button-outline" href={graphPath(entity)} prefetch={isCanonicalEntityId(entity.id) ? false : undefined}><Network size={18} aria-hidden="true" /> Explorer les liens</Link>
      </header>
    </>
  );
}

export function CanonicalProfileSource({ entity, showIdentityStatus = true }: { entity: CanonicalEntity; showIdentityStatus?: boolean }) {
  const documentUrl = externalLink(entity.documentUrl);
  const identity = entity.identityState === "corroborated" || entity.identityState === "provisional" ? canonicalIdentityLabels[entity.identityState] : null;

  return (
    <aside className="profile-sidebar">
      <h2>Source de la fiche</h2>
      <h3>{documentUrl ? <a className="text-link" href={documentUrl}>{entity.document} <ArrowUpRight size={16} aria-hidden="true" /></a> : entity.document}</h3>
      <dl className="metadata">
        {showIdentityStatus && identity && <div><dt>État du rapprochement</dt><dd>{identity}</dd></div>}
        {entity.declaredProfessions?.map((profession) => (
          <div className="metadata-full" key={profession.sourceReference}>
            <dt>Profession déclarée</dt>
            <dd>{profession.label}{profession.sourceReference && <>{" "}
              <Link className="text-link" href={sourcePath(profession.sourceReference)} prefetch={false}>Source de la profession déclarée</Link>
            </>}</dd>
          </div>
        ))}
        {entity.parliamentaryMandates?.map((mandate) => (
          <div className="metadata-full" key={mandate.sourceReference}>
            <dt>Mandat parlementaire</dt>
            <dd><Link className="text-link" href={entityPath({ kind: "organization", id: mandate.chamberId })} prefetch={false}>{mandate.label}</Link>
              {mandate.sourceReference && <> · <Link className="text-link" href={sourcePath(mandate.sourceReference)} prefetch={false}>Source du mandat</Link></>}
            </dd>
          </div>
        ))}
        <div><dt>Producteur</dt><dd>{entity.producer}</dd></div>
        {entity.observedOn && <div><dt>Observation</dt><dd>{formatDate(entity.observedOn)}</dd></div>}
        {entity.documentVersion && <div><dt>Version</dt><dd>{entity.documentVersion}</dd></div>}
        {entity.license && <div><dt>Licence</dt><dd>{entity.license}</dd></div>}
        {entity.locator && <div className="metadata-full"><dt>Localisation dans le document</dt><dd>{entity.locator}</dd></div>}
      </dl>
      {entity.sourceReference && <Link className="text-link" href={sourcePath(entity.sourceReference)} prefetch={false}>Voir la référence documentaire <ArrowRight size={16} aria-hidden="true" /></Link>}
    </aside>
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
        const hearing = position.hearing;
        const reference = position.affiliationRole === "reference";
        const principal = position.sources[0];
        const declared = position.status === "declared" || position.kind === "declared_profession" || principal?.isDeclaredPosition;
        const temporalStatus = position.temporalStatus ?? principal?.positionStatus;
        const publication = position.publishedAt ?? principal?.publishedAt;
        let label = displayStatus(position.status, statusLabels);
        if (hearing) label = "Affiliation citée en audition";
        else if (reference) label = "Fonction indiquée dans l’annuaire officiel";
        else if (declared && (position.status === "planned" || temporalStatus === "planned")) label = "Projet déclaré";
        else if (declared) label = declaredPositionLabels[position.kind ?? ""] ?? "Fonction déclarée";
        const counterpart = entity.kind === "person" ? position.employer ?? position.organization : position.person;
        return (
          <li key={position.factId ?? `${position.id}:${position.employer?.id ?? position.organization?.id}:${position.startDate}:${position.endDate}:${position.title}`}>
            <div className="position-tags">
              <span className="tag">{label}</span>
              {declared && !hearing && !reference && temporalStatus && temporalStatus !== "planned" && (
                <span className="tag">{displayStatus(temporalStatus, statusLabels)}</span>
              )}
              {position.sector && <span className="tag">{displayStatus(position.sector, sectorLabels)}</span>}
            </div>
            <h3>{position.title}</h3>
            {counterpart && <Link className="text-link" href={entityPath(counterpart)}>{counterpart.name} <ArrowRight size={16} aria-hidden="true" /></Link>}
            {(position.legalIdentity || position.employer?.kind === "person") && position.organization && (
              <p>Organisation citée dans la pièce : <Link className="text-link" href={entityPath(position.organization)}>{position.organization.name}</Link></p>
            )}
            <dl className="position-dates">
              {hearing ? <>
                <div><dt>Date de l’audition</dt><dd>{hearing.on ? formatCivilDate(hearing.on) : "Non établie"}</dd></div>
                {position.observedAt && <div><dt>Observation documentaire</dt><dd>{formatCivilDate(position.observedAt)}</dd></div>}
              </> : <>
                {position.mandatePeriod && <AttestedPeriodDetails period={position.mandatePeriod} label="du mandat" />}
                {position.functionPeriod ? <AttestedPeriodDetails period={position.functionPeriod} label="de la fonction" /> : <>
                  <div><dt>{declared ? "Début déclaré" : "Début"}</dt><dd><DeclaredDate value={position.startDate} raw={position.startDateRaw} precision={position.startPrecision} /></dd></div>
                  <div><dt>{declared ? "Fin déclarée" : "Fin"}</dt><dd><DeclaredDate value={position.endDate} raw={position.endDateRaw} precision={position.endPrecision} /></dd></div>
                </>}
                {declared && typeof position.declaredRetained === "boolean" && <DeclaredRetention value={position.declaredRetained} />}
                {position.filedAt && <div><dt>Dépôt de la déclaration</dt><dd><DeclaredDate value={position.filedAt} precision={position.filedPrecision} /></dd></div>}
                <div><dt>{reference ? "Observation dans l’annuaire" : "Observation"}</dt><dd>{formatCivilDate(position.observedAt)}</dd></div>
              </>}
              {publication && <div><dt>{hearing ? "Publication du document" : "Publication"}</dt><dd>{formatCivilDate(publication)}</dd></div>}
            </dl>
            {hearing && <p className="note">Période d’exercice indéterminée dans cette pièce.</p>}
            {!hearing && position.dateConflict && <p className="note">{declared ? "Les dates déclarées sont contradictoires." : "Les dates documentées sont contradictoires."}</p>}
            <EvidenceList sources={position.sources} />
            {position.legalIdentity && <EvidenceList sources={position.legalIdentity.sources} label={`Unité légale SIREN ${position.legalIdentity.siren}`} />}
          </li>
        );
      })}
    </ol>
  );
}

export function Hierarchy({ related, empty }: { related: Related[]; empty: string }) {
  if (related.length === 0) return <Empty>{empty}</Empty>;
  return (
    <ul className="hierarchy">
      {related.map((entity) => (
        <li key={entity.id}>
          <Link className="text-link" href={entityPath(entity)}>{entity.name} <ArrowRight size={16} aria-hidden="true" /></Link>
          {entity.directoryGrouping && <p className="note">Classement dans l’annuaire</p>}
          <EvidenceList sources={entity.sources} />
        </li>
      ))}
    </ul>
  );
}

const decisionLabels: Partial<Record<string, string>> = {
  nomination: "Nomination",
  fin_fonctions: "Fin de fonctions",
  delegation_signature: "Délégation de signature",
  maintien_detachement: "Maintien en détachement",
};

function TimingProof({ proof }: { proof: NonNullable<Decision["timingEvidence"]> }) {
  const archive = externalLink(proof.url);
  return (
    <details className="timing-proof">
      <summary>Articles vérifiés ({proof.sections.length})</summary>
      <p>{proof.origin === "archived"
        ? "Le registre historique indique les articles contrôlés. Il ne contient pas les citations intégrales ni une seconde lecture indépendante."
        : "Deux lectures indépendantes concordent pour chaque article de cette édition."}</p>
      <p>{archive ? <a href={archive}>Édition consultée</a> : "Édition consultée"} · {proof.documentKey} · {proof.version}</p>
      <p>Collectée le {formatDate(proof.collectedAt)} · {proof.license}</p>
      <p>SHA-256 de l’édition <code>{proof.sha256}</code></p>
      <p>Attestation du {formatDate(proof.observedAt)} · <code>{proof.id}</code></p>
      <ol>
        {proof.sections.map((part) => {
          const record = externalLink(part.recordUrl);
          return (
            <li key={part.id}>
              {record ? <a href={record}>{part.id}</a> : part.id}
              {part.locator !== part.id && <p>{part.locator}</p>}
              {part.citations.map((line) => <blockquote key={line.passage}>
                <small>Passage {line.passage}</small> {line.citation}
              </blockquote>)}
              {part.sha256 && <p>SHA-256 des passages <code>{part.sha256}</code></p>}
              {part.reading && part.verification && <>
                <p>Lecture <code>{part.reading}</code></p>
                <p>Vérification <code>{part.verification}</code></p>
              </>}
            </li>
          );
        })}
      </ol>
    </details>
  );
}

export function Decisions({ decisions, heading: Heading = "h3" }: { decisions: Decision[]; heading?: "h2" | "h3" }) {
  return (
    <ol className="timeline">
      {decisions.map((decision) => (
        <li key={decision.id}>
          <div className="position-tags">
            <span className="tag">{decisionLabels[decision.kind] ?? "Mesure officielle"}</span>
          </div>
          <Heading>{decision.title}</Heading>
          {decision.governmentRole && decision.governmentRole !== decision.extractedRoleTitle && <p>{decision.governmentRole}</p>}
          {decision.extractedRoleTitle && <p><strong>Fonction extraite</strong> {decision.extractedRoleTitle}</p>}
          {decision.contextExcerpt && <blockquote>{decision.contextExcerpt}</blockquote>}
          {decision.excerpt && <blockquote>{decision.excerpt}</blockquote>}
          <dl className="position-dates">
            <div><dt>Signature</dt><dd>{formatDate(decision.signedAt)}</dd></div>
            <div><dt>Publication</dt><dd>{formatDate(decision.publishedAt)}</dd></div>
            <div><dt>Prise d’effet</dt><dd>
              {!decision.effectiveAt && decision.timingEvidence
                ? decision.timingEvidence.origin === "corroborated"
                  ? "Aucune date précisée dans l’acte"
                  : "Aucune date signalée dans le registre historique"
                : formatDate(decision.effectiveAt)}
            </dd></div>
            {decision.nor && <div><dt>NOR</dt><dd>{decision.nor}</dd></div>}
          </dl>
          {!decision.effectiveAt && decision.timingEvidence && <TimingProof proof={decision.timingEvidence} />}
          <EvidenceList sources={decision.sources} />
        </li>
      ))}
    </ol>
  );
}
