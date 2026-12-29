import Link from "next/link";
import { notFound } from "next/navigation";
import { FileText } from "lucide-react";
import { EmployerDoubt, OfficialLink, OrganizationDoubt } from "@/components/episodes";
import { Doubts } from "@/components/doubts";
import { ReportError } from "@/components/report";
import { capital, explain, extracts, isId, readCore, showDate, showDay, showPeriod, sourceNames, type Evidence } from "@/lib/core";

export const metadata = { title: "Pièce", robots: { index: false } };

// Du premier organisme vers le second.
const verbs: Record<string, string> = { rattachement: "dépend de", classement: "est classé dans", "ministère": "dépend du", succession: "a remplacé", groupe: "a ses comptes consolidés par", "autorité": "est placé sous l’autorité de",
  "création": "est créé", suppression: "est supprimé", remplacement: "remplace", "rattachement par texte": "est rattaché à" };

export default async function ProofPage({ params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  const evidence = isId(id) ? await readCore<Evidence>(`preuves/${id}`) : null;
  if (!evidence) notFound();
  const { proof, episode, statement, renaming, formerSector, registration, listing, activity } = evidence;

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><FileText size={18} aria-hidden="true" /> Pièce</div>
        <h1>{sourceNames[proof.source] ?? proof.source}</h1>
      </header>
      <div className="reference-card proof-card">
        <blockquote>{proof.excerpt}</blockquote>
        <p><OfficialLink proof={proof} /></p>
        <h2>Ce qu’elle atteste</h2>
        {episode && (
          <>
            <p>
              <Link className="text-link" href={`/personnes/${episode.person.id}`} prefetch={false}>{episode.person.name}</Link>, <strong>{capital(episode.title)}</strong>
              {episode.organization && <>, <Link className="text-link" href={`/organisations/${episode.organization.id}`} prefetch={false}>{episode.organization.name}</Link></>}
            </p>
            <p className="note">{showPeriod(episode)}. Cette pièce atteste : {proof.proves.join(", ")}.</p>
            <OrganizationDoubt episode={episode} />
            {proof.signature && episode.employer && (
              <>
                <p>Auprès de <Link className="text-link" href={`/personnes/${episode.employer.id}`} prefetch={false}>{episode.employer.name}</Link>, d’après la signature du texte :</p>
                <blockquote>{proof.signature}</blockquote>
                <EmployerDoubt episode={episode} />
              </>
            )}
            {proof.reasons && <p className="doubt"><strong>Probablement la même personne.</strong> {capital(explain(proof.reasons))}.</p>}
          </>
        )}
        {statement && (
          <p>
            <Link className="text-link" href={`/organisations/${statement.from.id}`} prefetch={false}>{statement.from.name}</Link>{" "}
            <strong>{verbs[statement.kind] ?? statement.kind}</strong>{" "}
            {statement.to.id !== statement.from.id && <Link className="text-link" href={`/organisations/${statement.to.id}`} prefetch={false}>{statement.to.name}</Link>}
            {statement.start && `, le ${showDay(statement.start)}`}.
          </p>
        )}
        {statement && <Doubts doubts={statement.doubts} />}
        {renaming && <p>« {renaming.name} » est devenu <strong>{renaming.next}</strong> après le {showDay(renaming.until)}.</p>}
        {formerSector && (
          <p>
            Jusqu’au {showDay(formerSector.until)}, le secteur de <Link className="text-link" href={`/organisations/${formerSector.organization.id}`} prefetch={false}>{formerSector.organization.name}</Link> était : <strong>{formerSector.sector}</strong>, d’après sa forme juridique.
          </p>
        )}
        {registration && (
          <p>
            Association n° {registration.association.number}{registration.association.created && `, créée le ${showDay(registration.association.created)}`}{registration.association.closed && `, dissoute le ${showDay(registration.association.closed)}`}.
            {" "}Rapprochement probable avec <Link className="text-link" href={`/organisations/${registration.organization.id}`} prefetch={false}>{registration.organization.name}</Link>.
          </p>
        )}
        {listing && (
          <>
            <p>
              « {listing.label} »{listing.siren && `, SIREN ${listing.siren}`}, figure dans cette source.
              {listing.namesake ? " Plusieurs organismes portent ce nom, tous du même secteur. Fiche : " : proof.level === "probable" ? " Rapprochement probable avec " : " Fiche : "}<Link className="text-link" href={`/organisations/${listing.organization.id}`} prefetch={false}>{listing.organization.name}</Link>.
            </p>
            <p className="note">{listing.from === listing.to ? `Lu dans l’édition du ${showDay(listing.to)}.` : `Lu sans changement du ${showDay(listing.from)} au ${showDay(listing.to)}.`}</p>
          </>
        )}
        {activity && (
          <>
            <p>{!activity.title.toLowerCase().startsWith(activity.kind) && `${capital(activity.kind)} : `}<strong>{activity.title}</strong>{activity.date && ` (${showDate(activity.date)})`}.</p>
            {activity.person && (
              <p><Link className="text-link" href={`/personnes/${activity.person.id}`} prefetch={false}>{activity.person.name}</Link> : <strong>{activity.role}</strong>.</p>
            )}
            <p><Link className="text-link" href={`/chemin?de=${activity.id}`} prefetch={false}>Trouver le chemin vers une fiche</Link></p>
          </>
        )}
        <h2>Le document</h2>
        <dl className="metadata">
          <div><dt>Édition</dt><dd>{proof.editionOn ? showDay(proof.editionOn) : "Non datée"}</dd></div>
          <div><dt>Vérifié en ligne</dt><dd>{showDay(proof.checkedOn)}</dd></div>
          <div className="metadata-full"><dt>Licence</dt><dd>{proof.license}</dd></div>
          <div className="metadata-full"><dt>Fichier lu</dt><dd><a className="source-url" href={evidence.file} rel="noreferrer">{evidence.file}</a></dd></div>
          <div className="metadata-full"><dt>Endroit dans le fichier</dt><dd><code>{proof.locator}</code></dd></div>
          <div className="metadata-full"><dt>Empreinte SHA-256 {extracts[proof.source] ? "de l’extrait" : "du fichier"}</dt><dd><code>{evidence.sha256}</code>{extracts[proof.source] && <p className="note">{extracts[proof.source]}</p>}</dd></div>
          {listing?.first && (
            <>
              <div className="metadata-full"><dt>Première édition lue, le {showDay(listing.first.on)}</dt><dd><a className="source-url" href={listing.first.file} rel="noreferrer">{listing.first.file}</a></dd></div>
              <div className="metadata-full"><dt>Empreinte SHA-256 de cette édition</dt><dd><code>{listing.first.sha256}</code></dd></div>
            </>
          )}
        </dl>
      </div>
      <ReportError path={`/preuves/${id}`} />
    </div>
  );
}
