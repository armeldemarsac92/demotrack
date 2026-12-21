import { ArrowRight, Search } from "lucide-react";
import { MAX_SEARCH_LENGTH, type Career, type CareerFilters, type Kind } from "@/lib/api";
import { type OrganizationSearchMode } from "@/lib/canonical-search";

const textSources = [
  ["dila", "Annuaire de l’État"], ["hatvp", "Déclarations d’intérêts et d’activités (HATVP)"],
  ["lobbying", "Répertoire des représentants d’intérêts (HATVP)"],
  ["assemblee", "Assemblée nationale"], ["assemblee-archives", "Archives de l’Assemblée nationale"],
  ["senat", "Sénat"], ["biographies", "Notices biographiques officielles"],
  ["ecologie-biographies", "Notices de la Transition écologique"], ["bercy-biographies", "Nominations de Bercy"],
  ["idf-regional-councillors", "Conseil régional d’Île-de-France"], ["rne-regional-councillors", "Conseillers régionaux (RNE)"],
  ["morbihan-energies-committee", "Comité syndical de Morbihan Énergies"],
  ["documented-transitions", "Parcours professionnels documentés"],
  ["jorf", "Journal officiel"], ["entreprises", "Répertoire des entreprises"],
] as const;

const careerChoices = [
  { key: "source", label: "Source", options: [
    ...textSources,
    ["hatvp-mobility-opinions", "Avis de mobilité de la HATVP"],
    ["assemblee-hearings", "Auditions de l’Assemblée nationale"],
    ["senat-hearings", "Auditions du Sénat"],
    ["employer-affiliation", "Site de l’employeur"],
    ["groupe-sos-news", "Publications du Groupe SOS"],
    ["france-invest-studies", "Études de France Invest"],
  ] },
  { key: "sector", label: "Secteur de la fonction", options: [["public", "Public"], ["private", "Privé"]] },
  { key: "roleKind", label: "Type de fonction", options: [
    ["mandate", "Mandat"], ["public_mandate", "Mandat déclaré"], ["professional", "Activité professionnelle"],
    ["parliamentary_mandate", "Mandat parlementaire"], ["elected_mandate", "Mandat électif"],
    ["management", "Fonction dirigeante"], ["consulting", "Activité de conseil"],
    ["lobbying_representative", "Représentation d’intérêts"], ["parliamentary_collaboration", "Collaboration parlementaire"],
    ["administrative_assignment", "Fonction administrative"], ["ministerial_cabinet", "Cabinet ministériel"],
    ["ministerial_office", "Fonction ministérielle"],
    ["professional_affiliation", "Affiliation professionnelle"], ["registered_management", "Direction déclarée au répertoire"],
  ] },
  { key: "proofNature", label: "Nature de la preuve", options: [
    ["observed", "Observation documentaire"], ["declaration", "Déclaration publiée"],
    ["parliamentary-record", "Document parlementaire"], ["institutional-biography", "Notice institutionnelle"],
    ["official_record", "Document officiel"],
  ] },
] as const;

const modeTerms: Record<OrganizationSearchMode, { label: string; placeholder: string }> = {
  "lobbying-topic": {
    label: "Rechercher un objet ou un domaine de représentation d’intérêts",
    placeholder: "Un objet ou un domaine déclaré…",
  },
  "lobbying-client": {
    label: "Rechercher un client déclaré par son nom",
    placeholder: "Un nom de client déclaré…",
  },
  "public-contracts": {
    label: "Rechercher une organisation dans les marchés publics",
    placeholder: "Un nom d’organisation, un SIREN, un SIRET…",
  },
};

export function SearchForm({ q = "", kind, career, mode, organizationId, careerFilters, hero = false, scope, collaborationMode, textSource }: {
  q?: string; kind?: Kind; career?: Career; organizationId?: string; careerFilters?: CareerFilters; hero?: boolean;
  mode?: OrganizationSearchMode;
  scope?: "collaborations" | "shared-employers";
  collaborationMode?: "declared";
  textSource?: string;
}) {
  const collaborations = scope === "collaborations";
  const sharedEmployers = scope === "shared-employers";
  const action = collaborations ? "/recherche/collaborations" : sharedEmployers ? "/recherche/employeurs-communs" : "/recherche";
  const label = collaborations ? "Rechercher un nom dans les collaborations"
    : sharedEmployers ? "Rechercher par nom d’employeur, SIREN ou nom de responsable public"
    : mode ? modeTerms[mode].label
    : career ? "Rechercher une personne" : "Rechercher une personne ou une organisation";
  const placeholder = collaborations ? (collaborationMode ? "Un nom de collaborateur ou de parlementaire…" : "Un nom de collaborateur ou de député…")
    : sharedEmployers ? "Un employeur, un SIREN, un responsable public…"
    : mode ? modeTerms[mode].placeholder
    : career ? "Un nom de personne…" : hero ? "Un nom, une administration, un sigle…" : "Un nom, un sigle, un SIREN, un SIRET…";

  return (
    <form className={hero ? "search-form search-hero" : careerFilters || textSource !== undefined ? "search-form search-with-career-filters" : "search-form"}
      action={action} method="get" role="search">
      <label className="visually-hidden" htmlFor="search-query">{label}</label>
      <div className="search-field">
        <Search size={20} aria-hidden="true" />
        <input id="search-query" type="search" name="q" defaultValue={q} maxLength={MAX_SEARCH_LENGTH}
          minLength={scope ? 2 : undefined} required={collaborations} placeholder={placeholder} />
      </div>
      {kind && <input type="hidden" name="kind" value={kind} />}
      {career && <input type="hidden" name="career" value={career} />}
      {organizationId && <input type="hidden" name="organizationId" value={organizationId} />}
      {(mode || collaborationMode) && <input type="hidden" name="mode" value={mode ?? collaborationMode} />}
      <button className="button button-primary" type="submit">Rechercher <ArrowRight size={17} aria-hidden="true" /></button>
      {textSource !== undefined && (
        <div className="career-filters">
          <label>Source
            <select name="source" defaultValue={textSource}>
              <option value="">Toutes</option>
              {textSource && !textSources.some(([value]) => value === textSource) && <option value={textSource}>{textSource}</option>}
              {textSources.map(([value, name]) => <option value={value} key={value}>{name}</option>)}
            </select>
          </label>
        </div>
      )}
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
