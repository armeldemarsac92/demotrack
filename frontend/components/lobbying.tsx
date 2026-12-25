import Link from "next/link";
import { ArrowUpRight } from "lucide-react";
import { showDate, type Lobbies, type Reference } from "@/lib/core";

const names = (list: Reference[]) => list.map((org, i) => (
  <span key={org.id}>{i > 0 && ", "}<Link className="text-link" href={`/organisations/${org.id}`} prefetch={false}>{org.name}</Link></span>
));

// Le répertoire ne nomme aucun responsable : seules des catégories sont déclarées, et le texte le dit.
export function LobbyRows({ items }: { items: Lobbies["items"] }) {
  return (
    <ul className="hierarchy">
      {items.map((item) => (
        <li key={item.key}>
          <h3>{item.subject}</h3>
          <p>Déclaré par {names(item.declarants)}{item.clients.length > 0 ? <>, pour {names(item.clients)}{item.own && " et pour son propre compte"}</> : item.own && ", pour son propre compte"}</p>
          {item.from && item.to && <p className="note">Exercice du {showDate(item.from)} au {showDate(item.to)}</p>}
          <details className="more">
            <summary>Détail<span className="visually-hidden"> : {item.subject}</span></summary>
            {item.targets.length > 0 && <><h4>Catégories de responsables visées</h4><p className="note">Aucune personne n’est nommée dans le répertoire.</p><ul>{item.targets.map((target) => <li key={target}>{target}</li>)}</ul></>}
            {item.decisions.length > 0 && <><h4>Décisions concernées</h4><ul>{item.decisions.map((decision) => <li key={decision}>{decision}</li>)}</ul></>}
            {item.actions.length > 0 && <><h4>Actions menées</h4><ul>{item.actions.map((action) => <li key={action}>{action}</li>)}</ul></>}
          </details>
          <p><a className="text-link" href={item.url} rel="noreferrer">Page officielle du déclarant, fiche {item.key}<ArrowUpRight size={15} aria-hidden="true" /></a></p>
        </li>
      ))}
    </ul>
  );
}
