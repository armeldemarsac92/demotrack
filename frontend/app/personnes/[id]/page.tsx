import { notFound } from "next/navigation";
import Link from "next/link";
import { CanonicalDeclarations } from "@/components/canonical-declarations";
import { declaredCollaborationsTitle } from "@/components/declared-collaborations";
import { CanonicalFunctions } from "@/components/canonical-functions";
import { CanonicalInterestsPreview, declaredInterestsTitle } from "@/components/canonical-interests";
import { canonicalDecision, readCanonicalDecisions } from "@/lib/canonical-graph";
import { readCanonicalInterests } from "@/lib/canonical-interests";
import { EvidenceList } from "@/components/evidence";
import { PersonNameMatches } from "@/components/person-name-matches";
import { CanonicalProfileSource, Decisions, ProfileHeader, Timeline } from "@/components/profile";
import { type Entity, type Evidence, type IdentityLink, type Query, type VerifiedIdentity, entityPath, getApi, readEntitySegment, readPositionCursor } from "@/lib/api";
import { readCanonicalNameMatches } from "@/lib/canonical-directory";
import { displayStatus } from "@/lib/format";
import { legacyProfileEndpoint, readProfileEntity } from "@/lib/profile-reads";
import { documentarySourceLabels } from "@/lib/source-evidence";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

const resolutionLabels = {
  resolved: "Identité résolue",
  unresolved: "Identité non résolue",
  "source-scoped": "Identité propre à la source",
  "source-local": "Identité propre à la source",
  corroborated: "Identité corroborée",
  "documented-identity": "Identité consolidée avec preuves",
  ambiguous: "Identité ambiguë",
  unknown: "État inconnu",
};

const canonicalIdentityStates = {
  corroborated: "Identité corroborée",
  ambiguous: "Identité ambiguë",
  source_identity: "Identité propre à la source",
  provisional: "Identité provisoire",
  unresolved: "Identité non résolue",
  unknown: "État inconnu",
};

type CanonicalIdentity = {
  id: string;
  canonicalId: string;
  state: keyof typeof canonicalIdentityStates;
  identities: (Entity & { source: string })[];
  links: (IdentityLink & {
    aliasId: string;
    canonicalId: string;
    ruleVersion: number;
    comparisonDate?: string | null;
    usesSignature?: boolean | null;
    silentActArticles?: string[] | null;
    governmentDossier?: { assignmentId: number; appointmentId: number; mandateId: number; filingId: number } | null;
    sources: Evidence[];
  })[];
};

const canonicalIdentitySourceLabels: Record<string, string> = {
  ...documentarySourceLabels,
  assemblee: "Fiche de l’Assemblée nationale",
  "assemblee-archives": "Fiche des archives de l’Assemblée nationale",
  hatvp: "Fiche de la déclaration HATVP",
  senat: "Fiche du Sénat",
};

function identityProofLabel(link: IdentityLink) {
  if (link.hatvpProof) return "Vérifier l’identité dans le registre et la déclaration";
  switch (link.method) {
    case "exact_provider_id": return "Voir la preuve du même identifiant parlementaire";
    case "dated_mandate": return "Comparer les deux sources du mandat daté";
    case "mandate_summary": return "Comparer la période de la notice aux mandats du registre";
    case "government_appointment": return "Voir l’affectation, la nomination et la déclaration";
    case "nominal_document": return "Voir la nomination et l’affectation";
    case "corroborated_person_records": return "Comparer les deux fiches des registres officiels";
    case "named_document_citation": return "Voir le document qui nomme la personne et l’acte cité";
    case "official_holder_attestation": return "Voir les nominations et le décret d’attributions";
    case "official_position_affiliation": return "Comparer les quatre pièces de l’annuaire et de l’audition";
    case "reviewed_assembly_hearing_split": return "Comparer les deux rôles cités dans l’annexe d’audition";
    case "lobbying_documented_cabinet": return "Voir les pièces du parcours après le cabinet";
    case "lobbying_documented_management": return "Voir les pièces du rapprochement avec le répertoire HATVP";
    default: return "Voir les pièces du rapprochement";
  }
}

