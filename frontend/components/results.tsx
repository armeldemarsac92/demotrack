import Link from "next/link";
import { ArrowRight, Building2, UserRound } from "lucide-react";
import { capital, summarize, type Found } from "@/lib/core";

const count = new Intl.NumberFormat("fr-FR");

// Ce qui départage deux fiches du même nom, sans les ouvrir.
function describe(found: Found) {
  if (found.kind === "organisme")
    return [found.type && capital(found.type), found.parent, found.people ? `${count.format(found.people)} ${found.people > 1 ? "personnes" : "personne"}` : null].filter(Boolean).join(" · ") || "Organisme";
  return summarize(found.latest);
}

export function Results({ results, href }: { results: Found[]; href: (found: Found) => string }) {
  return (
    <ul className="entity-list">
      {results.map((found) => {
        const Icon = found.kind === "personne" ? UserRound : Building2;
        return (
          <li key={found.id}>
            <Link className="entity-row" href={href(found)} prefetch={false}>
              <span className="entity-icon"><Icon size={20} strokeWidth={1.7} aria-hidden="true" /></span>
              <span className="entity-text">
                <strong>{found.name}</strong>
                <span>{describe(found)}</span>
              </span>
              <ArrowRight size={18} aria-hidden="true" />
            </Link>
          </li>
        );
      })}
    </ul>
  );
}
