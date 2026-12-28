import { Fragment } from "react";
import Link from "next/link";
import { notFound, redirect } from "next/navigation";
import { ArrowLeft, ArrowRight, Building2, FileText } from "lucide-react";
import { EpisodeRows, Overridden } from "@/components/episodes";
import { AccountRows } from "@/components/accounts";
import { Doubts } from "@/components/doubts";
import { FilesRead } from "@/components/files";
import { ContractRows, ContractYears } from "@/components/contracts";
import { BrusselsSection } from "@/components/brussels";
import { Clients, LobbyMeans, LobbyRows, LobbyYears } from "@/components/lobbying";
import { ContactsLink, MeetingsSection } from "@/components/meetings";
import { ReportError } from "@/components/report";
import { isActive, isId, PAGE_SIZE, readCore, showDay, type FormerLink, type Doubt, type Link as ProvenLink, type Move, type Contracts, type Lobbies, type Authority, type Organization, type Reference, type Succession, type Accounts, type Brussels, type Meetings, type Company, type Group } from "@/lib/core";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<{ page?: string | string[] }> };

async function read({ params, searchParams }: Props) {
  const [{ id }, query] = await Promise.all([params, searchParams]);
  const page = /^[1-9]\d{0,5}$/.test(String(query.page)) ? Number(query.page) : 1;
  const organization = isId(id) ? await readCore<Organization>(`organismes/${id}?page=${page}`) : null;
  if (!organization) notFound();
  if (organization.id !== id.toLowerCase()) redirect(`/organisations/${organization.id}`);
  return { organization, page };
}

export async function generateMetadata(props: Props) {
  return { title: (await read(props)).organization.name };
}

const plain = (text: string) => text.normalize("NFD").replace(/[^a-z0-9]/gi, "").toLowerCase();

const Proofs = ({ ids, about }: { ids: string[]; about: string }) => ids.map((id, i) => (
  <Fragment key={id}>{i > 0 && " "}<Link className="text-link" href={`/preuves/${id}`} prefetch={false}>Pièce{ids.length > 1 && ` ${i + 1}`}<span className="visually-hidden"> : {about}</span></Link></Fragment>
));

// Ce qui rend cette fiche incertaine vaut pour toute la liste : une seule phrase, en tête.
const OwnDoubt = ({ items, own }: { items: (Reference | { doubts: Doubt[] })[]; own: string }) => <Doubts doubts={items.flatMap((item) => "doubts" in item ? item.doubts : []).filter((doubt) => doubt.id === own).slice(0, 1)} />;

// Chaque lien ouvre la pièce qui l'atteste. Une même personne morale se déduit du numéro SIREN affiché.
function Links({ items, own }: { items: (Reference | ProvenLink | FormerLink | Succession)[]; own: string }) {
  return (<>
    <OwnDoubt items={items} own={own} />
    <ul className="hierarchy">
      {items.map((item) => (
        <li key={item.id}>
          <Link className="text-link" href={`/organisations/${item.id}`} prefetch={false}>{item.name}</Link>
          {"seenOn" in item && <p className="note">Jusqu’au {showDay(item.seenOn)} au moins</p>}
          {"doubts" in item && <Doubts doubts={item.doubts.filter((doubt) => doubt.id !== own)} />}
          {"on" in item && <p className="note">Le {showDay(item.on)}</p>}
          {"proofs" in item && <p className="proof-links"><FileText size={15} aria-hidden="true" /><Proofs ids={item.proofs} about={item.name} /></p>}
        </li>
      ))}
    </ul>
  </>);
}

// La société mère ou les filiales, d’après la déclaration de chaque filiale.
function Companies({ items }: { items: Company[] }) {
  return (
    <ul className="hierarchy">
      {items.map((item) => (
        <li key={item.id}>
          <Link className="text-link" href={`/organisations/${item.id}`} prefetch={false}>{item.name}</Link>
          {item.left && <p><span className="tag">Absent de la dernière édition</span> Vu pour la dernière fois au registre le {showDay(item.left)}. Aucune pièce ne dit quand le lien a pris fin.</p>}
          <p className="note">{item.since && `Depuis le ${showDay(item.since)}. `}{item.declared && `Déclaré le ${showDay(item.declared)}.`}</p>
          <p className="proof-links"><FileText size={15} aria-hidden="true" /><Proofs ids={[item.proof]} about={item.name} /></p>
        </li>
      ))}
    </ul>
  );
}

