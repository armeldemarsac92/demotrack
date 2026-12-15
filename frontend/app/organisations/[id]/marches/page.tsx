import Link from "next/link";
import { notFound } from "next/navigation";
import type { ReactNode } from "react";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import {
  type CanonicalEntity, type Contract, type ContractChange, type Organization, type Paged, type ProcurementParty, type Query,
  entityPath, getApi, isCanonicalEntityId, isEntityId, readEntitySegment, readPage, withQuery,
} from "@/lib/api";
import { readLegalUnitProfile } from "@/lib/canonical-legal-units";
import {
  type CanonicalContract, type CanonicalProcurementParty, type ProcurementSelection, type ProcurementTerms,
  procurementEvidence, readContractVersion, readContractVersions, readOrganizationContracts, readOrganizationMarket,
  readProcurementSelection,
} from "@/lib/canonical-procurement";
import { formatDate, formatNumber } from "@/lib/format";
import { legacyProfileEndpoint, readProfileEntity } from "@/lib/profile-reads";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

function ContractsLayout({ name, profilePath, children }: { name: string; profilePath: string; children: ReactNode }) {
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profilePath} prefetch={false}>{name}</Link>
      <header className="page-heading">
        <h1>Marchés publics</h1>
        <p>Les versions reprennent les données publiées par les acheteurs, y compris les modifications disponibles.</p>
      </header>
      {children}
    </div>
  );
}

const roleLabels = { buyer: "Acheteur", holder: "Titulaire" };

function PublishedTerms({ terms }: { terms: ProcurementTerms | ContractChange }) {
  const amount = typeof terms.amount === "number" ? formatNumber(terms.amount) : terms.amount?.replace(".", ",");
  return (
    <>
      <dl className="metadata">
        <div><dt>Notification</dt><dd>{formatDate(terms.notificationDate)}</dd></div>
        <div><dt>Publication</dt><dd>{formatDate(terms.publicationDate)}</dd></div>
        {amount && <div><dt>Montant publié</dt><dd>{amount} €</dd></div>}
        {terms.durationMonths != null && <div><dt>Durée publiée</dt><dd>{terms.durationMonths} mois</dd></div>}
      </dl>
      {terms.dateConflict && <p className="note">Les dates publiées présentent une incohérence.</p>}
    </>
  );
}

function MarketInformation({ contract }: { contract: CanonicalContract | Contract }) {
  const nature = "nature" in contract ? contract.nature : null;
  return (
    <>
      <p>Marché {contract.marketId} · Acheteur {"buyer" in contract
        ? <LegacyParty party={contract.buyer} />
        : <>SIRET {contract.buyerSiret}{!contract.buyerIdentifierValid && " (identifiant invalide)"}</>}</p>
      {(nature || contract.cpv || contract.procedure) && <dl className="metadata">
        {nature && <div><dt>Nature</dt><dd>{nature}</dd></div>}
        {contract.cpv && <div><dt>Code CPV</dt><dd>{contract.cpv}</dd></div>}
        {contract.procedure && <div><dt>Procédure</dt><dd>{contract.procedure}</dd></div>}
      </dl>}
      <PublishedTerms terms={contract} />
    </>
  );
}

type ProcurementQuery = Record<string, string | undefined>;

function ProcurementPages({ path, query, cursor, next, label }: {
  path: string;
  query: ProcurementQuery;
  cursor: string;
  next: string | number | null;
  label: string;
}) {
  if (!query[cursor] && next == null) return null;
  const anchor = cursor === "after" ? "" : `#${cursor}`;
  return (
    <nav className="filters" aria-label={label}>
      {query[cursor] && <Link className="filter" href={withQuery(path, { ...query, [cursor]: undefined }) + anchor} prefetch={false}>Première page</Link>}
      {next != null && <Link className="filter" href={withQuery(path, { ...query, [cursor]: next }) + anchor} prefetch={false}>Page suivante</Link>}
    </nav>
  );
}

function partyAnchor(party: CanonicalProcurementParty) {
  return `partie-${party.evidenceId}-${party.ordinal}`;
}

async function PublishedParty({ party, modificationNumber }: { party: CanonicalProcurementParty; modificationNumber?: number }) {
  const declared = party.identifierType !== "SIRET" && party.identifierType !== "SIREN";
  const registration = party.identifierValid && party.siren ? await readLegalUnitProfile(party.siren).catch(() => null) : null;
  const legalUnit = registration?.legalUnit;
  const modificationLabel = modificationNumber != null ? ` · Modification ${modificationNumber}`
    : party.modificationKey ? " dans une modification" : "";
  return (
    <li id={partyAnchor(party)}>
      <h3>{roleLabels[party.role]}{modificationLabel}</h3>
      <p>{party.identifierType} {(declared || party.identifierValid) && isEntityId(party.identifierKey) ? (
        <Link className="text-link" href={entityPath({ id: party.identifierKey, kind: "organization" })} prefetch={false}>{party.identifier}</Link>
      ) : party.identifier}{declared ? " (identifiant déclaré)" : !party.identifierValid && " (identifiant invalide)"}</p>
      {legalUnit && <p>Unité légale · <Link className="text-link" href={entityPath({ id: legalUnit.entityId, kind: "organization" })} prefetch={false}>
        {legalUnit.name}
      </Link></p>}
      <EvidenceList sources={[procurementEvidence(party)]} />
    </li>
  );
}

