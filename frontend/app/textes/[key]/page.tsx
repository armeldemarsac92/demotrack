import Link from "next/link";
import { notFound } from "next/navigation";
import { ArrowUpRight, ScrollText } from "lucide-react";
import { FilesRead } from "@/components/files";
import { ReportError } from "@/components/report";
import { capital, readCore, showDate, type Bill, type Carrier } from "@/lib/core";

type Props = { params: Promise<{ key: string }> };

const chambers: Record<string, string> = { "assemblee-amendements": "À l’Assemblée nationale", "assemblee-amendements-archives": "À l’Assemblée nationale", "senat-amendements": "Au Sénat" };

async function read({ params }: Props) {
  const { key } = await params;
  const bill = /^[A-Za-z0-9-]{1,40}$/.test(key) ? await readCore<Bill>(`textes/${key}`) : null;
  if (!bill) notFound();
  return bill;
}

export async function generateMetadata(props: Props) {
  return { title: capital((await read(props)).bill.title) };
}

function People({ carriers, role }: { carriers: Carrier[]; role?: boolean }) {
  return carriers.map((carrier, index) => (
    <span key={carrier.official}>
      {index > 0 && ", "}
      {carrier.person ? <Link className="text-link" href={`/personnes/${carrier.person.id}`} prefetch={false}>{carrier.person.name}</Link> : `n° ${carrier.official}, sans fiche`}
      {role && ` (${carrier.role})`}
    </span>
  ));
}

export default async function BillPage(props: Props) {
  const { bill, url, lawUrl, sponsors, steps, ballots, amendments, locator, files } = await read(props);
  // Les étapes qui se suivent dans la même lecture et la même chambre forment une partie.
  const joint = (step: Bill["steps"][number]) => ["Commission Mixte Paritaire", "Conseil constitutionnel"].includes(step.stage);
  const stages: { name: string; steps: Bill["steps"] }[] = [];
  for (const step of steps) {
    const name = [step.stage, !joint(step) && step.chamber].filter(Boolean).join(" · ");
    if (stages.at(-1)?.name === name) stages.at(-1)!.steps.push(step);
    else stages.push({ name, steps: [step] });
  }
  const counts = [...new Set(amendments.map((item) => item.source))].map((source) => ({ source, items: amendments.filter((item) => item.source === source) }));

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><ScrollText size={18} aria-hidden="true" /> {bill.procedure ?? "Texte de loi"}</div>
        <h1>{capital(bill.title)}</h1>
        {bill.law && bill.enacted
          ? <p><strong>Loi n° {bill.law} du {showDate(bill.enacted)}</strong>{bill.lawTitle && ` ${bill.lawTitle}`}</p>
          : <p>Aucune promulgation publiée à ce jour.</p>}
        {sponsors.length > 0 && <p>Présenté par <People carriers={sponsors} />.</p>}
      </header>
      <div className="person-sections">
        <section className="profile-section" aria-labelledby="etapes">
          <h2 id="etapes">Le parcours du texte</h2>
          {stages.map((stage, index) => (
            <div key={`${index}-${stage.name}`}>
              <h3>{capital(stage.name)}</h3>
              <ul className="hierarchy">
                {stage.steps.map((step) => (
                  <li key={step.key}>
                    <p>{step.title}{step.outcome && <> : <strong>{step.outcome}</strong></>}</p>
                    {step.carriers.length > 0 && <p><People carriers={step.carriers} role /></p>}
                    <p className="note">{[step.date ? showDate(step.date) : "Date non publiée", joint(step) ? step.chamber : step.body && capital(step.body)].filter(Boolean).join(" · ")}</p>
                    {step.url && <p><a className="text-link" href={step.url} rel="noreferrer">Décision officielle<ArrowUpRight size={15} aria-hidden="true" /></a></p>}
                    <p><Link className="text-link" href={`/preuves/${step.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {stage.name}, {step.title}</span></Link></p>
                  </li>
                ))}
              </ul>
            </div>
          ))}
        </section>
        {counts.length > 0 && (
          <section className="profile-section" aria-labelledby="amendements">
            <h2 id="amendements">Amendements</h2>
            {counts.map(({ source, items }) => (
              <div key={source}>
                <h3>{chambers[source] ?? source} ({items.reduce((sum, item) => sum + item.count, 0).toLocaleString("fr-FR")})</h3>
                <ul>{items.map((item) => <li key={item.status}>{item.status ? capital(item.status) : "Sort non publié"} : {item.count.toLocaleString("fr-FR")}</li>)}</ul>
              </div>
            ))}
          </section>
        )}
        <section className="profile-section" aria-labelledby="scrutins">
          <h2 id="scrutins">Scrutins publics ({ballots.length.toLocaleString("fr-FR")})</h2>
          <p>Un vote à main levée n’est pas un scrutin public. Un scrutin du Sénat n’est rattaché que si son intitulé cite le titre d’un seul texte.</p>
          {ballots.length > 0 && (
            <details className="more">
              <summary>Voir les scrutins</summary>
              <ul className="hierarchy">
                {ballots.map((ballot) => (
                  <li key={ballot.key}>
                    <Link className="text-link" href={`/scrutins/${ballot.key}`} prefetch={false}>{capital(ballot.title)}</Link>
                    <p className="note">{[ballot.source === "senat-scrutins" ? "Sénat" : "Assemblée nationale", ballot.date && showDate(ballot.date), ballot.outcome && capital(ballot.outcome)].filter(Boolean).join(" · ")}</p>
                  </li>
                ))}
              </ul>
            </details>
          )}
        </section>
        <section className="profile-section" aria-labelledby="document">
          <h2 id="document">Les documents</h2>
          <p><a className="text-link" href={url} rel="noreferrer">Dossier officiel<ArrowUpRight size={15} aria-hidden="true" /></a></p>
          {lawUrl && <p><a className="text-link" href={lawUrl} rel="noreferrer">Loi publiée au Journal officiel<ArrowUpRight size={15} aria-hidden="true" /></a></p>}
          <dl className="metadata"><div className="metadata-full"><dt>Endroit dans le fichier des dossiers</dt><dd><code>{locator}</code></dd></div></dl>
          <FilesRead files={files} />
        </section>
      </div>
      <ReportError path={`/textes/${bill.key}`} />
    </div>
  );
}
