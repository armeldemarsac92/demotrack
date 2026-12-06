import { ArrowRight, Search } from "lucide-react";
import { MAX_SEARCH_LENGTH, type Kind } from "@/lib/api";

export function SearchForm({ q = "", kind, hero = false }: { q?: string; kind?: Kind; hero?: boolean }) {
  return (
    <form className={hero ? "search-form search-hero" : "search-form"} action="/recherche" method="get" role="search">
      <label className="visually-hidden" htmlFor="search-query">Rechercher une personne ou une organisation</label>
      <div className="search-field">
        <Search size={20} aria-hidden="true" />
        <input id="search-query" type="search" name="q" defaultValue={q} maxLength={MAX_SEARCH_LENGTH} placeholder="Un nom, une administration, un sigle…" />
      </div>
      {kind && <input type="hidden" name="kind" value={kind} />}
      <button className="button button-primary" type="submit">Rechercher <ArrowRight size={17} aria-hidden="true" /></button>
    </form>
  );
}
