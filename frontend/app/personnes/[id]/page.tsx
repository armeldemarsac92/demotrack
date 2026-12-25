import { notFound, redirect } from "next/navigation";
import { UserRound } from "lucide-react";
import { CareerStep, EpisodeRows } from "@/components/episodes";
import { isId, readCore, type Person } from "@/lib/core";

type Props = { params: Promise<{ id: string }> };

async function read({ params }: Props) {
  const { id } = await params;
  const person = isId(id) ? await readCore<Person>(`personnes/${id}`) : null;
  if (!person) notFound();
  // Une ancienne adresse mène à la fiche actuelle.
  if (person.id !== id.toLowerCase()) redirect(`/personnes/${person.id}`);
  return person;
}

export async function generateMetadata(props: Props) {
  return { title: (await read(props)).name };
}

export default async function PersonPage(props: Props) {
  const person = await read(props);
  const parliament = person.episodes.filter((e) => e.kind === "fonction parlementaire");
  const interests = person.episodes.filter((e) => e.kind === "participation financière");
  const career = person.episodes.filter((e) => !parliament.includes(e) && !interests.includes(e));
  const current = parliament.filter((e) => e.state === "en cours" || e.state === "à venir");
  const past = parliament.filter((e) => !current.includes(e));

  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><UserRound size={18} aria-hidden="true" /> Personne</div>
        <h1>{person.name}</h1>
        {person.usageName && <p>Nom d’usage : {person.usageName}</p>}
      </header>
      <div className="person-sections">
        {career.length > 0 && (
          <section className="profile-section" aria-labelledby="carriere">
            <h2 id="carriere">Carrière</h2>
            <p>Fonctions publiques, mandats et activités déclarées, de la plus récente à la plus ancienne.</p>
            <ol className="timeline">{career.map((episode) => <CareerStep episode={episode} key={episode.id} />)}</ol>
          </section>
        )}
        {parliament.length > 0 && (
          <section className="profile-section" aria-labelledby="parlement">
            <h2 id="parlement">Au Parlement</h2>
            <p>Commissions, groupes et délégations.</p>
            {current.length > 0 && <EpisodeRows episodes={current} />}
            {past.length > 0 && (
              <details className="more">
                <summary>{current.length ? "Fonctions passées" : "Voir les fonctions passées"} ({past.length})</summary>
                <EpisodeRows episodes={past} />
              </details>
            )}
          </section>
        )}
        {interests.length > 0 && (
          <section className="profile-section" aria-labelledby="participations">
            <h2 id="participations">Participations déclarées</h2>
            <p>Sociétés dont la personne a déclaré détenir une part. Aucun montant n’est repris.</p>
            <details className="more">
              <summary>Voir les sociétés ({interests.length})</summary>
              <EpisodeRows episodes={interests} />
            </details>
          </section>
        )}
        {person.episodes.length === 0 && <p className="empty">Aucune fonction documentée pour cette personne.</p>}
      </div>
    </div>
  );
}