// Ce que disent les décrets d’attributions, du plus récent au plus ancien.
function Authorities({ items, own }: { items: Authority[]; own: string }) {
  return (<>
    <OwnDoubt items={items} own={own} />
    <ul className="hierarchy">
      {items.map(({ id, name, acts, doubts }) => (
        <li key={id}>
          <Link className="text-link" href={`/organisations/${id}`} prefetch={false}>{name}</Link>
          <Doubts doubts={doubts.filter((doubt) => doubt.id !== own)} />
          <p className="proof-links"><FileText size={15} aria-hidden="true" />{acts.map((act, i) => (
            <Fragment key={act.proofs[0]}>{i > 0 && " "}<Link className="text-link" href={`/preuves/${act.proofs[0]}`} prefetch={false}>Décret publié le {showDay(act.on)}<span className="visually-hidden"> : {name}</span></Link></Fragment>
          ))}</p>
        </li>
      ))}
    </ul>
  </>);
}

// « Créé », « Remplacé par la direction B » : ce qu’un texte a changé à ce service.
const changes: Record<string, [string, string]> = { "création": ["Créé", ""], suppression: ["Supprimé", ""], remplacement: ["A remplacé", "Remplacé par"], "rattachement par texte": ["Rattaché à", ""] };

function Moves({ items, own }: { items: Move[]; own: string }) {
  return (<>
    <OwnDoubt items={items} own={own} />
    <ul className="hierarchy">
      {items.map((move) => (
        <li key={`${move.proof} ${move.newer}`}>
          {changes[move.kind][move.newer ? 0 : 1]}{move.other && <> <Link className="text-link" href={`/organisations/${move.other.id}`} prefetch={false}>{move.other.name}</Link></>}
          {move.effective ? ` le ${showDay(move.on)}` : `, par un texte publié le ${showDay(move.on)}`}
          <Doubts doubts={move.doubts.filter((doubt) => doubt.id !== own)} />
          <p className="proof-links"><FileText size={15} aria-hidden="true" /><Link className="text-link" href={`/preuves/${move.proof}`} prefetch={false}>{move.act}</Link></p>
        </li>
      ))}
    </ul>
  </>);
}