async function MarketVersion({ path, query, market, version }: {
  path: string;
  query: ProcurementQuery;
  market: string;
  version: string;
}) {
  const [publication, parties, modifications] = await readContractVersion(market, version, {
    evidenceAfter: query.preuves, partyAfter: query.parties, modificationAfter: query.modifications,
  });
  if (!publication || !parties || !modifications) notFound();
  const { contract, evidence } = publication;
  const modificationNumbers = new Map(modifications.items.map((row) => [`${row.evidenceId}:${row.modificationKey}`, row.number]));
  return (
    <>
      <h2>{contract.subject || "Objet non publié"}</h2>
      <MarketInformation contract={contract} />
      <section id="preuves">
        <h2>Documents de cette version</h2>
        {evidence.items.length > 0
          ? <EvidenceList sources={evidence.items.map((row) => procurementEvidence(row, row.publicationDate))} />
          : <Empty>Aucun document sur cette page.</Empty>}
        <ProcurementPages path={path} query={query} cursor="preuves" next={evidence.next} label="Pages des documents" />
      </section>
      <section id="parties">
        <h2>Parties publiées</h2>
        {parties.items.length > 0 ? <ul className="timeline">
          {parties.items.map((row) => <PublishedParty key={`${row.evidenceId}:${row.ordinal}`} party={row}
            modificationNumber={modificationNumbers.get(`${row.evidenceId}:${row.modificationKey}`)} />)}
        </ul> : <Empty>Aucune partie publiée sur cette page.</Empty>}
        <ProcurementPages path={path} query={query} cursor="parties" next={parties.next} label="Pages des parties publiées" />
      </section>
      <section id="modifications">
        <h2>Modifications publiées</h2>
        {modifications.items.length > 0 ? <ol className="timeline">
          {modifications.items.map((row) => {
            const party = parties.items.find((item) => item.evidenceId === row.evidenceId && item.modificationKey === row.modificationKey);
            const previousEvidence = Number.isSafeInteger(row.evidenceId) && row.evidenceId > 1
              ? `${row.evidenceId - 1}:2147483647` : undefined;
            return (
              <li key={`${row.evidenceId}:${row.ordinal}`}>
                <h3>Modification {row.number}</h3>
                <PublishedTerms terms={row} />
                <p>{party
                  ? <a className="text-link" href={`#${partyAnchor(party)}`}>Voir les parties de cette modification</a>
                  : <Link className="text-link" href={`${withQuery(path, { ...query, parties: previousEvidence })}#parties`} prefetch={false}>
                    Voir les parties à partir de cette publication
                  </Link>}
                </p>
                <EvidenceList sources={[procurementEvidence(row, row.publicationDate)]} />
              </li>
            );
          })}
        </ol> : <Empty>{query.modifications ? "Aucune modification sur cette page." : "Aucune modification publiée pour cette version."}</Empty>}
        <ProcurementPages path={path} query={query} cursor="modifications" next={modifications.next} label="Pages des modifications" />
      </section>
    </>
  );
}

async function MarketVersions({ path, query, market }: { path: string; query: ProcurementQuery; market: string }) {
  const versions = await readContractVersions(market, query.versions);
  if (!versions) notFound();
  return (
    <>
      <h2 id="versions">Versions publiées</h2>
      {versions.items.length > 0 ? <ol className="timeline">
        {versions.items.map((row) => (
          <li key={row.versionKey}>
            <h3>{row.subject || "Objet non publié"}</h3>
            <MarketInformation contract={row} />
            <Link className="text-link" href={withQuery(path, { ...query, version: row.versionKey })} prefetch={false}>Voir les parties et les modifications de cette version</Link>
            <EvidenceList sources={[procurementEvidence(row, row.publicationDate)]} />
          </li>
        ))}
      </ol> : <Empty>Aucune version sur cette page.</Empty>}
      <ProcurementPages path={path} query={query} cursor="versions" next={versions.next} label="Pages des versions" />
    </>
  );
}

