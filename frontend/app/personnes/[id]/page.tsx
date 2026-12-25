import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { UserRound } from "lucide-react";
import { CareerStep, EpisodeRows, Overridden } from "@/components/episodes";
import { AmendmentRows } from "@/components/amendments";
import { ReportError } from "@/components/report";
import { isActive, isId, readCore, summarize, type Amendments, type Person } from "@/lib/core";

type Props = { params: Promise<{ id: string }> };

const count = (value: number, word: string) => `${value.toLocaleString("fr-FR")} ${word}${value > 1 ? "s" : ""}`;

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
  const amendments = parliament.length > 0 ? await readCore<Amendments>(`personnes/${person.id}/amendements?limite=5`) : null;
  const interests = person.episodes.filter((e) => e.kind === "participation financière");
  const career = person.episodes.filter((e) => !parliament.includes(e) && !interests.includes(e));
  const current = parliament.filter(isActive);
  const past = parliament.filter((e) => !current.includes(e));

  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><UserRound size={18} aria-hidden="true" /> Personne</div>
        <h1>{person.name}</h1>
        {person.usageName && <p>Nom d’usage : {person.usageName}</p>}
      </header>
      <div className="person-sections">
        {person.overridden && <Overridden />}
        {person.episodes.some((e) => e.level === "probable") && (
          <p className="explain"><span className="tag tag-doubt">Probable</span> Certains documents donnent un nom sans rien qui identifie la personne. Quand plusieurs indices concordent, nous les réunissons ici, avec au moins neuf chances sur dix d’avoir raison. Chaque étape concernée porte cette marque et dit pourquoi.</p>
        )}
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
        {amendments && amendments.authored + amendments.cosigned > 0 && (
          <section className="profile-section" aria-labelledby="amendements">
            <h2 id="amendements">Amendements</h2>
            <p>Pendant la législature en cours : {count(amendments.authored, "déposé")}, {count(amendments.cosigned, "cosigné")}.</p>
            {amendments.items.length > 0 && <AmendmentRows items={amendments.items} />}
            <p><Link className="text-link" href={`/personnes/${person.id}/amendements${amendments.authored === 0 ? "?role=cosignataire" : ""}`} prefetch={false}>Voir tous les amendements</Link></p>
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
        <ReportError path={`/personnes/${person.id}`} />
      </div>
    </div>
  );
}