const documentaryIdentityNotes: Readonly<Partial<Record<string, string>>> = {
  corroborated_person_records: "Le rapprochement s’appuie sur deux fiches de registres officiels indépendants.",
  official_position_affiliation: "La fonction indiquée dans un annuaire officiel et l’affiliation citée lors d’une audition concordent sur le nom, le rôle et l’organisme. Les quatre pièces documentent séparément les deux rôles et les deux mentions de l’organisme.",
  reviewed_assembly_hearing_split: "Une même ligne vérifiée d’une annexe d’audition de l’Assemblée nationale attribue deux rôles et organismes à la même personne. Les deux pièces permettent de vérifier chaque mention.",
};

function CanonicalPersonIdentity({ identity, source }: { identity: CanonicalIdentity | null; source: string }) {
  const confirmed = identity?.state === "corroborated" ? identity : null;
  // Both source identities can lead to the same documentary pieces. A second filing
  // or another appointment is a separate dossier, even for the same person.
  const proofs = new Map((confirmed?.links ?? []).map((link, index) => {
    const dossier = link.governmentDossier;
    const key = dossier
      ? `government:${dossier.assignmentId}:${dossier.appointmentId}:${dossier.mandateId}:${dossier.filingId}`
      : documentaryIdentityNotes[link.method] && link.sources.length > 0
        ? JSON.stringify([link.method, link.sources.map(proof => JSON.stringify([proof.id, proof.locator, proof.locators])).sort()])
        : `${link.aliasId}:${link.canonicalId}:${link.method}:${index}`;
    return [key, link] as const;
  }));
  const registryMention = source === "lobbying" && identity?.state === "source_identity";
  const consolidated = confirmed?.identities.find((item) => item.id === confirmed.canonicalId);
  const sourceProfiles = confirmed && confirmed.id === confirmed.canonicalId
    ? confirmed.identities.filter((item) => item.id !== confirmed.id)
    : [];
  const filingAliases = new Set(confirmed?.links.filter(link => link.hatvpProof).map(link => link.aliasId));

  return (
    <aside className="profile-sidebar" aria-labelledby="identite-professionnelle">
      <h2 id="identite-professionnelle">Identité professionnelle</h2>
      {identity ? <dl className="metadata">
        <div className="metadata-full">
          <dt>État du rapprochement</dt>
          <dd>{registryMention ? "Mention nominative dans le répertoire HATVP" : canonicalIdentityStates[identity.state]}</dd>
        </div>
      </dl> : <p className="muted note">Pièces du rapprochement indisponibles.</p>}
      {consolidated && confirmed && confirmed.id !== consolidated.id && (
        <p className="note"><Link className="text-link" href={entityPath(consolidated)} prefetch={false}>Voir le parcours consolidé</Link></p>
      )}
      {sourceProfiles.length > 0 && <>
        <h3 id="fiches-sources">Fiches sources</h3>
        <nav aria-labelledby="fiches-sources">
          <ul className="hierarchy">
            {sourceProfiles.map((item) => <li key={item.id}>
              <Link className="text-link" href={entityPath(item)} prefetch={false}>
                {canonicalIdentitySourceLabels[item.source]
                  ?? (filingAliases.has(item.id) ? "Fiche de la déclaration publiée" : "Fiche source")} · {item.name}
              </Link>
            </li>)}
          </ul>
        </nav>
      </>}
      {proofs.size > 0 && <>
        <h3>Pièces du rapprochement</h3>
        <ul className="evidence-list">
          {[...proofs].map(([key, link]) => <li key={key}>
            <dl className="metadata note">
              <div><dt>Version de la règle</dt><dd>{link.ruleVersion}</dd></div>
              {link.referenceId && <div><dt>Identifiant de référence</dt><dd>{link.referenceId}</dd></div>}
              {link.comparisonDate && <div><dt>{link.usesSignature ? "Date de signature servant de repère" : "Date d’effet"}</dt><dd>{link.comparisonDate.slice(0, 10)}</dd></div>}
              {link.usesSignature && <div className="metadata-full"><dt>Contrôle de la date</dt><dd>Acte sans mention de date d’effet ({link.silentActArticles?.length ?? 0} articles vérifiés).</dd></div>}
            </dl>
            {link.method === "mandate_summary" && (
              <p className="note">La notice résume la période du premier au dernier mandat. Les dates de chaque mandat permettent de vérifier les interruptions.</p>
            )}
            {documentaryIdentityNotes[link.method] && <p className="note">{documentaryIdentityNotes[link.method]}</p>}
            <EvidenceList sources={link.sources} label={identityProofLabel(link)} />
          </li>)}
        </ul>
      </>}
      <p className="note"><Link className="text-link" href="/methode#identites">Règles de rapprochement</Link></p>
    </aside>
  );
}

