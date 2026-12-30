import Link from "next/link";
import { Career } from "@/components/career";
import { CareerStep, EpisodeRows, Overridden } from "@/components/episodes";
import { NetworkPreview } from "@/components/network";
import { Recusals } from "@/components/recusals";
import { ContactsLink, MeetingsSection } from "@/components/meetings";
import { ReportError } from "@/components/report";
import { readPerson, type PersonProps } from "@/lib/person";
import { isActive, readCore, summarize, type Meetings } from "@/lib/core";

export async function generateMetadata(props: PersonProps) {
  return { title: (await readPerson(props)).name };
}

export default async function PersonPage(props: PersonProps) {
  const person = await readPerson(props);
  const [meetings, hearings, diaries] = await Promise.all((["rencontres", "auditions", "agendas"] as const).map((nature) => readCore<Meetings>(`personnes/${person.id}/${nature}?limite=3`)));
  const parliament = person.episodes.filter((e) => e.kind === "fonction parlementaire");
  const interests = person.episodes.filter((e) => e.kind === "participation financière");
  const career = person.episodes.filter((e) => !parliament.includes(e) && !interests.includes(e));
  const current = parliament.filter(isActive);
  const past = parliament.filter((e) => !current.includes(e));

  return (
    <div className="person-columns">
      <div className="person-sections">
        {person.overridden && <Overridden />}
        {person.episodes.some((e) => e.level === "probable") && (
          <p className="explain"><span className="tag tag-doubt">Probable</span> Certains documents donnent un nom sans rien qui identifie la personne. Quand plusieurs indices concordent, nous les réunissons ici, avec au moins neuf chances sur dix d’avoir raison. Chaque étape concernée porte cette marque et dit pourquoi.</p>
        )}
        <Career episodes={[...career, ...parliament]} today={new Date()} />
        {career.length > 0 && (
          <section className="profile-section" aria-labelledby="carriere">
            <h2 id="carriere">Carrière</h2>
            <p>Fonctions publiques, mandats et activités déclarées, de la plus récente à la plus ancienne.</p>
            <ol className="timeline">{career.map((episode) => <CareerStep episode={episode} key={episode.id} />)}</ol>
          </section>
        )}
        {person.recusals.length > 0 && <Recusals recusals={person.recusals} />}
        {parliament.length > 0 && (
          <section className="profile-section" aria-labelledby="parlement">
            <h2 id="parlement">Au Parlement</h2>
            <p>Commissions, groupes et délégations.</p>
            {current.length > 0 && <EpisodeRows episodes={current} anchors />}
            {past.length > 0 && (
              <details className="more">
                <summary>{current.length ? "Fonctions passées" : "Voir les fonctions passées"} ({past.length})</summary>
                <EpisodeRows episodes={past} anchors />
              </details>
            )}
          </section>
        )}
        {hearings && <MeetingsSection meetings={hearings} kind="personnes" id={person.id} nature="auditions" />}
        {meetings && <MeetingsSection meetings={meetings} kind="personnes" id={person.id} nature="rencontres" />}
        {diaries && <MeetingsSection meetings={diaries} kind="personnes" id={person.id} nature="agendas" />}
        <ContactsLink kind="personnes" id={person.id} shown={[meetings, hearings, diaries].filter((list) => list?.total).length > 1} />
        {person.homonyms.length > 0 && (
          <section className="profile-section" aria-labelledby="homonymes">
            <h2 id="homonymes">Homonymes possibles</h2>
            <p>Même nom ou nom proche, mais rien ne permet de dire s’il s’agit de la même personne. Ces fiches restent donc séparées.</p>
            <ul className="hierarchy">
              {person.homonyms.map((other) => (
                <li key={other.id}>
                  <Link className="text-link" href={`/personnes/${other.id}`} prefetch={false}>{other.name}</Link>
                  <p className="note">{summarize(other.latest)}</p>
                </li>
              ))}
            </ul>
          </section>
        )}
        {person.episodes.length === 0 && <p className="empty">Aucune fonction documentée pour cette personne.</p>}
        <p><Link className="text-link" href={`/liens/${person.id}`} prefetch={false}>Voir les fiches reliées</Link></p>
        <p><Link className="text-link" href={`/chemin?de=${person.id}`} prefetch={false}>Trouver le chemin vers une autre fiche</Link></p>
        <ReportError path={`/personnes/${person.id}`} />
      </div>
      <aside aria-label="Réseau"><NetworkPreview id={person.id} /></aside>
    </div>
  );
}