async function CanonicalContracts({ organization, selection }: { organization: CanonicalEntity; selection: ProcurementSelection }) {
  const { role, after, marche: market, version, versions, preuves, parties, modifications } = selection;
  const profilePath = entityPath(organization);
  const path = `${profilePath}/marches`;
  const listingQuery = { role, after };

  if (market) {
    if (!await readOrganizationMarket(organization.id, market, role)) notFound();
    const versionsQuery = { ...listingQuery, marche: market, versions };
    return (
      <ContractsLayout name={organization.name} profilePath={profilePath}>
        <nav className="filters" aria-label="Navigation dans les marchés">
          <Link className="filter" href={withQuery(path, listingQuery)} prefetch={false}>Retour aux marchés de l’organisation</Link>
          {version && <Link className="filter" href={withQuery(path, versionsQuery)} prefetch={false}>Retour aux versions du marché</Link>}
        </nav>
        {version ? <MarketVersion path={path} market={market} version={version}
          query={{ ...versionsQuery, version, preuves, parties, modifications }} />
          : <MarketVersions path={path} query={versionsQuery} market={market} />}
      </ContractsLayout>
    );
  }

  const contracts = await readOrganizationContracts(organization.id, role, after);
  if (!contracts) notFound();
  const emptyLabel = after ? "Aucun marché sur cette page."
    : role ? `Aucun marché publié pour cette organisation comme ${roleLabels[role].toLowerCase()}.`
      : "Aucun marché public publié n’est associé à cette organisation.";
  return (
    <ContractsLayout name={organization.name} profilePath={profilePath}>
      <nav className="filters" aria-label="Rôle de l’organisation dans le marché">
        <Link className="filter" href={path} aria-current={!role ? "page" : undefined} prefetch={false}>Tous les rôles</Link>
        <Link className="filter" href={withQuery(path, { role: "buyer" })} aria-current={role === "buyer" ? "page" : undefined} prefetch={false}>Acheteur</Link>
        <Link className="filter" href={withQuery(path, { role: "holder" })} aria-current={role === "holder" ? "page" : undefined} prefetch={false}>Titulaire</Link>
      </nav>
      {contracts.match && <p>Identifiant de rapprochement · {contracts.match.identifierType} {contracts.match.identifier}</p>}
      {!contracts.items.length ? <Empty>{emptyLabel}</Empty> : (
        <ol className="timeline">
          {contracts.items.map((contract) => (
            <li key={contract.contractKey}>
              <h2>{contract.subject || "Objet non publié"}</h2>
              {contract.matchedRole && <p>Rôle de l’organisation · {roleLabels[contract.matchedRole]}</p>}
              <MarketInformation contract={contract} />
              <Link className="text-link" href={withQuery(path, { ...listingQuery, marche: contract.contractKey })} prefetch={false}>Voir les versions et modifications</Link>
              <EvidenceList sources={[procurementEvidence(contract.matchedPartyLocator ? {
                ...contract, locator: contract.matchedPartyLocator, observationKey: contract.matchedPartyKey,
                sourceReference: contract.matchedPartySourceReference,
              } : contract, contract.publicationDate)]} />
            </li>
          ))}
        </ol>
      )}
      <ProcurementPages path={path} query={listingQuery} cursor="after" next={contracts.next} label="Pages des marchés" />
    </ContractsLayout>
  );
}

function LegacyParty({ party }: { party: ProcurementParty }) {
  const identifier = `${party.identifierType} ${party.identifier}`;
  return party.sources.length > 0 && isEntityId(party.id)
    ? <Link className="text-link" href={entityPath({ id: party.id, kind: "organization" })}>{identifier}</Link>
    : identifier;
}

function LegacyTerms({ version }: { version: ContractChange | Contract }) {
  return (
    <>
      {"buyer" in version ? <MarketInformation contract={version} /> : <PublishedTerms terms={version} />}
      {version.suppliers.length > 0 && <div>
        <h3>Titulaires publiés</h3>
        <ul>{version.suppliers.map((party) => <li key={party.id}><LegacyParty party={party} /></li>)}</ul>
      </div>}
      <EvidenceList sources={version.sources} />
    </>
  );
}

async function LegacyContracts({ id, organization, params }: { id: string; organization?: Organization; params: Query }) {
  const endpoint = legacyProfileEndpoint(id, "organization");
  const [profile, contracts] = await Promise.all([
    organization ?? getApi<Organization>(endpoint),
    getApi<Paged<Contract>>(withQuery(`${endpoint}/contracts`, { page: readPage(params), pageSize: 15 })),
  ]);
  if (!profile || !contracts) notFound();
  return (
    <ContractsLayout name={profile.name} profilePath={entityPath(profile)}>
      {contracts.items.length === 0 ? <Empty>Aucun marché publié sur cette page.</Empty> : (
        <ol className="timeline">
          {contracts.items.map((contract) => (
            <li key={contract.id}>
              <h2>{contract.object || "Objet non publié"}</h2>
              <LegacyTerms version={contract} />
              {contract.modifications.map((change) => (
                <details key={change.id} className="evidence">
                  <summary>Modification {change.number}</summary>
                  <div className="evidence-body"><LegacyTerms version={change} /></div>
                </details>
              ))}
            </li>
          ))}
        </ol>
      )}
      <Pagination result={contracts} path={`${entityPath(profile)}/marches`} query={{}} />
    </ContractsLayout>
  );
}

export const metadata = { title: "Marchés publics" };

export default async function ContractsPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const query = await searchParams;
  const selection = readProcurementSelection(query);
  if (!selection) notFound();
  if (!isCanonicalEntityId(id)) {
    if (selection.marche) notFound();
    return <LegacyContracts id={id} params={query} />;
  }

  const profile = await readProfileEntity(id, "organization");
  if (!profile || (selection.marche && !profile.canonical)) notFound();
  return profile.canonical
    ? <CanonicalContracts organization={profile.canonical} selection={selection} />
    : <LegacyContracts id={id} organization={profile.legacy} params={query} />;
}
