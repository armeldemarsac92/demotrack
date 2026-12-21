import Link from "next/link";
import { notFound } from "next/navigation";
import { Download, Search } from "lucide-react";
import { CanonicalTimeline } from "@/components/canonical-functions";
import { CursorPagination, Empty, EntityRows, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { SearchForm } from "@/components/search-form";
import {
  entityPath, getApi, readCareerFilters, readPage, readParam, readSearch,
  type Career, type Entity, type Kind, type Paged, type Query, withQuery,
} from "@/lib/api";
import { lobbyingClientStatus } from "@/lib/canonical-lobbying";
import { invalidSelection, readCanonicalSearch, readSearchOrganization, type OrganizationSearchMode } from "@/lib/canonical-search";
import { canonicalEvidence } from "@/lib/source-evidence";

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

const transitionDescription = "Chaque résultat comporte une fonction dont la fin connue précède le début connu de la suivante, dans un autre secteur.";

const careerDescriptions: Record<Career, string> = {
  mixed: "Chaque résultat réunit une fonction publique et une fonction privée, attribuées à une même fiche source ou à une identité consolidée.",
  "private-to-public": transitionDescription,
  "public-to-private": transitionDescription,
  institutional: "La recherche retient les personnes qui ont au moins deux fonctions institutionnelles distinctes documentées par des sources officielles. Chaque fonction affichée répond aux filtres choisis.",
  "cabinet-to-lobbying": "La fin d’une fonction en cabinet précède soit un début attesté dans la représentation d’intérêts, soit une fonction ultérieure corroborée par le répertoire HATVP. La date de début peut rester inconnue.",
  "collaboration-to-lobbying": "Chaque résultat documente une fin de collaboration parlementaire avant un début connu de représentation d’intérêts.",
};

const path = "/recherche";

export default async function SearchPage({ searchParams }: { searchParams: Promise<Query> }) {
  const query = await searchParams;
  const { q, kind: selectedKind, career } = readSearch(query);
  const selectedMode = readParam(query, "mode");
  const mode: OrganizationSearchMode | undefined = !career &&
    (selectedMode === "lobbying-topic" || selectedMode === "lobbying-client" || selectedMode === "public-contracts")
      ? selectedMode : undefined;
  const clientSearch = mode === "lobbying-client";
  const contractSearch = mode === "public-contracts";
  const kind = career ? "person" : mode ? "organization" : selectedKind;
  const organizationId = query.organizationId === undefined ? undefined : readParam(query, "organizationId");
  const after = query.after === undefined ? undefined : readParam(query, "after");
  if (invalidSelection(after ?? null, organizationId ?? null, career)) notFound();
  const page = !mode && !after && readParam(query, "page") ? readPage(query) : undefined;

  const careerFilters = career ? readCareerFilters(query) : undefined;
  const { fromYear, toYear } = careerFilters ?? {};
  const invalidYear = career && (Array.isArray(query.fromYear) || Array.isArray(query.toYear) ||
    [fromYear, toYear].some((year) => year !== undefined && !/^[1-9][0-9]{3}$/.test(year)));
  const reversedPeriod = fromYear !== undefined && toYear !== undefined && Number(fromYear) > Number(toYear);
  const source = career || mode ? undefined : readParam(query, "source") || undefined;
  const invalidSource = source && !/^[a-z0-9_-]{1,80}$/i.test(source);
  const searchError = q && !/[\p{L}\p{Nd}]/u.test(q) ? (mode ? "Saisissez un mot à rechercher." : "Saisissez un nom ou un mot à rechercher.")
    : invalidSource ? "Choisissez une source dans la liste."
    : invalidYear ? "Indiquez des années entre 1000 et 9999."
    : reversedPeriod ? "L’année de fin doit être égale ou postérieure à l’année de début." : null;
  const names = { q, kind, source, mode };
  const search = { ...names, career, organizationId, ...careerFilters };
  const shouldSearch = !searchError && Boolean(q || career || source || mode);
  const declaredIdentifier = !mode && !career && !after && kind !== "person" &&
    (source === "decp" || (!source && /^\d{1,14}$/.test(q)));
  const organization = organizationId ? await readSearchOrganization(organizationId).catch(() => undefined) : null;
  if (organizationId && organization === null) notFound();
  const canonical = shouldSearch && organization !== undefined && !declaredIdentifier
    ? await readCanonicalSearch(search, after, page).catch(() => undefined) : null;
  const legacy = shouldSearch && canonical === null && !career && !mode && (!source || declaredIdentifier) && !after
    ? await getApi<Paged<Entity>>(withQuery("/api/search", {
      ...search, page: page ?? 1, pageSize: 24,
    })).catch(() => null) : null;
  const result = canonical ?? legacy;
  const numbered = legacy ?? (canonical && page !== undefined ? { page, hasMore: canonical.next !== null } : null);
  return (
    <div className="frame standard-page">
      <header className="page-heading">
        <div className="overline"><Search size={18} aria-hidden="true" /> Recherche</div>
        <h1>{career ? "Trouver un parcours professionnel" : contractSearch ? "Marchés publics" : clientSearch ? "Clients déclarés" : mode ? "Sujets de représentation d’intérêts" : "Trouver une fiche"}</h1>
        {organization
          ? <p>Organisation étudiée · <Link className="text-link" href={entityPath(organization)}>{organization.name}</Link></p>
          : contractSearch ? <p>Recherchez un acheteur ou un titulaire par nom, SIREN ou SIRET.</p>
          : clientSearch ? <p>Recherchez les organisations qui ont déclaré ce client à la HATVP.</p>
          : mode ? <p>Retrouvez les organisations qui ont déclaré une activité sur un sujet ou dans un domaine.</p>
          : !career && <p>Recherchez une personne ou une organisation par nom, sigle, SIREN ou SIRET.</p>}
      </header>
      <SearchForm key={JSON.stringify(search)} {...search} careerFilters={careerFilters}
        textSource={career || mode ? undefined : (invalidSource ? "" : source ?? "")} />
      <p className="directory-shortcut"><Link className="text-link" href="/recherche/collaborations">
        Rechercher une collaboration parlementaire
      </Link></p>
      <p className="directory-shortcut"><Link className="text-link" href="/recherche/employeurs-communs">
        Employeurs communs
      </Link></p>
      {searchError && <p className="note" role="alert">{searchError}</p>}
      <nav className="filters" aria-label="Type de recherche">
        <Link className="filter" href={withQuery(path, career || mode ? { q } : names)} aria-current={!career && !mode ? "page" : undefined}>Noms</Link>
        <Link className="filter" href={withQuery(path, { q, mode: "lobbying-topic" })}
          aria-current={mode === "lobbying-topic" ? "page" : undefined}>Sujets de lobbying</Link>
        <Link className="filter" href={withQuery(path, { q, mode: "lobbying-client" })}
          aria-current={clientSearch ? "page" : undefined}>Clients déclarés</Link>
        <Link className="filter" href={withQuery(path, { q, mode: "public-contracts" })}
          aria-current={contractSearch ? "page" : undefined}>Marchés publics</Link>
      </nav>
      <nav className="filters" aria-label="Parcours professionnels">
        {careers.map(({ label, value }) => (
          <Link className="filter" key={value} href={withQuery(path, { q, career: value, organizationId, ...careerFilters })}
            aria-current={career === value ? "page" : undefined}>{label}</Link>
        ))}
      </nav>
      {career && <p className="note">{careerDescriptions[career]}
        {career !== "institutional" && " Au moins une fonction répond à l’ensemble des critères choisis."}
      </p>}
      {result ? (
        <section className="search-results">
          <div className="section-lead">
            <h2>{q ? <>Résultats pour «&nbsp;{q}&nbsp;»</> : career ? "Parcours documentés" : mode ? "Organisations trouvées" : "Fiches trouvées"}</h2>
            {legacy && <div className="actions">
              <a className="button button-outline" href={withQuery("/api/search/export", { ...search, format: "csv" })}>
                <Download size={17} aria-hidden="true" /> Exporter en CSV
              </a>
              <a className="button button-outline" href={withQuery("/api/search/export", { ...search, format: "json" })}>
                <Download size={17} aria-hidden="true" /> Exporter en JSON
              </a>
            </div>}
          </div>
          {!career && !mode && <nav className="filters" aria-label="Filtrer par type de fiche">
            {filters.map((filter) => (
              <Link key={filter.title} className="filter" href={withQuery(path, { ...names, kind: filter.kind })} aria-current={kind === filter.kind ? "page" : undefined}>
                {filter.title}
              </Link>
            ))}
          </nav>}
          {result.items.length === 0 ? <Empty>Aucun résultat sur cette page pour cette recherche.</Empty>
            : career && canonical ? <ul className="career-results">
              {canonical.items.map((person) => (
                <li key={person.id}>
                  <Link className="text-link" href={entityPath(person)}>{person.name}</Link>
                  {person.corroborated && <p className="note">Parcours corroboré par plusieurs pièces documentaires. {" "}
                    <Link className="text-link" href={`${entityPath(person)}#identite-professionnelle`} prefetch={false}>Voir les pièces du rapprochement</Link>
                  </p>}
                  <CanonicalTimeline positions={person.positions} entity={person} />
                </li>
              ))}
            </ul>
            : canonical ? <EntityRows entities={canonical.items} details={(entity) => mode
              ? entity.matchedFacts.map((fact) => (
                <div className="search-match" key={fact.evidenceId}>
                  <p>{clientSearch && "Mandant déclaré · "}<strong>{fact.label}</strong></p>
                  {clientSearch ? <>
                    <p>{lobbyingClientStatus(fact.formerClient)}</p>
                    {fact.clientIdentifier && <p>{fact.clientIdentifierType || "Identifiant déclaré"} · {fact.clientIdentifier}</p>}
                  </> : !!fact.domains?.length && <p>{fact.domains.join(" · ")}</p>}
                  {contractSearch && fact.contractKey && <p>
                    <Link className="text-link" href={withQuery(`${entityPath(entity)}/marches`, {
                      marche: fact.contractKey, version: fact.versionKey ?? undefined,
                    })} prefetch={false}>Ouvrir le marché</Link>
                  </p>}
                  <EvidenceList sources={[canonicalEvidence(fact)]}
                    label={contractSearch ? "Voir la preuve du marché" :
                      clientSearch ? "Voir la preuve du client déclaré" : "Voir la preuve de l’activité déclarée"} />
                </div>
              ))
              : entity.matchedFacts.length > 0 && <EvidenceList sources={entity.matchedFacts.map(canonicalEvidence)} />
            } /> : <EntityRows entities={legacy?.items ?? []} />}
          {numbered ? <Pagination result={numbered} path={path} query={search} />
            : canonical && <CursorPagination path={path} query={search} after={after} next={canonical.next} />}
        </section>
      ) : shouldSearch ? <p className="note" role="alert">
        La recherche {source ? "par source " : ""}est indisponible.{" "}
        <a className="text-link" href={withQuery(path, { ...search, after, page })}>Réessayer</a>
        {after && <> <Link className="text-link" href={withQuery(path, search)}>Revenir aux premiers résultats</Link></>}
      </p> : <p className="directory-shortcut">Vous pouvez aussi <Link className="text-link" href="/annuaire">parcourir l’annuaire</Link>.</p>}
    </div>
  );
}
