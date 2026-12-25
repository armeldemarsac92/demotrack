import Link from "next/link";
import { ArrowRight, Building2, UserRound } from "lucide-react";
import { SearchForm, type Filters } from "@/components/search-form";
import { capital, readCore, summarize, type Found } from "@/lib/core";

type Props = { searchParams: Promise<Record<string, string | string[] | undefined>> };

// Le titre annonce la recherche : c'est la première chose que lit un lecteur d'écran.
export async function generateMetadata({ searchParams }: Props) {
  const { q } = await searchParams;
  return { title: typeof q === "string" && q.trim() ? `Recherche : ${q.trim().slice(0, 100)}` : "Recherche" };
}

const LIMIT = 30;
const count = new Intl.NumberFormat("fr-FR");

// Ce qui départage deux fiches du même nom, sans les ouvrir.
function describe(found: Found) {
  if (found.kind === "organisme")
    return [found.type && capital(found.type), found.parent, found.people ? `${count.format(found.people)} ${found.people > 1 ? "personnes" : "personne"}` : null].filter(Boolean).join(" · ") || "Organisme";
  return summarize(found.latest);
}

export default async function SearchPage({ searchParams }: Props) {
  const query = await searchParams;
  const text = (key: string) => (typeof query[key] === "string" ? query[key].trim() : "");
  const year = (key: string) => (/^\d{4}$/.test(text(key)) ? text(key) : "");
  const values: Filters = { q: text("q"), type: ["personne", "organisme"].includes(text("type")) ? text("type") : "", de: year("de"), a: year("a") };
  const sent = Object.entries({ ...values, limite: String(LIMIT) }).filter(([, value]) => value);
  const results = values.q ? await readCore<Found[]>(`recherche?${new URLSearchParams(sent)}`) : null;

  return (
    <div className="frame standard-page">
      <header className="page-heading"><h1>Recherche</h1></header>
      <SearchForm values={values} />
      {results && (
        <section className="search-results" aria-label="Résultats">
          {results.length === 0 ? <p className="empty">Aucun résultat. Essayez un nom seul, ou élargissez la période.</p> : (
            <ul className="entity-list">
              {results.map((found) => {
                const Icon = found.kind === "personne" ? UserRound : Building2;
                return (
                  <li key={found.id}>
                    <Link className="entity-row" href={`/${found.kind === "personne" ? "personnes" : "organisations"}/${found.id}`} prefetch={false}>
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
          )}
          {results.length === LIMIT && <p className="note search-more">Seuls les {LIMIT} résultats les plus proches sont affichés. Précisez le nom ou la période pour en voir d’autres.</p>}
        </section>
      )}
    </div>
  );
}
