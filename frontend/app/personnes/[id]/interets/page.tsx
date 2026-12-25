import { redirect } from "next/navigation";
import { CareerStep, EpisodeRows } from "@/components/episodes";
import { declared, readPerson, type PersonProps } from "@/lib/person";

export async function generateMetadata(props: PersonProps) {
  return { title: `Intérêts déclarés par ${(await readPerson(props)).name}`, robots: { index: false } };
}

export default async function InterestsPage(props: PersonProps) {
  const person = await readPerson(props);
  const interests = declared(person);
  if (interests.length === 0) redirect(`/personnes/${person.id}`);
  const shares = interests.filter((e) => e.kind === "participation financière");
  const activities = interests.filter((e) => !shares.includes(e));

  return (
    <div className="person-sections">
      <p>Ce que la personne a déclaré à la Haute Autorité pour la transparence de la vie publique. Ni montant, ni adresse, ni information sur les proches n’est repris.</p>
      {activities.length > 0 && (
        <section className="profile-section" aria-labelledby="activites">
          <h2 id="activites">Activités et fonctions</h2>
          <ol className="timeline">{activities.map((episode) => <CareerStep episode={episode} key={episode.id} />)}</ol>
        </section>
      )}
      {shares.length > 0 && (
        <section className="profile-section" aria-labelledby="participations">
          <h2 id="participations">Participations</h2>
          <p>Sociétés dont la personne a déclaré détenir une part.</p>
          <EpisodeRows episodes={shares} />
        </section>
      )}
    </div>
  );
}
