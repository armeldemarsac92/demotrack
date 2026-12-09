import Link from "next/link";
import { notFound } from "next/navigation";
import { ArrowLeft, ArrowRight, Download, Search } from "lucide-react";
import { Empty, EntityRows } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { Timeline } from "@/components/profile";
import { SearchForm } from "@/components/search-form";
import {
  INSTITUTIONAL_SEARCH_TIMEOUT_MS, entityPath, getApi, isOrganizationSearchIdentity, readParam, withQuery,
  type Career, type Entity, type Kind, type Query,
} from "@/lib/api";
import { canonicalEvidence, canonicalPosition, isCanonicalEntityId } from "@/lib/canonical-graph";
import { readCanonicalSearch, searchPeriodError, type CanonicalSearchResult, type OrganizationSearchMode } from "@/lib/canonical-search";

export const metadata = { title: "Recherche" };

const filters: { title: string; kind?: Kind }[] = [
  { title: "Tous les résultats" },
  { title: "Organisations", kind: "organization" },
  { title: "Personnes", kind: "person" },
];

const careers: { label: string; value: Career }[] = [
  { label: "Public et privé", value: "mixed" },
  { label: "Du privé vers le public", value: "private-to-public" },
  { label: "Du public vers le privé", value: "public-to-private" },
  { label: "Plusieurs fonctions institutionnelles", value: "institutional" },
  { label: "D’un cabinet au lobbying", value: "cabinet-to-lobbying" },
  { label: "D’une collaboration parlementaire au lobbying", value: "collaboration-to-lobbying" },
];

const organizationModes: { label: string; value: OrganizationSearchMode }[] = [
  { label: "Sujets de lobbying", value: "lobbying-topic" },
  { label: "Clients du lobbying", value: "lobbying-client" },
  { label: "Marchés publics", value: "public-contracts" },
];

const transitionDescription = "Chaque résultat comporte une fonction dont la fin connue précède le début connu de la suivante, dans un autre secteur.";

const careerDescriptions: Record<Career, string> = {
  mixed: "Chaque résultat réunit une fonction publique et une fonction privée, attribuées à une même fiche source ou à une identité consolidée.",
  "private-to-public": transitionDescription,
  "public-to-private": transitionDescription,
  institutional: "La recherche retient les personnes qui ont au moins deux fonctions institutionnelles distinctes documentées par des sources officielles. Chaque fonction affichée répond aux filtres choisis.",
  "cabinet-to-lobbying": "La fin d’une fonction en cabinet précède soit un début attesté dans la représentation d’intérêts, soit une fonction ultérieure corroborée par le registre HATVP. La date de début peut rester inconnue.",
  "collaboration-to-lobbying": "La fin connue d’une collaboration parlementaire précède le début connu d’une activité de représentation d’intérêts.",
};

const modeDescriptions: Record<OrganizationSearchMode, string> = {
  "lobbying-topic": "Recherchez les organisations qui ont déclaré une action de lobbying sur un sujet ou dans un domaine.",
  "lobbying-client": "Retrouvez les organisations qui ont déclaré le nom recherché parmi leurs clients.",
  "public-contracts": "Recherchez une organisation par nom, SIREN ou SIRET pour voir si elle figure comme acheteur ou titulaire d’un marché public.",
};

