import Link from "next/link";
import { notFound } from "next/navigation";
import { Download, Search } from "lucide-react";
import { Empty, EntityRows, Pagination } from "@/components/directory";
import { Timeline } from "@/components/profile";
import { SearchForm } from "@/components/search-form";
import {
  INSTITUTIONAL_SEARCH_TIMEOUT_MS, entityPath, getApi, isEntityId, readApi, readCareerFilters, readPage, readParam, readSearch,
  type Career, type Entity, type Kind, type Paged, type Position, type Query, withQuery,
} from "@/lib/api";

export const metadata = { title: "Recherche" };

type SearchMatch = Entity & { positions?: Position[] };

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
];

const transitionDescription = "Chaque résultat comporte une fonction dont la fin connue précède le début connu de la suivante, dans un autre secteur.";

const careerDescriptions: Record<Career, string> = {
  mixed: "Chaque résultat réunit une fonction publique et une fonction privée, attribuées à une même fiche source ou à une identité consolidée.",
  "private-to-public": transitionDescription,
  "public-to-private": transitionDescription,
  institutional: "La recherche retient les personnes qui ont au moins deux fonctions institutionnelles distinctes documentées par des sources officielles. Chaque fonction affichée répond aux filtres choisis.",
};

export default async function SearchPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const { q, kind, career } = readSearch(query);
  const organizationId = readParam(query, "organizationId") || undefined;
  if (query.organizationId !== undefined && (!career || !organizationId || !isEntityId(organizationId))) notFound();

  const careerFilters = career ? readCareerFilters(query) : undefined;
  const { fromYear, toYear } = careerFilters ?? {};
  const invalidYear = [fromYear, toYear].some((year) => year !== undefined && !/^[1-9][0-9]{3}$/.test(year));
  const reversedPeriod = fromYear !== undefined && toYear !== undefined && Number(fromYear) > Number(toYear);
  const periodError = invalidYear ? "Indiquez des années entre 1000 et 9999."
    : reversedPeriod ? "L’année de fin doit être égale ou postérieure à l’année de début." : null;
  const search = { q, kind, career, organizationId, ...careerFilters };
  const [organization, result] = await Promise.all([
    organizationId ? getApi<Entity>(`/api/organizations/${encodeURIComponent(organizationId)}`) : null,
    !periodError && (q || career) ? readApi<Paged<SearchMatch>>(withQuery("/api/search", {
      ...search, kind: career ? "person" : kind, page: readPage(query), pageSize: 24,
    }), career === "institutional" ? INSTITUTIONAL_SEARCH_TIMEOUT_MS : undefined) : null,
  ]);
  if (organizationId && !organization) notFound();
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><Search size={18} aria-hidden="true" /> Recherche</div>
        <h1>{career ? "Trouver un parcours professionnel" : "Trouver une fiche"}</h1>
        {organization
          ? <p>Organisation étudiée · <Link className="text-link" href={entityPath(organization)}>{organization.name}</Link></p>
          : !career && <p>Recherchez une personne ou une organisation par nom ou par sigle.</p>}
      </header>
      <SearchForm key={JSON.stringify(search)} {...search} careerFilters={careerFilters} />
      <p className="directory-shortcut"><Link className="text-link" href="/recherche/collaborations">
        Rechercher une collaboration parlementaire
      </Link></p>
      <p className="directory-shortcut"><Link className="text-link" href="/recherche/employeurs-communs">
        Employeurs communs
      </Link></p>
      {periodError && <p className="note" role="alert">{periodError}</p>}
      <nav className="filters" aria-label="Parcours professionnels">
        <Link className="filter" href={withQuery("/recherche", { q, kind })} aria-current={!career ? "page" : undefined}>Tous les parcours</Link>
        {careers.map(({ label, value }) => (
          <Link className="filter" key={value} href={withQuery("/recherche", { q, career: value, organizationId, ...careerFilters })}
            aria-current={career === value ? "page" : undefined}>{label}</Link>
        ))}
      </nav>
      {career && <p className="note">{careerDescriptions[career]}</p>}
      {result ? (
        <section className="search-results">
          <div className="section-lead">
            <h2>{q ? <>Résultats pour «&nbsp;{q}&nbsp;»</> : "Parcours documentés"}</h2>
            <div className="actions">
              <a className="button button-outline" href={withQuery("/api/search/export", { ...search, format: "csv" })}>
                <Download size={17} aria-hidden="true" /> Exporter en CSV
              </a>
              <a className="button button-outline" href={withQuery("/api/search/export", { ...search, format: "json" })}>
                <Download size={17} aria-hidden="true" /> Exporter en JSON
              </a>
            </div>
          </div>
          {!career && <nav className="filters" aria-label="Filtrer par type de fiche">
            {filters.map((filter) => (
              <Link key={filter.title} className="filter" href={withQuery("/recherche", { q, kind: filter.kind })} aria-current={kind === filter.kind ? "page" : undefined}>
                {filter.title}
              </Link>
            ))}
          </nav>}
          {result.items.length === 0 ? <Empty>Aucun résultat sur cette page pour cette recherche.</Empty>
            : career ? <ul className="career-results">
              {result.items.map((person) => (
                <li key={person.id}>
                  <Link className="text-link" href={entityPath(person)}>{person.name}</Link>
                  <Timeline positions={person.positions ?? []} entity={person} />
                </li>
              ))}
            </ul>
            : <EntityRows entities={result.items} />}
          <Pagination result={result} path="/recherche" query={search} />
        </section>
      ) : <p className="directory-shortcut">Vous pouvez aussi <Link className="text-link" href="/annuaire">parcourir l’annuaire</Link>.</p>}
    </div>
  );
}
