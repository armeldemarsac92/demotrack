import Link from "next/link";
import { notFound } from "next/navigation";
import type { ReactNode } from "react";
import { Empty } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, readParam, type Query, withQuery } from "@/lib/api";
import { isCanonicalEntityId, readCanonicalEntity } from "@/lib/canonical-graph";
import {
  type CanonicalContract, type CanonicalProcurementParty, type ProcurementTerms,
  procurementChildCursor, procurementEvidence, procurementEvidenceCursor, procurementKey,
  readContractVersion, readContractVersions, readOrganizationContracts, readProcurementLegalUnit,
} from "@/lib/canonical-procurement";
import { formatDate, formatNumber } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

function ContractsLayout({ name, profilePath, children }: { name: string; profilePath: string; children: ReactNode }) {
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={profilePath}>{name}</Link>
      <header className="page-heading">
        <h1>Marchés publics</h1>
        <p>Les versions reprennent les données publiées par les acheteurs, y compris les modifications disponibles.</p>
      </header>
      {children}
    </div>
  );
}

const roleLabels = { buyer: "Acheteur", holder: "Titulaire" };

function PublishedTerms({ terms }: { terms: ProcurementTerms }) {
  return (
    <>
      <dl className="metadata">
        <div><dt>Notification</dt><dd>{formatDate(terms.notificationDate)}</dd></div>
        <div><dt>Publication</dt><dd>{formatDate(terms.publicationDate)}</dd></div>
        {terms.amount != null && <div><dt>Montant publié</dt><dd>{formatNumber(terms.amount)} €</dd></div>}
        {terms.durationMonths != null && <div><dt>Durée publiée</dt><dd>{terms.durationMonths} mois</dd></div>}
      </dl>
      {terms.dateConflict && <p className="note">Les dates publiées présentent une incohérence.</p>}
    </>
  );
}

