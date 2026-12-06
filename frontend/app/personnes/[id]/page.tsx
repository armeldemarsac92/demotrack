import { notFound } from "next/navigation";
import Link from "next/link";
import { Decisions, ProfileHeader, Timeline } from "@/components/profile";
import { type Person, getApi, readEntitySegment } from "@/lib/api";
import { displayStatus } from "@/lib/format";

type Props = { params: Promise<{ id: string }> };

const resolutionLabels = {
  resolved: "Identité résolue",
  unresolved: "Identité non résolue",
  "source-scoped": "Identité propre à la source",
  "source-local": "Identité propre à la source",
  corroborated: "Identité corroborée",
  ambiguous: "Identité ambiguë",
  unknown: "État inconnu",
};

export async function generateMetadata({ params }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) return { title: "Personne" };
  const person = await getApi<Person>(`/api/persons/${encodeURIComponent(id)}`).catch(() => null);
  return { title: person?.name || "Personne" };
}

export default async function PersonPage({ params }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const person = await getApi<Person>(`/api/persons/${encodeURIComponent(id)}`);
  if (!person) notFound();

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
          {(/^(assemblee|senat):person:/.test(person.id)) && (
            <nav className="filters" aria-label="Travaux parlementaires">
              <Link className="filter" href={`/personnes/${encodeURIComponent(person.id)}/votes`}>Votes nominatifs</Link>
              <Link className="filter" href={`/personnes/${encodeURIComponent(person.id)}/amendements`}>Amendements signés</Link>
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
          </dl>
          <Link className="text-link" href="/methode#identites">Règles de rapprochement</Link>
        </aside>
      </div>
    </div>
  );
}
