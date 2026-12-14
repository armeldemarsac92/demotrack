import { notFound } from "next/navigation";
import Link from "next/link";
import { cache } from "react";
import { CanonicalFunctions } from "@/components/canonical-functions";
import { EvidenceList } from "@/components/evidence";
import { CanonicalProfileSource, Decisions, ProfileHeader, Timeline } from "@/components/profile";
import { type Person, type Query, type VerifiedIdentity, entityPath, getApi, isCanonicalEntityId, readCanonicalEntity, readEntitySegment, readPositionCursor } from "@/lib/api";
import { displayStatus } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

const readPerson = cache((id: string) => getApi<Person & Partial<VerifiedIdentity>>(
  `/api/persons/${encodeURIComponent(id)}`,
  id.startsWith("canonical:person:") ? 30_000 : undefined,
));

const assemblyActorIdPattern = /^assemblee:person:PA[0-9]+$/;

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

function identitySourceLabel(id: string) {
  if (id.startsWith("dila:")) return "Affectation dans l’annuaire de l’État";
  if (id.startsWith("jorf:")) return "Acte du Journal officiel";
  if (id.startsWith("hatvp:")) return "Déclaration HATVP";
  if (id.startsWith("assemblee:")) return "Fiche de l’Assemblée nationale";
  if (id.startsWith("senat:")) return "Fiche du Sénat";
  return "Fiche de la notice institutionnelle";
}

export async function generateMetadata({ params }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) return { title: "Personne" };
  if (isCanonicalEntityId(id)) {
    const person = await readCanonicalEntity(id).catch(() => null);
    return { title: person?.kind === "person" ? person.name : "Personne" };
  }
  const person = await readPerson(id).catch(() => null);
  return { title: person?.name || "Personne" };
}

export default async function PersonPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  if (isCanonicalEntityId(id)) {
    const person = await readCanonicalEntity(id);
    if (person?.kind !== "person") notFound();
    return (
      <div className="frame standard-page">
        <ProfileHeader entity={person} />
        <div className="profile-columns">
          <section className="profile-section profile-primary">
            <h2>Fonctions documentées</h2>
            <CanonicalFunctions id={person.id} path={entityPath(person)} kind="person" after={readPositionCursor(await searchParams)} />
          </section>
          <CanonicalProfileSource entity={person} />
        </div>
      </div>
    );
  }
  const [person, linkedIdentity] = await Promise.all([
    readPerson(id),
    id.startsWith("canonical:person:") ? null :
      getApi<VerifiedIdentity>(`/api/persons/${encodeURIComponent(id)}/verified-identity`).catch(() => null),
  ]);
  if (!person) notFound();
  const identity = person.identities && person.sources
    ? { id: person.id, kind: person.kind, identities: person.identities, sources: person.sources }
    : linkedIdentity;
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
              {assemblyId && assemblyActorIdPattern.test(assemblyId) && (
                <Link className="filter" href={`/personnes/${encodeURIComponent(assemblyId)}/collaborations-declarees`}>Collaborations déclarées</Link>
              )}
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
              {identity.identities.some(observed => observed.id.startsWith("dila:")) && (
                <p>L’affectation dans l’annuaire renvoie à l’acte de nomination. Les pièces concordent sur la personne, la fonction et l’organisme.</p>
              )}
              {identity.identities.some(observed => observed.id.startsWith("hatvp:")) && (
                <p>Le registre HATVP associe les déclarations aux identifiants parlementaires fournis par les institutions.</p>
              )}
              {identity.identities.some(observed => observed.id.startsWith("biographies:")) && (
                <p>La notice et l’export parlementaire concordent sur le nom, l’institution et les années du premier et du dernier mandat.</p>
              )}
              <ul>
                {identity.identities.map(observed => (
                  <li key={observed.id}>
                    <Link className="text-link" href={entityPath(observed)}>
                      {identitySourceLabel(observed.id)}
                    </Link>
                  </li>
                ))}
              </ul>
              <EvidenceList sources={identity.sources} />
            </>
          )}
          <Link className="text-link" href="/methode#identites">Règles de rapprochement</Link>
        </aside>
      </div>
    </div>
  );
}
