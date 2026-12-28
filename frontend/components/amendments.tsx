import Link from "next/link";
import { ArrowUpRight } from "lucide-react";
import { capital, showDate, showDay, type Amendments } from "@/lib/core";

const periods: Record<string, string> = { "assemblee-amendements-archives": "À l’Assemblée nationale, de juillet 2012 à juin 2024 : seulement ceux que cette personne a déposés.", "assemblee-amendements": "À l’Assemblée nationale, depuis juillet 2024.", "senat-amendements": "Au Sénat, depuis 2001.", "parlement-europeen-amendements": "Au Parlement européen, depuis juillet 2019." };

// La période que couvrent les fichiers lus.
export const covered = ({ files }: Amendments) => files.map((read) => periods[read.source]).filter(Boolean).join(" ");

// Chaque ligne ouvre la page officielle de l'amendement, et la pièce lue.
export function AmendmentRows({ items }: { items: Amendments["items"] }) {
  return (
    <ul className="hierarchy">
      {items.map((item) => (
        <li key={item.key}>
          {item.url ? <a className="text-link" href={item.url} rel="noreferrer">{item.title}<ArrowUpRight size={15} aria-hidden="true" /></a> : item.title}
          {item.bill && <p>{item.billUrl ? <a className="text-link" href={item.billUrl} rel="noreferrer">{capital(item.bill)}</a> : capital(item.bill)}</p>}
          {item.under && <p className="note">Sous-amendement{item.parent && item.parentUrl && <>, sur l’<a className="text-link" href={item.parentUrl} rel="noreferrer">{item.parent.replace(/^A/, "a")}</a></>}</p>}
          <p className="note">{[item.place && capital(item.place.toLowerCase()), item.date && `Déposé le ${showDate(item.date)}`, item.status && (item.decided ? `${item.status} le ${showDay(item.decided)}` : item.status)].filter(Boolean).join(" · ")}</p>
          <p><Link className="text-link" href={`/preuves/${item.id}`} prefetch={false}>Pièce<span className="visually-hidden"> : {item.title}</span></Link></p>
        </li>
      ))}
    </ul>
  );
}
