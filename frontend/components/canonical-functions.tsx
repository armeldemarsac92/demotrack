import Link from "next/link";
import { Empty, Pagination } from "@/components/directory";
import { AttestedPeriodDetails, DeclaredDate, DeclaredRetention, EvidenceList } from "@/components/evidence";
import { declaredPositionLabels } from "@/components/profile";
import { entityPath, externalLink, readCanonicalChronology, readCanonicalPositions, sourcePath, withQuery, type Entity } from "@/lib/api";
import { bodaccEvidence } from "@/lib/canonical-graph";
import { displayStatus, formatCivilDate } from "@/lib/format";
import { canonicalEvidence, readSourceSegment } from "@/lib/source-evidence";

const temporalStatusLabels = {
  "observed-current": "Fonction observée en cours",
  ended: "Fonction terminée",
  planned: "Fonction envisagée",
  unknown: "Statut inconnu",
};
const sectorLabels = { public: "Secteur public", private: "Secteur privé" };
const registryRoleLabels: Readonly<Partial<Record<string, string>>> = {
  registered_management: "Fonction dirigeante déclarée au répertoire HATVP",
  lobbying_representative: "Représentation d’intérêts déclarée au répertoire HATVP",
};
const assertionLabels = {
  "official-record": "Document administratif",
  "official-decision": "Acte officiel",
  declaration: "Déclaration publiée",
  assertion: "Observation documentaire",
};

