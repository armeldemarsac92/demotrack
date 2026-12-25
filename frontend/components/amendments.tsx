import { ArrowUpRight } from "lucide-react";
import { capital, showDate, type Amendments } from "@/lib/core";

// Chaque ligne ouvre la page officielle de l'amendement.
export function AmendmentRows({ items }: { items: Amendments["items"] }) {
  return (
    <ul className="hierarchy">
      {items.map((item) => (
        <li key={item.key}>
          <a className="text-link" href={item.url} rel="noreferrer">{item.title}<ArrowUpRight size={15} aria-hidden="true" /></a>
          {item.bill && <p>{item.billUrl ? <a className="text-link" href={item.billUrl} rel="noreferrer">{capital(item.bill)}</a> : capital(item.bill)}</p>}
          <p className="note">{[item.place && capital(item.place.toLowerCase()), item.date && `Déposé le ${showDate(item.date)}`, item.status].filter(Boolean).join(" · ")}</p>
        </li>
      ))}
    </ul>
  );
}
