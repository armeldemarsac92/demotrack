import { ArrowRight, Search } from "lucide-react";

export type Filters = { q: string; type: string; de: string; a: string };

export function SearchForm({ values }: { values?: Filters }) {
  return (
    <form className={values ? "search-form search-with-filters" : "search-form search-hero"} action="/recherche" method="get" role="search">
      <label className="visually-hidden" htmlFor="search-query">Rechercher une personne ou un organisme</label>
      <div className="search-field">
        <Search size={20} aria-hidden="true" />
        <input id="search-query" type="search" name="q" defaultValue={values?.q} maxLength={300} required placeholder="Un nom, une administration, une fonction…" />
      </div>
      <button className="button button-primary" type="submit">Rechercher <ArrowRight size={17} aria-hidden="true" /></button>
      {values && (
        <div className="graph-filters search-filters">
          <label>Afficher
            <select name="type" defaultValue={values.type}>
              <option value="">Personnes et organismes</option>
              <option value="personne">Personnes</option>
              <option value="organisme">Organismes</option>
            </select>
          </label>
          <label>En fonction à partir de<input name="de" type="number" min={1900} max={2100} placeholder="2010" defaultValue={values.de} /></label>
          <label>et jusqu’à<input name="a" type="number" min={1900} max={2100} placeholder="2015" defaultValue={values.a} /></label>
        </div>
      )}
    </form>
  );
}