function MarketInformation({ contract }: { contract: CanonicalContract }) {
  return (
    <>
      <p>Marché {contract.marketId} · Acheteur SIRET {contract.buyerSiret}
        {!contract.buyerIdentifierValid && " (identifiant invalide)"}</p>
      {(contract.nature || contract.cpv || contract.procedure) && <dl className="metadata">
        {contract.nature && <div><dt>Nature</dt><dd>{contract.nature}</dd></div>}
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
  return (
    <nav className="filters" aria-label={label}>
      {query[cursor] && <Link className="filter" href={withQuery(path, { ...query, [cursor]: undefined })}>Première page</Link>}
      {next != null && <Link className="filter" href={withQuery(path, { ...query, [cursor]: next })}>Page suivante</Link>}
    </nav>
  );
}

async function PublishedParty({ party, modificationNumber }: { party: CanonicalProcurementParty; modificationNumber?: number }) {
  const legalUnit = party.identifierValid && party.siren ? await readProcurementLegalUnit(party.siren) : null;
  const modificationLabel = modificationNumber != null ? ` · Modification ${modificationNumber}`
    : party.modificationKey ? " dans une modification" : "";
  return (
    <li>
      <h3>{roleLabels[party.role]}{modificationLabel}</h3>
      <p>{party.identifierType} {party.identifier}{!party.identifierValid && " (identifiant invalide)"}</p>
      {legalUnit && <p>Unité légale · <Link className="text-link" href={entityPath({ id: legalUnit.entityId, kind: "organization" })}>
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
  const [evidence, parties, modifications] = await readContractVersion(market, version, {
    evidenceAfter: query.preuves, partyAfter: query.parties, modificationAfter: query.modifications,
  });
  if (!evidence || !parties || !modifications) notFound();
  const contract = evidence.items[0];
  const modificationNumbers = new Map(modifications.items.map((row) => [`${row.evidenceId}:${row.modificationKey}`, row.number]));
  return (
    <>
      {contract && <>
        <h2>{contract.subject || "Objet non publié"}</h2>
        <MarketInformation contract={contract} />
      </>}
      <section>
        <h2>Documents de cette version</h2>
        {evidence.items.length > 0
          ? <EvidenceList sources={evidence.items.map((row) => procurementEvidence(row, row.publicationDate))} />
          : <Empty>Aucun document sur cette page.</Empty>}
        <ProcurementPages path={path} query={query} cursor="preuves" next={evidence.next} label="Pages des documents" />
      </section>
      <section>
        <h2>Parties publiées</h2>
        {parties.items.length > 0 ? <ul className="timeline">
          {parties.items.map((row) => <PublishedParty key={`${row.evidenceId}:${row.ordinal}`} party={row}
            modificationNumber={modificationNumbers.get(`${row.evidenceId}:${row.modificationKey}`)} />)}
        </ul> : <Empty>Aucune partie publiée sur cette page.</Empty>}
        <ProcurementPages path={path} query={query} cursor="parties" next={parties.next} label="Pages des parties publiées" />
      </section>
      <section>
        <h2>Modifications publiées</h2>
        {modifications.items.length > 0 ? <ol className="timeline">
          {modifications.items.map((row) => (
            <li key={`${row.evidenceId}:${row.ordinal}`}>
              <h3>Modification {row.number}</h3>
              <PublishedTerms terms={row} />
              <EvidenceList sources={[procurementEvidence(row, row.publicationDate)]} />
            </li>
          ))}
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
      <h2>Versions publiées</h2>
      {versions.items.length > 0 ? <ol className="timeline">
        {versions.items.map((row) => (
          <li key={row.versionKey}>
            <h3>{row.subject || "Objet non publié"}</h3>
            <MarketInformation contract={row} />
            <Link className="text-link" href={withQuery(path, { ...query, version: row.versionKey })}>Voir les parties et les modifications de cette version</Link>
            <EvidenceList sources={[procurementEvidence(row, row.publicationDate)]} />
          </li>
        ))}
      </ol> : <Empty>Aucune version sur cette page.</Empty>}
      <ProcurementPages path={path} query={query} cursor="versions" next={versions.next} label="Pages des versions" />
    </>
  );
}

async function CanonicalContracts({ id, params }: { id: string; params: Query }) {
  const requestedRole = readParam(params, "role");
  const role = requestedRole === "buyer" || requestedRole === "holder" ? requestedRole : undefined;
  const after = procurementKey(readParam(params, "after"));
  const market = procurementKey(readParam(params, "marche"));
  const version = procurementKey(readParam(params, "version"));
  if ((market && !market.startsWith("decp:contract:")) || (version && !version.startsWith(`${market}:`))) notFound();

  const [organization, contracts] = await Promise.all([
    readCanonicalEntity(id), readOrganizationContracts(id, role, market ? undefined : after, market),
  ]);
  if (organization?.kind !== "organization" || !contracts || (market && !contracts.items.length)) notFound();
  const profilePath = entityPath(organization);
  const path = `${profilePath}/marches`;
  const listingQuery = { role, after };

  if (market) {
    const versionsQuery = { ...listingQuery, marche: market, versions: procurementKey(readParam(params, "versions")) };
    return (
      <ContractsLayout name={organization.name} profilePath={profilePath}>
        <nav className="filters" aria-label="Navigation dans les marchés">
          <Link className="filter" href={withQuery(path, listingQuery)}>Retour aux marchés de l’organisation</Link>
          {version && <Link className="filter" href={withQuery(path, versionsQuery)}>Retour aux versions du marché</Link>}
        </nav>
        {version ? <MarketVersion path={path} market={market} version={version} query={{
          ...versionsQuery, version,
          preuves: procurementEvidenceCursor(readParam(params, "preuves")),
          parties: procurementChildCursor(readParam(params, "parties")),
          modifications: procurementChildCursor(readParam(params, "modifications")),
        }} /> : <MarketVersions path={path} query={versionsQuery} market={market} />}
      </ContractsLayout>
    );
  }

  const emptyLabel = after ? "Aucun marché sur cette page."
    : role ? `Aucun marché publié pour cette organisation comme ${roleLabels[role].toLowerCase()}.`
      : "Aucun marché public publié n’est associé à cette organisation.";
  return (
    <ContractsLayout name={organization.name} profilePath={profilePath}>
      <nav className="filters" aria-label="Rôle de l’organisation dans le marché">
        <Link className="filter" href={path} aria-current={!role ? "page" : undefined}>Tous les rôles</Link>
        <Link className="filter" href={withQuery(path, { role: "buyer" })} aria-current={role === "buyer" ? "page" : undefined}>Acheteur</Link>
        <Link className="filter" href={withQuery(path, { role: "holder" })} aria-current={role === "holder" ? "page" : undefined}>Titulaire</Link>
      </nav>
      {contracts.match && <p>Identifiant de rapprochement · {contracts.match.identifierType} {contracts.match.identifier}</p>}
      {!contracts.items.length ? <Empty>{emptyLabel}</Empty> : (
        <ol className="timeline">
          {contracts.items.map((contract) => (
            <li key={contract.contractKey}>
              <h2>{contract.subject || "Objet non publié"}</h2>
              {contract.matchedRole && <p>Rôle de l’organisation · {roleLabels[contract.matchedRole]}</p>}
              <MarketInformation contract={contract} />
              <Link className="text-link" href={withQuery(path, { ...listingQuery, marche: contract.contractKey })}>Voir les versions et modifications</Link>
              <EvidenceList sources={[procurementEvidence(contract, contract.publicationDate,
                contract.matchedPartyLocator ? [contract.locator, contract.matchedPartyLocator] : undefined)]} />
            </li>
          ))}
        </ol>
      )}
      <ProcurementPages path={path} query={listingQuery} cursor="after" next={contracts.next} label="Pages des marchés" />
    </ContractsLayout>
  );
}

export const metadata = { title: "Marchés publics" };

export default async function ContractsPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  return <CanonicalContracts id={id} params={await searchParams} />;
}