function identitySourceLabel(id: string, publishedFiling: boolean) {
  if (id.startsWith("dila:")) return "Affectation dans l’annuaire de l’État";
  if (id.startsWith("jorf:")) return "Acte du Journal officiel";
  if (id.startsWith("hatvp:")) return "Déclaration HATVP";
  if (id.startsWith("assemblee:")) return "Fiche de l’Assemblée nationale";
  if (id.startsWith("senat:")) return "Fiche du Sénat";
  if (publishedFiling) return "Fiche de la déclaration publiée";
  return "Fiche de la notice institutionnelle";
}

export async function generateMetadata({ params }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) return { title: "Personne" };
  const result = await readProfileEntity(id, "person").catch(() => null);
  return { title: result?.canonical?.name ?? result?.legacy?.name ?? "Personne" };
}

export default async function PersonPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const result = await readProfileEntity(id, "person");
  if (!result) notFound();
  if (result.canonical) {
    const person = result.canonical;
    const path = entityPath(person);
    const [query, identity, interests, decisions, nameMatches] = await Promise.all([
      searchParams,
      getApi<CanonicalIdentity>(`/api/canonical/entities/${encodeURIComponent(person.id)}/identity`).catch(() => null),
      readCanonicalInterests(person.id, undefined, 3).catch(() => null),
      readCanonicalDecisions(person.id, undefined, 3).catch(() => null),
      readCanonicalNameMatches(person.id).catch(() => null),
    ]);
    const positionsAfter = readPositionCursor(query);
    const declarationsAfter = readPositionCursor({ after: query.declarationsAfter });
    return (
      <div className="frame standard-page">
        <ProfileHeader entity={person} />
        <nav className="filters" aria-label="Données de la fiche">
          <Link className="filter" href={`${path}/decisions`} prefetch={false}>Décisions officielles</Link>
          <Link className="filter" href={`${path}/collaborations`} prefetch={false}>Collaborations parlementaires</Link>
          <Link className="filter" href={`${path}/collaborations-declarees`} prefetch={false}>{declaredCollaborationsTitle}</Link>
          {!!interests?.items.length && <Link className="filter" href={`${path}/interets`} prefetch={false}>{declaredInterestsTitle}</Link>}
          <Link className="filter" href={`${path}/votes`} prefetch={false}>Votes nominatifs</Link>
          <Link className="filter" href={`${path}/amendements`} prefetch={false}>Amendements signés</Link>
        </nav>
        <div className="profile-columns">
          <div className="profile-primary">
            <section className="profile-section">
              <h2>Fonctions documentées</h2>
              <p><Link className="text-link" href={`${path}/carriere`} prefetch={false}>Voir toutes les fonctions documentées</Link></p>
              <CanonicalFunctions entity={person} path={path} after={positionsAfter} query={{ declarationsAfter }} />
            </section>
            {!!decisions?.items.length && <section className="profile-section">
              <h2>Actes concernant cette personne</h2>
              <Decisions decisions={decisions.items.map(canonicalDecision)} />
              {decisions.next !== null && <Link className="text-link" href={`${path}/decisions`}>Voir toutes les décisions</Link>}
            </section>}
            <CanonicalDeclarations id={person.id} path={path} after={declarationsAfter} positionsAfter={positionsAfter} />
            {!!interests?.items.length && <CanonicalInterestsPreview items={interests.items} path={path} />}
          </div>
          <div>
            <CanonicalPersonIdentity identity={identity} source={person.source} />
            <PersonNameMatches id={person.id} matches={nameMatches} />
            <CanonicalProfileSource entity={person} showIdentityStatus={false} />
          </div>
        </div>
      </div>
    );
  }
  const person = result.legacy;
  const linkedIdentity = id.startsWith("canonical:person:") ? null :
    await getApi<VerifiedIdentity>(`${legacyProfileEndpoint(id, "person")}/verified-identity`).catch(() => null);
  const identity = person.identities && person.sources
    ? { id: person.id, kind: person.kind, identities: person.identities, sources: person.sources }
    : linkedIdentity;
  const filingLinks = person.links?.filter(link => link.hatvpProof) ?? [];
  const parliamentaryId = identity?.identities.find(observed => /^(assemblee|senat):person:/.test(observed.id))?.id ||
    (/^(assemblee|senat):person:/.test(person.id) ? person.id : undefined);
  const assemblyId = person.id.startsWith("assemblee:person:") ? person.id :
    identity?.identities.find(observed => observed.id.startsWith("assemblee:person:"))?.id;

  return (
    <div className="frame standard-page">
      <ProfileHeader entity={person} />
      <div className="profile-columns">
        <section className="profile-section profile-primary">
          <h2>Chronologie des fonctions</h2>
          <p>Les dates indiquent le début, la fin ou l’observation d’une fonction selon le document disponible.</p>
          <Timeline positions={person.positions} entity={person} />
          {person.positions.length >= 100 && (
            <Link className="text-link" href={`/personnes/${encodeURIComponent(person.id)}/carriere`}>Voir toutes les fonctions</Link>
          )}
          {parliamentaryId && (
            <nav className="filters" aria-label="Activité parlementaire">
              {assemblyId && <Link className="filter" href={`/personnes/${encodeURIComponent(assemblyId)}/collaborations`}>Collaborations parlementaires</Link>}
              <Link className="filter" href={`/personnes/${encodeURIComponent(parliamentaryId)}/votes`}>Votes nominatifs</Link>
              <Link className="filter" href={`/personnes/${encodeURIComponent(parliamentaryId)}/amendements`}>Amendements signés</Link>
              <Link className="filter" href={`${entityPath({ id: parliamentaryId, kind: "person" })}/collaborations-declarees`} prefetch={false}>{declaredCollaborationsTitle}</Link>
            </nav>
          )}
          {!!person.decisions?.length && <>
            <h2>Actes concernant cette personne</h2>
            <Decisions decisions={person.decisions} />
          </>}
        </section>
        <aside className="profile-sidebar">
          <h2>Identité professionnelle</h2>
          <dl className="metadata">
            <div className="metadata-full"><dt>État du rapprochement</dt><dd>{displayStatus(person.resolutionStatus, resolutionLabels)}</dd></div>
            {person.declaredProfessions?.map(({ label, evidence }) => (
              <div className="metadata-full" key={`${evidence.id}:${evidence.locator}`}>
                <dt>Profession déclarée</dt>
                <dd>{label}<EvidenceList sources={[evidence]} label="Source de la profession déclarée" /></dd>
              </div>
            ))}
          </dl>
          {identity && identity.id !== person.id && (
            <p><Link className="text-link" href={entityPath(identity)}>Voir le parcours consolidé</Link></p>
          )}
          {identity && identity.id === person.id && (
            <>
              {person.links?.some(link => link.method === "nominal_document" && link.referenceId) && (
                <p>L’affectation dans l’annuaire renvoie à l’acte de nomination. Les pièces concordent sur la personne, la fonction et l’organisme.</p>
              )}
              {filingLinks.length > 0 && (
                <p>Le registre parlementaire, l’index et la déclaration permettent de vérifier l’identité du déclarant.</p>
              )}
              {identity.identities.some(observed => observed.id.startsWith("biographies:")) && (
                <p>La notice et l’export parlementaire concordent sur le nom, l’institution et les années du premier et du dernier mandat.</p>
              )}
              <ul>
                {identity.identities.map(observed => (
                  <li key={observed.id}>
                    <Link className="text-link" href={entityPath(observed)}>
                      {identitySourceLabel(observed.id, filingLinks.some(link => observed.source != null && link.aliasSource === observed.source))}
                    </Link>
                  </li>
                ))}
              </ul>
              {Object.entries(documentaryIdentityNotes).map(([method, note]) =>
                person.links?.some(link => link.method === method) && <p key={method}>{note}</p>)}
              <EvidenceList sources={identity.sources} />
            </>
          )}
          <Link className="text-link" href="/methode#identites">Règles de rapprochement</Link>
        </aside>
      </div>
    </div>
  );
}
