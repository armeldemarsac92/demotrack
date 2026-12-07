import { ArrowRight, Search } from "lucide-react";
import { MAX_SEARCH_LENGTH, type Career, type CareerFilters, type Kind } from "@/lib/api";

const careerChoices = [
  { key: "source", label: "Source", options: [
    ["dila", "Annuaire de l’État"], ["hatvp", "HATVP"], ["assemblee", "Assemblée nationale"],
    ["senat", "Sénat"], ["biographies", "Notices institutionnelles"],
  ] },
  { key: "sector", label: "Secteur de la fonction", options: [["public", "Public"], ["private", "Privé"]] },
  { key: "roleKind", label: "Type de fonction", options: [
    ["mandate", "Mandat"], ["public_mandate", "Mandat déclaré"], ["professional", "Activité professionnelle"],
    ["management", "Fonction dirigeante"], ["consulting", "Activité de conseil"],
  ] },
  { key: "proofNature", label: "Nature de la preuve", options: [
    ["observed", "Observation documentaire"], ["declaration", "Déclaration publiée"],
    ["parliamentary-record", "Document parlementaire"], ["institutional-biography", "Notice institutionnelle"],
  ] },
] as const;

export function SearchForm({ q = "", kind, career, organizationId, careerFilters, hero = false, collaborations = false, collaborationMode }: {
  q?: string; kind?: Kind; career?: Career; organizationId?: string; careerFilters?: CareerFilters; hero?: boolean; collaborations?: boolean;
  collaborationMode?: "declared";
}) {
  return (
    <form className={hero ? "search-form search-hero" : careerFilters ? "search-form search-with-career-filters" : "search-form"}
      action={collaborations ? "/recherche/collaborations" : "/recherche"} method="get" role="search">
      <label className="visually-hidden" htmlFor="search-query">{collaborations ? "Rechercher un nom dans les collaborations" :
        career ? "Rechercher une personne" : "Rechercher une personne ou une organisation"}</label>
      <div className="search-field">
        <Search size={20} aria-hidden="true" />
        <input id="search-query" type="search" name="q" defaultValue={q} maxLength={MAX_SEARCH_LENGTH}
          minLength={collaborations ? 2 : undefined} required={collaborations}
          placeholder={collaborations ? "Un nom de collaborateur ou de député…" :
            career ? "Un nom de personne…" : "Un nom, une administration, un sigle…"} />
      </div>
      {kind && <input type="hidden" name="kind" value={kind} />}
      {career && <input type="hidden" name="career" value={career} />}
      {organizationId && <input type="hidden" name="organizationId" value={organizationId} />}
      {collaborations && collaborationMode && <input type="hidden" name="mode" value={collaborationMode} />}
      <button className="button button-primary" type="submit">Rechercher <ArrowRight size={17} aria-hidden="true" /></button>
      {careerFilters && (
        <fieldset className="career-filters">
          <legend>Critères sur les fonctions</legend>
          {careerChoices.map(({ key, label, options }) => (
            <label key={key}>{label}
              <select name={key} defaultValue={careerFilters[key] ?? ""}>
                <option value="">Tous</option>
                {options.map(([value, name]) => <option value={value} key={value}>{name}</option>)}
              </select>
            </label>
          ))}
          <label>Année de début de période
            <input name="fromYear" type="number" min="1000" max="9999" defaultValue={careerFilters.fromYear} />
          </label>
          <label>Année de fin de période
            <input name="toYear" type="number" min="1000" max="9999" defaultValue={careerFilters.toYear} />
          </label>
        </fieldset>
      )}
    </form>
  );
}
