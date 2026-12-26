import Link from "next/link";
import { ArrowUpRight } from "lucide-react";
import { Doubts } from "@/components/doubts";
import { Years } from "@/components/years";
import { explain, showDate, type Doubt, type Lobbies, type Reference } from "@/lib/core";

const names = (list: Reference[], doubts: Doubt[]) => list.map((org, i) => (
  <span key={org.id}>{i > 0 && ", "}<Link className="text-link" href={`/organisations/${org.id}`} prefetch={false}>{org.name}</Link>{doubts.some((doubt) => doubt.id === org.id) && " (probable)"}</span>
));

// Le répertoire ne nomme aucun responsable : seules des catégories sont déclarées, et le texte le dit.
export function LobbyRows({ items }: { items: Lobbies["items"] }) {
  return (
    <ul className="hierarchy">
      {items.map((item) => (
        <li key={item.key}>
          <h3>{item.subject}</h3>
          <p>Déclaré par {names(item.declarants, item.doubts)}{item.clients.length > 0 ? <>, pour {names(item.clients, item.doubts)}{item.own && " et pour son propre compte"}</> : item.own && ", pour son propre compte"}</p>
          <Doubts doubts={item.doubts} />
          {item.from && item.to && <p className="note">Exercice du {showDate(item.from)} au {showDate(item.to)}</p>}
          <details className="more">
            <summary>Détail<span className="visually-hidden"> : {item.subject}</span></summary>
            {item.targets.length > 0 && <><h4>Catégories de responsables visées</h4><p className="note">Aucune personne n’est nommée dans le répertoire.</p><ul>{item.targets.map((target) => <li key={target}>{target}</li>)}</ul></>}
            {item.decisions.length > 0 && <><h4>Décisions concernées</h4><ul>{item.decisions.map((decision) => <li key={decision}>{decision}</li>)}</ul></>}
            {item.actions.length > 0 && <><h4>Actions menées</h4><ul>{item.actions.map((action) => <li key={action}>{action}</li>)}</ul></>}
          </details>
          <p><a className="text-link" href={item.url} rel="noreferrer">Page officielle du déclarant, fiche {item.key}<ArrowUpRight size={15} aria-hidden="true" /></a> <Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.subject}</span></Link></p>
        </li>
      ))}
    </ul>
  );
}

export function LobbyYears({ years }: { years: Lobbies["years"] }) {
  return (
    <>
      <Years years={years} caption="Par année de début d’exercice" unit="Actions" />
      <p className="note">Les déclarations arrivent après la fin de chaque exercice : la dernière année est incomplète.</p>
    </>
  );
}

export function Clients({ clients }: { clients: Lobbies["clients"] }) {
  if (clients.length === 0) return null;
  return (
    <details className="more">
      <summary>Clients déclarés ({clients.length.toLocaleString("fr-FR")})</summary>
      <ul>{clients.map((client) => <li key={client.id}><Link className="text-link" href={`/organisations/${client.id}`} prefetch={false}>{client.name}</Link>, {client.actions.toLocaleString("fr-FR")} action{client.actions > 1 && "s"}{client.doubt && `, rattachement probable : ${explain(client.doubt)}`}</li>)}</ul>
    </details>
  );
}
