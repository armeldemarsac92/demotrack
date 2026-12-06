import { ArrowRight, Search } from "lucide-react";
import { MAX_SEARCH_LENGTH, type Career, type Kind } from "@/lib/api";

export function SearchForm({ q = "", kind, career, organizationId, hero = false }: {
  q?: string; kind?: Kind; career?: Career; organizationId?: string; hero?: boolean;
}) {
  return (
    <form className={hero ? "search-form search-hero" : "search-form"} action="/recherche" method="get" role="search">
      <label className="visually-hidden" htmlFor="search-query">{career ? "Rechercher une personne" : "Rechercher une personne ou une organisation"}</label>
      <div className="search-field">
        <Search size={20} aria-hidden="true" />
        <input id="search-query" type="search" name="q" defaultValue={q} maxLength={MAX_SEARCH_LENGTH}
          placeholder={career ? "Un nom de personne…" : "Un nom, une administration, un sigle…"} />
      </div>
      {kind && <input type="hidden" name="kind" value={kind} />}
      {career && <input type="hidden" name="career" value={career} />}
      {organizationId && <input type="hidden" name="organizationId" value={organizationId} />}
      <button className="button button-primary" type="submit">Rechercher <ArrowRight size={17} aria-hidden="true" /></button>
    </form>
  );
}
