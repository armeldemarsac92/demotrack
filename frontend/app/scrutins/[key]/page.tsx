import Link from "next/link";
import { notFound } from "next/navigation";
import { ArrowUpRight, Vote } from "lucide-react";
import { ReportError } from "@/components/report";
import { capital, readCore, showDate, showDay, sourceNames, type Ballot } from "@/lib/core";

type Props = { params: Promise<{ key: string }> };

const labels: Record<string, string> = { pour: "Pour", contre: "Contre", abstention: "Abstention", "non-votant": "Non-votants" };

async function read({ params }: Props) {
  const { key } = await params;
  const ballot = /^[A-Za-z0-9-]{1,40}$/.test(key) ? await readCore<Ballot>(`scrutins/${key}`) : null;
  if (!ballot) notFound();
  return ballot;
}

export async function generateMetadata(props: Props) {
  return { title: `Scrutin n° ${(await read(props)).number}` };
}

export default async function BallotPage(props: Props) {
  const ballot = await read(props);
  const cast = (position: string) => ballot.votes.filter((vote) => vote.position === position);
  const gaps = ballot.tallies.filter((tally) => tally.published !== null && tally.published !== tally.named);

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><Vote size={18} aria-hidden="true" /> {capital(ballot.type ?? "scrutin")}</div>
        <h1>Scrutin n° {ballot.number}{ballot.date && ` du ${showDate(ballot.date)}`}</h1>
        <p>{capital(ballot.title)}</p>
        {ballot.bill && <p>Texte : <Link className="text-link" href={`/textes/${ballot.bill.key}`}>{capital(ballot.bill.title)}</Link></p>}
        {ballot.outcome && <p><strong>{capital(ballot.outcome)}</strong></p>}
      </header>
      {!ballot.everyVoteNamed && <p className="explain">Pour ce scrutin, la source ne nomme que les députés en désaccord avec leur groupe. Les autres votes n’apparaissent pas ici.</p>}
      {ballot.onlyFrench && <p className="explain">Tous les eurodéputés sont comptés. Seuls les élus de France sont nommés ici.</p>}
      {gaps.length > 0 && (
        <div className="explain">
          <p>Le résultat publié et les votes nominatifs ne donnent pas le même compte. Nous montrons les deux.</p>
          <ul>{gaps.map((tally) => <li key={tally.position}>{labels[tally.position]} : {tally.published} dans le résultat, {tally.named} dans la liste des noms.</li>)}</ul>
        </div>
      )}
      <div className="person-sections">
        {ballot.tallies.filter((tally) => tally.named > 0 || tally.published || cast(tally.position).length > 0).map((tally) => (
          <section className="profile-section" aria-labelledby={tally.position} key={tally.position}>
            <h2 id={tally.position}>{labels[tally.position]} ({tally.published ?? tally.named})</h2>
            {tally.position === "non-votant" && <p>Ces personnes n’ont pas pris part au vote. La source ne dit pas qu’elles étaient absentes.</p>}
            <details className="more">
              <summary>Voir les noms ({cast(tally.position).length})</summary>
              <ul className="hierarchy">
                {cast(tally.position).map((vote) => (
                  <li key={vote.official}>
                    {vote.person ? <Link className="text-link" href={`/personnes/${vote.person.id}`} prefetch={false}>{vote.person.name}</Link> : <>Votant n° {vote.official}, sans fiche</>}
                    {vote.group && <p className="note">Ce jour-là : <Link className="text-link" href={`/organisations/${vote.group.id}`} prefetch={false}>{vote.group.name}</Link> <Link className="text-link" href={`/preuves/${vote.group.proof}`} prefetch={false}>Pièce<span className="visually-hidden"> : {vote.group.name}</span></Link></p>}
                    {vote.note && <p className="note">{capital(vote.note)}</p>}
                  </li>
                ))}
              </ul>
            </details>
          </section>
        ))}
        <section className="profile-section" aria-labelledby="document">
          <h2 id="document">Le document</h2>
          <p>Un élu qui ne figure dans aucune liste n’a pas de position publiée. Cela ne prouve pas son absence.</p>
          <p><a className="text-link" href={ballot.url} rel="noreferrer">Page officielle<ArrowUpRight size={15} aria-hidden="true" /></a></p>
          <dl className="metadata">
            <div><dt>Source</dt><dd>{sourceNames[ballot.source] ?? ballot.source}</dd></div>
            <div><dt>Édition</dt><dd>{ballot.editionOn ? showDay(ballot.editionOn) : "Non datée"}</dd></div>
            <div><dt>Vérifié en ligne</dt><dd>{showDay(ballot.checkedOn)}</dd></div>
            <div className="metadata-full"><dt>Licence</dt><dd>{ballot.license}</dd></div>
            <div className="metadata-full"><dt>Fichier lu</dt><dd><a className="source-url" href={ballot.file} rel="noreferrer">{ballot.file}</a></dd></div>
            <div className="metadata-full"><dt>Endroit dans le fichier</dt><dd><code>{ballot.locator}</code></dd></div>
            <div className="metadata-full"><dt>Empreinte SHA-256 du fichier</dt><dd><code>{ballot.sha256}</code></dd></div>
          </dl>
        </section>
      </div>
      <ReportError path={`/scrutins/${ballot.key}`} />
    </div>
  );
}