export async function CanonicalFunctions({ entity, path, chronology = false, after, numberedPage, query = {} }: {
  entity: Entity;
  path: string;
  chronology?: boolean;
  after?: string;
  numberedPage?: number;
  query?: Record<string, string | number | undefined>;
}) {
  const number = chronology && !after ? numberedPage : undefined;
  const page = await (chronology
    ? readCanonicalChronology(entity.id, after, number)
    : readCanonicalPositions(entity.id, after)).catch(() => null);

  if (!page) {
    return (
      <>
        <Empty>Fonctions indisponibles</Empty>
        <form action={path} method="get">
          {number && <input type="hidden" name="page" value={number} />}
          {after && <input type="hidden" name="after" value={after} />}
          {Object.entries(query).map(([name, value]) => value === undefined ? null : <input key={name} type="hidden" name={name} value={value} />)}
          <button type="submit" className="button button-outline">Réessayer</button>
        </form>
      </>
    );
  }

  return (
    <>
      {page.items.length === 0 ? (
        <Empty>{after || (number ?? 1) > 1 ? "Aucune fonction sur cette page." : "Aucune fonction documentée sur cette fiche."}</Empty>
      ) : (
        <ol className="timeline">
          {page.items.map((position) => {
            const documentUrl = externalLink(position.documentUrl);
            const registryRole = registryRoleLabels[position.positionKind];
            const profession = position.positionKind === "declared_profession";
            const declared = registryRole !== undefined || position.assertionKind === "declaration";
            const hearingOn = position.hearing ? position.hearing.on : position.affiliationHearingOn;
            const hearing = !registryRole && (position.hearing != null || hearingOn != null);
            const reference = position.affiliationRole === "reference";
            const from = position.effectiveFrom || position.effectiveFromRaw;
            const to = position.effectiveTo || position.effectiveToRaw;
            const showUndatedBounds = !registryRole && !profession && !hearing;
            const showDates = !registryRole || from || to || position.filedOn || position.observedOn || position.publishedOn;
            let label = displayStatus(position.temporalStatus, temporalStatusLabels);
            if (registryRole) label = registryRole;
            else if (hearing) label = "Affiliation citée en audition";
            else if (reference) label = "Fonction indiquée dans l’annuaire officiel";
            else if (declared && position.temporalStatus === "planned") label = "Projet déclaré";
            else if (declared || profession) label = declaredPositionLabels[position.positionKind] ?? "Fonction déclarée";
            const employer = position.parliamentaryEmployer;
            const counterpart = entity.kind === "organization"
              ? { kind: "person" as const, id: position.personId, name: position.personName }
              : employer ? { kind: "person" as const, id: employer.id, name: employer.name }
                : { kind: "organization" as const, id: position.organizationId, name: position.organizationName };
            const mandate = position.municipalMandate;
            const legalUnitPath = mandate && entityPath({ kind: "organization", id: mandate.legalUnitId });
            const corporateOrganization = position.corporateMandateOrganization;
            const corporateMandate = position.corporateMandate;
            const notices = [position, ...(position.factEvidence ?? [])].flatMap((proof) => proof.corporateMandate?.notices ?? []);
            const bodaccNotices = [...new Map(notices.map((notice) => [JSON.stringify([notice.evidenceId, notice.locator]), notice])).values()];
            const hasBodaccNotices = bodaccNotices.length > 0;
            return (
              <li key={position.factId ?? position.evidenceId}>
                <div className="position-tags">
                  <span className="tag">{label}</span>
                  {declared && !registryRole && !hearing && !reference && position.temporalStatus !== "planned" && (
                    <span className="tag">{displayStatus(position.temporalStatus, temporalStatusLabels)}</span>
                  )}
                  {position.sector && <span className="tag">{displayStatus(position.sector, sectorLabels)}</span>}
                  {hasBodaccNotices && <span className="tag">Mandat social corroboré</span>}
                </div>
                <h3>{position.title}</h3>
                {counterpart.name && (
                  <p>{employer && entity.kind === "person" && "Employeur parlementaire · "}
                    {counterpart.id ? <Link className="text-link" href={entityPath({ kind: counterpart.kind, id: counterpart.id })} prefetch={false}>{counterpart.name}</Link> : counterpart.name}
                  </p>
                )}
                {(entity.kind === "organization" || employer) && position.organizationName && position.organizationId !== entity.id && (
                  <p>Organisation citée dans la pièce : {position.organizationId
                    ? <Link className="text-link" href={entityPath({ kind: "organization", id: position.organizationId })} prefetch={false}>{position.organizationName}</Link>
                    : position.organizationName}</p>
                )}
                {showDates && <dl className="position-dates">
                  {hearing && <div><dt>Date de l’audition</dt><dd>{hearingOn ? formatCivilDate(hearingOn) : "Non établie"}</dd></div>}
                  {!hearing && position.mandatePeriod && <AttestedPeriodDetails period={position.mandatePeriod} label="du mandat" />}
                  {!hearing && position.functionPeriod && <AttestedPeriodDetails period={position.functionPeriod} label="de la fonction" />}
                  {!hearing && !position.functionPeriod && (showUndatedBounds || from) && <div>
                    <dt>{declared ? "Début déclaré" : "Début"}</dt>
                    <dd><DeclaredDate value={position.effectiveFrom} raw={position.effectiveFromRaw} precision={position.effectiveFromPrecision} /></dd>
                  </div>}
                  {!hearing && !position.functionPeriod && (showUndatedBounds || to) && <div>
                    <dt>{declared ? "Fin déclarée" : "Fin"}</dt>
                    <dd><DeclaredDate value={position.effectiveTo} raw={position.effectiveToRaw} precision={position.effectiveToPrecision} /></dd>
                  </div>}
                  {!hearing && declared && !registryRole && (!position.isDeclarationReading || typeof position.declaredRetained === "boolean") && <DeclaredRetention value={position.declaredRetained} />}
                  {!hearing && position.filedOn && <div><dt>Dépôt de la déclaration</dt><dd><DeclaredDate value={position.filedOn} precision={position.filedPrecision} /></dd></div>}
                  {((!registryRole && !hearing) || position.observedOn) && <div><dt>{reference ? "Observation dans l’annuaire" : hearing ? "Observation documentaire" : "Observation"}</dt><dd>{formatCivilDate(position.observedOn)}</dd></div>}
                  {position.publishedOn && <div><dt>{hearing ? "Publication du document" : "Publication"}</dt><dd>{formatCivilDate(position.publishedOn)}</dd></div>}
                </dl>}
                {hearing && <p className="note">Période d’exercice indéterminée dans cette pièce.</p>}
                {!hearing && position.temporalConflict && (
                  <p className="note">{declared ? "Les dates déclarées sont contradictoires." : "Les dates documentées sont contradictoires."}</p>
                )}
                <p>
                  {position.sourceReference ? <Link className="text-link" href={sourcePath(position.sourceReference)} prefetch={false}>{position.document}</Link>
                    : documentUrl ? <a className="text-link" href={documentUrl}>{position.document}</a> : position.document}
                  <span className="muted note" style={{ overflowWrap: "anywhere" }}> · {displayStatus(position.assertionKind, assertionLabels)}{position.documentVersion && ` · Version ${position.documentVersion}`}</span>
                </p>
                {position.factEvidence?.length ? <EvidenceList label="Pièces complémentaires" sources={position.factEvidence.map((proof) => ({
                  ...canonicalEvidence(proof),
                  sha256: proof.documentSha256,
                  revision: proof.revision,
                  positionEvidenceKind: proof.kind,
                  positionSector: proof.sector,
                  positionSiren: proof.corporateMandate?.siren,
                  positionTitle: proof.title,
                  positionOrganization: proof.organizationName,
                  positionOrganizationId: proof.organizationId,
                  positionStartDate: proof.effectiveFrom,
                  positionStartPrecision: proof.effectiveFromPrecision,
                  positionStartRaw: proof.effectiveFromRaw,
                  positionEndDate: proof.effectiveTo,
                  positionEndPrecision: proof.effectiveToPrecision,
                  positionEndRaw: proof.effectiveToRaw,
                  positionDateConflict: proof.temporalConflict,
                  positionStatus: proof.temporalStatus,
                  isHearing: proof.hearing != null,
                  hearingAt: proof.hearing?.on,
                  positionSignedAt: proof.signedOn,
                  positionEffectiveOn: proof.effectiveOn,
                  filedAt: proof.filedOn,
                  filedPrecision: proof.filedPrecision,
                  isDeclaredPosition: proof.assertionKind === "declaration",
                  isDeclarationReading: proof.isDeclarationReading,
                  declaredRetained: proof.declaredRetained,
                  declarationId: proof.declarationId,
                  declarationVersion: proof.declarationVersion,
                  originalSourceReference: proof.originalSourceReference,
                  declarationReference: proof.declarationReference,
                  mandatePeriod: proof.mandatePeriod,
                  functionPeriod: proof.functionPeriod,
                  correctionHistory: proof.correctionHistory,
                }))} /> : position.supportingSourceReference && (
                  <p><Link className="text-link" href={sourcePath(position.supportingSourceReference)} prefetch={false}>Pièce complémentaire</Link></p>
                )}
                {employer && <EvidenceList label="Pièces de l’emploi parlementaire" sources={[employer.actor, employer.mandate].map((proof) => ({
                  ...canonicalEvidence(proof),
                  sha256: proof.documentSha256,
                  revision: proof.revision,
                  nature: "parliamentary-record",
                  positionTitle: proof.title,
                  positionStartDate: proof.effectiveFrom,
                  positionStartPrecision: proof.effectiveFromPrecision,
                  positionEndDate: proof.effectiveTo,
                  positionEndPrecision: proof.effectiveToPrecision,
                }))} />}
                {position.originalSourceReference && (
                  <p><Link className="text-link" href={sourcePath(position.originalSourceReference)} prefetch={false}>Ligne d’origine de la déclaration</Link></p>
                )}
                {position.declarationReference && (
                  <p><Link className="text-link" href={sourcePath(position.declarationReference)} prefetch={false}>Preuve du dépôt de la déclaration</Link></p>
                )}
                {corporateOrganization ? (
                  <p>
                    <Link className="text-link" href={entityPath({ kind: "organization", id: corporateOrganization.legalUnitId })} prefetch={false}>
                      Unité légale · {corporateOrganization.name} · SIREN {corporateOrganization.siren}
                    </Link>
                    {corporateOrganization.sourceReference && <>
                      {" · "}<Link className="text-link" href={sourcePath(corporateOrganization.sourceReference)} prefetch={false}>Preuve du rattachement</Link>
                    </>}
                  </p>
                ) : hasBodaccNotices && <p>SIREN {corporateMandate?.siren}</p>}
                {hasBodaccNotices && (
                  <EvidenceList label="Avis publiés au BODACC" sources={bodaccNotices.map((notice) => ({
                    ...bodaccEvidence(notice),
                    title: [
                      notice.document,
                      notice.transition,
                      notice.effectiveOn && `Prise d’effet le ${formatCivilDate(notice.effectiveOn)}`,
                    ].filter(Boolean).join(" · "),
                  }))} />
                )}
                {mandate && legalUnitPath && mandate.sources.length > 0 && <>
                  <p>Commune attestée · Code INSEE {mandate.municipalityCode}</p>
                  <EvidenceList label="Preuves du rattachement à la commune" sources={mandate.sources.map((source) => {
                    const reference = source.sourceReference && readSourceSegment(source.sourceReference);
                    return {
                      id: reference ? reference.id : source.documentKey,
                      publicReference: !!reference,
                      title: source.document,
                      producer: source.producer,
                      dataset: source.source,
                      externalId: source.documentKey,
                      locator: source.locator,
                      url: source.documentUrl,
                      license: source.license,
                      nature: source.nature,
                      collectedAt: source.collectedAt,
                      publishedAt: source.publishedOn,
                    };
                  })} />
                  <p>
                    <Link className="text-link" href={legalUnitPath} prefetch={false}>Unité légale · SIREN {mandate.siren}</Link>
                    {" · "}<Link className="text-link" href={withQuery(`${legalUnitPath}/marches`, { role: "buyer" })} prefetch={false}>Marchés publics de la commune</Link>
                  </p>
                </>}
              </li>
            );
          })}
        </ol>
      )}
      {number ? <Pagination result={{ page: number, hasMore: page.next !== null }} path={path} query={{}} /> : (after || page.next !== null) && (
        <nav className="filters" aria-label="Pages des fonctions">
          {after && <Link className="filter" href={withQuery(path, query)} prefetch={false}>Premières fonctions</Link>}
          {page.next !== null && <Link className="filter" href={withQuery(path, { ...query, after: page.next })} prefetch={false}>Fonctions suivantes</Link>}
        </nav>
      )}
    </>
  );
}