export default async function OrganizationPage(props: Props) {
  const { organization, page } = await read(props);
  const { id, name, kind, siren, association, parents, children, formerParents, formerChildren, formerNames, replaces, replacedBy, under, over, moves, listed, episodes, total } = organization;
  const [declared, served, awarded, won, accounts, brussels, meetings, hearings, diaries, group] = page === 1 ? await Promise.all([
    readCore<Lobbies>(`organismes/${id}/lobbying?limite=3`), readCore<Lobbies>(`organismes/${id}/lobbying?role=client&limite=3`),
    readCore<Contracts>(`organismes/${id}/marches?limite=3`), readCore<Contracts>(`organismes/${id}/marches?role=titulaire&limite=3`),
    readCore<Accounts>(`organismes/${id}/comptes`), readCore<Brussels>(`organismes/${id}/registre-europeen`), readCore<Meetings>(`organismes/${id}/rencontres?limite=3`), readCore<Meetings>(`organismes/${id}/auditions?limite=3`), readCore<Meetings>(`organismes/${id}/agendas?limite=3`),
    readCore<Group>(`organismes/${id}/groupe`),
  ]) : [];
  const current = episodes.filter(isActive);
  const past = episodes.filter((e) => !isActive(e));
  // Deux écritures qui ne diffèrent que par la casse ou les accents n'apprennent rien.
  const names = [...new Map(organization.names.map((other) => [plain(other), other])).values()].filter((other) => plain(other) !== plain(name));
  const pages = Math.ceil(total / PAGE_SIZE);

  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><Building2 size={18} aria-hidden="true" /> {kind ?? "Organisme"}</div>
        <h1>{name}</h1>
        {siren && (
          <p>
            <a className="text-link" href={`https://annuaire-entreprises.data.gouv.fr/entreprise/${siren}`} rel="noreferrer">SIREN {siren}</a>
            {organization.sirenLevel === "probable" && ", probable : seul organisme de ce nom au répertoire officiel"}
            {organization.sirenProof && <>{" · "}<Proofs ids={[organization.sirenProof]} about={`SIREN ${siren}`} /></>}
          </p>
        )}
        {organization.sector && <p>Secteur {organization.sector}, {organization.sectorLevel === "probable" && "probable : "}{organization.sectorReason}{organization.sectorProof && <>{" · "}<Proofs ids={[organization.sectorProof]} about={`secteur ${organization.sector}`} /></>}</p>}
        {association && (
          <p>
            Association n° {association.number}{association.created && `, créée le ${showDay(association.created)}`}{association.closed && `, dissoute le ${showDay(association.closed)}`}.
            {" "}Rapprochement probable : seule association de ce titre au répertoire national.
            {" "}<Proofs ids={[association.id]} about="inscription au répertoire" />
          </p>
        )}
        {listed && !listed.current && <p>L’annuaire de l’administration ne donne plus de service de ce nom. {listed.from === listed.to ? `Il y était le ${showDay(listed.to)}.` : `Il y était du ${showDay(listed.from)} au ${showDay(listed.to)}, d’après les éditions que nous avons lues.`} <Proofs ids={listed.proofs} about="présence dans l’annuaire" /></p>}
        {!organization.identified && <p>Nom cité dans une déclaration ou un acte. Cet organisme n’est pas encore rattaché à un référentiel officiel.</p>}
      </header>
      {organization.overridden && <Overridden />}
      <div className="profile-columns">
        <div>
          {current.length > 0 && (
            <section className="profile-section" aria-labelledby="actuels">
              <h2 id="actuels">En fonction</h2>
              <EpisodeRows episodes={current} people />
            </section>
          )}
          {past.length > 0 && (
            <section className="profile-section" aria-labelledby="passes">
              <h2 id="passes">Par le passé</h2>
              <p>Fonctions terminées, ou dont la fin n’est pas connue.</p>
              <EpisodeRows episodes={past} people />
            </section>
          )}
          {episodes.length === 0 && <p className="empty">{total ? "Cette page est vide." : "Aucune personne documentée dans cet organisme. Ses services ont peut-être les leurs."}</p>}
          {pages > 1 && (
            <nav className="pagination" aria-label="Pagination">
              {page > 1 ? <Link className="button button-outline" href={`/organisations/${id}?page=${page - 1}`}><ArrowLeft size={17} aria-hidden="true" /> Précédente</Link> : <span />}
              <span>Page {page} sur {pages}</span>
              {page < pages ? <Link className="button button-outline" href={`/organisations/${id}?page=${page + 1}`}>Suivante <ArrowRight size={17} aria-hidden="true" /></Link> : <span />}
            </nav>
          )}
          {declared && served && declared.declared + declared.means.length + served.served > 0 && (
            <section className="profile-section" aria-labelledby="lobbying">
              <h2 id="lobbying">Lobbying</h2>
              <p>Déclaré au répertoire de la HATVP, pour l’année en cours et les cinq précédentes.</p>
              <LobbyMeans means={declared.means.slice(0, 2)} />
              {declared.means.length > 2 && <p><Link className="text-link" href={`/organisations/${id}/lobbying`} prefetch={false}>Voir les {declared.means.length} exercices</Link></p>}
              {declared.items.length > 0 && <>
                <h3>Actions déclarées : {declared.declared.toLocaleString("fr-FR")}</h3>
                <LobbyYears years={declared.years} />
                <Clients clients={declared.clients} />
                <LobbyRows items={declared.items} />
                <p><Link className="text-link" href={`/organisations/${id}/lobbying`} prefetch={false}>Voir toutes les actions déclarées</Link></p>
              </>}
              {served.items.length > 0 && <>
                <h3>Actions menées par un autre pour cet organisme : {served.served.toLocaleString("fr-FR")}</h3>
                <LobbyYears years={served.years} />
                <LobbyRows items={served.items} />
                <p><Link className="text-link" href={`/organisations/${id}/lobbying?role=client`} prefetch={false}>Voir toutes les actions menées pour cet organisme</Link></p>
              </>}
            </section>
          )}
          {brussels && <BrusselsSection brussels={brussels} />}
          {hearings && <MeetingsSection meetings={hearings} kind="organismes" id={id} nature="auditions" />}
          {meetings && <MeetingsSection meetings={meetings} kind="organismes" id={id} nature="rencontres" />}
          {diaries && <MeetingsSection meetings={diaries} kind="organismes" id={id} nature="agendas" />}
          <ContactsLink kind="organismes" id={id} shown={[meetings?.total, hearings?.total, diaries?.total, (declared?.declared ?? 0) + (declared?.served ?? 0)].filter(Boolean).length > 1} />
          {awarded && won && awarded.awarded + won.won > 0 && (
            <section className="profile-section" aria-labelledby="marches">
              <h2 id="marches">Marchés publics</h2>
              {awarded.items.length > 0 && <>
                <h3>Marchés passés : {awarded.awarded.toLocaleString("fr-FR")}</h3>
                <ContractYears years={awarded.years} />
                <ContractRows items={awarded.items} />
                <p><Link className="text-link" href={`/organisations/${id}/marches`} prefetch={false}>Voir tous les marchés passés</Link></p>
              </>}
              {won.items.length > 0 && <>
                <h3>Marchés obtenus : {won.won.toLocaleString("fr-FR")}</h3>
                <ContractYears years={won.years} />
                <ContractRows items={won.items} />
                <p><Link className="text-link" href={`/organisations/${id}/marches?role=titulaire`} prefetch={false}>Voir tous les marchés obtenus</Link></p>
              </>}
            </section>
          )}
          {accounts && accounts.items.length > 0 && (
            <section className="profile-section" aria-labelledby="comptes">
              <h2 id="comptes">Comptes déposés</h2>
              <p>Un dépôt prouve que l’organisme existait à cette date, et sous quel nom. Les montants ne sont pas repris.</p>
              <AccountRows accounts={accounts.items.slice(0, 3)} />
              {accounts.items.length > 3 && <details className="more"><summary>{accounts.items.length - 3} dépôt{accounts.items.length > 4 && "s"} plus ancien{accounts.items.length > 4 && "s"}</summary><AccountRows accounts={accounts.items.slice(3)} /></details>}
              <details className="more"><summary>Fichiers lus</summary><FilesRead files={accounts.files} /></details>
            </section>
          )}
          <p><Link className="text-link" href={`/liens/${id}`} prefetch={false}>Voir les fiches reliées</Link></p>
        <p><Link className="text-link" href={`/chemin?de=${id}`} prefetch={false}>Trouver le chemin vers une autre fiche</Link></p>
          <ReportError path={`/organisations/${id}`} />
        </div>
        {(parents.length + children.length + formerParents.length + formerChildren.length + formerNames.length + replaces.length + replacedBy.length + under.length + over.length + moves.length > 0 || names.length > 0 || organization.sameLegalUnit.length > 0 || (group && group.parents.length + group.children.length > 0)) && (
          <aside className="profile-sidebar" aria-label="Organisation">
            {formerNames.length > 0 && <><h2>Anciens noms</h2><ul className="hierarchy">{formerNames.map((former) => <li key={former.until}>{former.name}<p className="note">{former.from ? `Du ${showDay(former.from)} au ${showDay(former.until)}` : `Jusqu’au ${showDay(former.until)}`}</p><p className="proof-links"><FileText size={15} aria-hidden="true" /><Link className="text-link" href={`/preuves/${former.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {former.name}</span></Link></p></li>)}</ul><p className="note"><a className="text-link" href={`https://annuaire-entreprises.data.gouv.fr/entreprise/${siren}`} rel="noreferrer">Base SIRENE, Insee</a></p></>}
            {replacedBy.length > 0 && <><h2>Remplacée par</h2><Links items={replacedBy} own={id} /></>}
            {replaces.length > 0 && <><h2>Remplace</h2><Links items={replaces} own={id} /></>}
            {parents.length > 0 && <><h2>Rattaché à</h2><Links items={parents} own={id} /></>}
            {children.length > 0 && <><h2>Services rattachés ({children.length})</h2><Links items={children} own={id} /></>}
            {moves.length > 0 && <><h2>Créations, fusions et rattachements</h2><Moves items={moves} own={id} /></>}
            {under.length > 0 && <><h2>Sous l’autorité de</h2><Authorities items={under} own={id} /></>}
            {over.length > 0 && <><h2>Administrations sous son autorité ({over.length})</h2><Authorities items={over} own={id} /></>}
            {formerParents.length > 0 && <><h2>Auparavant rattaché à</h2><Links items={formerParents} own={id} /></>}
            {formerChildren.length > 0 && <><h2>Anciens services ({formerChildren.length})</h2><Links items={formerChildren} own={id} /></>}
            {group && group.parents.length > 0 && <><h2>{group.parents[0].head ? "Tête du groupe" : "Société mère"}</h2><Companies items={group.parents} /></>}
            {group && group.children.length > 0 && <><h2>Filiales connues ici ({group.children.filter((child) => !child.left).length})</h2><Companies items={group.children} /></>}
            {organization.sameLegalUnit.length > 0 && <><h2>Même personne morale</h2><Links items={organization.sameLegalUnit} own={id} /></>}
            {names.length > 0 && <><h2>Autres écritures</h2><ul className="hierarchy">{names.map((other) => <li key={other}>{other}</li>)}</ul></>}
          </aside>
        )}
      </div>
    </div>
  );
}
