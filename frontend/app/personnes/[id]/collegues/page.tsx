import Link from "next/link";
import { redirect } from "next/navigation";
import { EpisodeRows } from "@/components/episodes";
import { readCore, showDate, type Colleagues } from "@/lib/core";
import { readPerson, type PersonProps } from "@/lib/person";

export async function generateMetadata(props: PersonProps) {
  return { title: `Collègues possibles de ${(await readPerson(props)).name}`, robots: { index: false } };
}

// La période commune est un minimum, dit au mois près : les sources donnent rarement le jour.
function together({ from, to }: { from: string; to: string }) {
  const [first, last] = [from, to].map((on) => showDate({ on, precision: "month" }));
  return first === last ? `En même temps, au moins en ${first}.` : `En même temps, au moins de ${first} à ${last}.`;
}

export default async function ColleaguesPage(props: PersonProps) {
  const person = await readPerson(props);
  const answer = await readCore<Colleagues>(`personnes/${person.id}/collegues`);
  if (!answer?.workplaces.length) redirect(`/personnes/${person.id}`);

  return (
    <div className="person-sections">
      <p>Les personnes qui ont exercé dans le même organisme en même temps, d’après les dates des pièces. Rien ne dit qu’elles ont travaillé ensemble. Quand les dates ne permettent pas de l’affirmer, la personne n’est pas citée ici.</p>
      {answer.workplaces.map(({ organization, mine, total, colleagues }) => (
        <section className="profile-section" aria-labelledby={organization.id} key={organization.id}>
          <h2 id={organization.id}>{organization.name}</h2>
          <h3>{person.name}</h3>
          <EpisodeRows episodes={mine} />
          <h3>En même temps</h3>
          <EpisodeRows episodes={colleagues.map((c) => c.theirs)} people note={(episode) => together(colleagues.find((c) => c.theirs.id === episode.id)!)} />
          <p>{total > colleagues.length && `${(total - colleagues.length).toLocaleString("fr-FR")} autre${total - colleagues.length > 1 ? "s" : ""} non affichée${total - colleagues.length > 1 ? "s" : ""}. `}<Link className="text-link" href={`/organisations/${organization.id}`} prefetch={false}>Voir toutes les personnes de cet organisme</Link></p>
        </section>
      ))}
    </div>
  );
}