export default async function SearchPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const search = readCanonicalSearch(query);
  const { q, kind, career, mode, organizationId, source } = search;
  if (query.organizationId !== undefined && (!career || !organizationId || !isOrganizationSearchIdentity(organizationId))) notFound();

  const after = readParam(query, "after") || undefined;
  if (after && !isCanonicalEntityId(after)) notFound();
  const searchError = q && !/[\p{L}\p{N}]/u.test(q) ? "Saisissez un nom ou un mot à rechercher." : searchPeriodError(search);
  const shouldSearch = !searchError && Boolean(q || career || mode || source);
  const [organization, result] = await Promise.all([
    organizationId ? getApi<Entity>(withQuery("/api/canonical/search/organization", { identity: organizationId })) : null,
    shouldSearch ? getApi<CanonicalSearchResult>(withQuery("/api/canonical/search", {
      ...search, after, limit: 24,
    }), career === "institutional" ? INSTITUTIONAL_SEARCH_TIMEOUT_MS : undefined) : null,
  ]);
  if (organizationId && (!organization || (shouldSearch && !result))) notFound();
  if (shouldSearch && !result) throw new Error("Recherche indisponible");
  const discoveryMode = organizationModes.find(({ value }) => value === mode);

  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><Search size={18} aria-hidden="true" /> Recherche</div>
        <h1>{career ? "Trouver un parcours professionnel" : discoveryMode?.label ?? "Trouver une fiche"}</h1>
        {organization
          ? <p>Organisation étudiée · <Link className="text-link" href={entityPath(organization)}>{organization.name}</Link></p>
          : mode ? <p>{modeDescriptions[mode]}</p>
          : !career && <p>Recherchez une personne ou une organisation par son nom.</p>}
      </header>
      <SearchForm key={JSON.stringify(search)} {...search} careerFilters={career ? search : undefined}
        textSource={!career && !mode ? { value: source } : undefined} />
      <p className="directory-shortcut"><Link className="text-link" href="/recherche/collaborations">
        Rechercher une collaboration parlementaire
      </Link></p>
      <p className="directory-shortcut"><Link className="text-link" href="/recherche/employeurs-communs">
        Employeurs communs
      </Link></p>
      {searchError && <p className="note" role="alert">{searchError}</p>}
      <nav className="filters" aria-label="Recherches par organisation">
        <Link className="filter" href={withQuery("/recherche", career || mode ? { q } : search)}
          aria-current={!mode && !career ? "page" : undefined}>Noms</Link>
        {organizationModes.map(({ label, value }) => (
          <Link className="filter" key={value} href={withQuery("/recherche", { q, mode: value })}
            aria-current={mode === value ? "page" : undefined}>{label}</Link>
        ))}
      </nav>
      <nav className="filters" aria-label="Parcours professionnels">
        {careers.map(({ label, value }) => (
          <Link className="filter" key={value} href={withQuery("/recherche", { ...(career ? search : { q }), career: value })}
            aria-current={career === value ? "page" : undefined}>{label}</Link>
        ))}
      </nav>
      {career && <p className="note">{careerDescriptions[career]}</p>}
      {result ? (
        <section className="search-results">
          <div className="section-lead">
            <h2>{q ? <>Résultats pour «&nbsp;{q}&nbsp;»</> : career ? "Parcours documentés" : mode ? "Organisations trouvées" : "Fiches trouvées"}</h2>
            <div className="actions">
              <a className="button button-outline" href={withQuery("/api/search/export", { ...search, after, format: "csv" })}>
                <Download size={17} aria-hidden="true" /> Exporter en CSV
              </a>
              <a className="button button-outline" href={withQuery("/api/search/export", { ...search, after, format: "json" })}>
                <Download size={17} aria-hidden="true" /> Exporter en JSON
              </a>
            </div>
          </div>
          {!career && !mode && <nav className="filters" aria-label="Filtrer par type de fiche">
            {filters.map((filter) => (
              <Link key={filter.title} className="filter" href={withQuery("/recherche", { ...search, kind: filter.kind })} aria-current={kind === filter.kind ? "page" : undefined}>
                {filter.title}
              </Link>
            ))}
          </nav>}
          {result.items.length === 0 ? <Empty>Aucun résultat sur cette page pour cette recherche.</Empty>
            : career || mode ? <ul className="career-results">
              {result.items.map((entity) => (
                <li key={entity.id}>
                  <Link className="text-link" href={entityPath(entity)}>{entity.name}</Link>
                  {career && <Timeline positions={entity.positions?.map((position) => canonicalPosition(position, "observation")) ?? []}
                    entity={entity} />}
                  {mode && entity.matchedFacts?.map((fact, index) => (
                    <div key={`${fact.observationKey}:${index}`}>
                      {!!fact.domains?.length && <p>{fact.domains.join(" · ")}</p>}
                      {fact.formerClient && <p>Ancien client déclaré</p>}
                      <EvidenceList sources={[canonicalEvidence(fact)]} label={fact.label} />
                    </div>
                  ))}
                </li>
              ))}
            </ul>
            : <EntityRows entities={result.items} />}
          {(after || result.next) && <nav className="pagination" aria-label="Pagination">
            {after ? <Link className="button button-outline" href={withQuery("/recherche", search)}>
              <ArrowLeft size={17} aria-hidden="true" /> Premiers résultats
            </Link> : <span />}
            <span />
            {result.next ? <Link className="button button-outline" href={withQuery("/recherche", { ...search, after: result.next })}>
              Suivante <ArrowRight size={17} aria-hidden="true" />
            </Link> : <span />}
          </nav>}
        </section>
      ) : <p className="directory-shortcut">Vous pouvez aussi <Link className="text-link" href="/annuaire">parcourir l’annuaire</Link>.</p>}
    </div>
  );
}
