import Link from "next/link";
import { Years } from "@/components/years";
import { showDate, type Contracts, type Party } from "@/lib/core";

const parties = (list: Party[]) => list.map((party, i) => (
  <span key={party.number}>{i > 0 && ", "}{party.id ? <Link className="text-link" href={`/organisations/${party.id}`} prefetch={false}>{party.name}</Link> : party.name ? `${party.name} (${party.number})` : party.number}</span>
));

const euros = (amount: number) => amount.toLocaleString("fr-FR", { style: "currency", currency: "EUR", maximumFractionDigits: 2, trailingZeroDisplay: "stripIfInteger" });
const months = (value: string) => `${Number(value).toLocaleString("fr-FR")} mois`;

// Le montant, la durée et les modifications sont ceux du fichier, sans calcul.
export function ContractRows({ items }: { items: Contracts["items"] }) {
  return (
    <ul className="hierarchy">
      {items.map((item) => (
        <li key={item.key}>
          <h3>{item.subject}</h3>
          <p>Passé par {parties(item.buyers)}{item.holders.length > 0 && <>, attribué à {parties(item.holders)}</>}</p>
          <p className="note">{[item.date && `Notifié le ${showDate(item.date)}`, item.amount !== null && euros(item.amount), item.months && months(item.months), item.nature, item.procedure].filter(Boolean).join(" · ")}</p>
          {item.changes.length > 0 && (
            <details className="more">
              <summary>{item.changes.length} modification{item.changes.length > 1 && "s"}<span className="visually-hidden"> : {item.subject}</span></summary>
              <ul>
                {item.changes.map((change, i) => (
                  <li key={i}>{[change.date ? showDate(change.date, "le ") : "date non publiée", change.subject, change.amount && `montant : ${euros(Number(change.amount))}`, change.months && `durée : ${months(change.months)}`,
                    change.holders && `nouveau titulaire : ${change.holders}`].filter(Boolean).join(" · ")}</li>
                ))}
              </ul>
            </details>
          )}
          <p><Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.subject}</span></Link></p>
        </li>
      ))}
    </ul>
  );
}

export function ContractYears({ years }: { years: Contracts["years"] }) {
  return (
    <>
      <Years years={years} caption="Par année de notification" unit="Marchés" />
      <p className="note">Tous les acheteurs ne publient pas tous leurs marchés, et la dernière année est incomplète. Les montants sont des estimations ou des plafonds, parfois fictifs : leur somme serait fausse. Le montant médian partage la liste en deux moitiés. Quand un acheteur republie un marché en corrigeant son objet ou son titulaire, ce marché compte deux fois : environ 1 sur 200, d’après les fichiers lus le 25 décembre 2026.</p>
    </>
  );
}
