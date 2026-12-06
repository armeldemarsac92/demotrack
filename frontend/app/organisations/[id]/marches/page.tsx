import Link from "next/link";
import { notFound } from "next/navigation";
import { Empty, Pagination } from "@/components/directory";
import { EvidenceList } from "@/components/evidence";
import { entityPath, getApi, readEntitySegment, readPage, type Contract, type ContractChange, type Organization, type Paged, type ProcurementParty, type Query, withQuery } from "@/lib/api";
import { formatDate } from "@/lib/format";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

function Party({ party }: { party: ProcurementParty }) {
  return <Link className="text-link" href={entityPath({ id: party.id, kind: "organization" })}>{party.identifierType} {party.identifier}</Link>;
}

function Terms({ version }: { version: ContractChange }) {
  return (
    <>
      <dl className="metadata">
        <div><dt>Notification</dt><dd>{formatDate(version.notificationDate)}</dd></div>
        <div><dt>Publication</dt><dd>{formatDate(version.publicationDate)}</dd></div>
        {version.amount && <div><dt>Montant publié</dt><dd>{version.amount.replace(".", ",")} €</dd></div>}
        {version.durationMonths != null && <div><dt>Durée publiée</dt><dd>{version.durationMonths} mois</dd></div>}
      </dl>
      {version.dateConflict && <p className="note">Les dates publiées présentent une incohérence.</p>}
      {version.suppliers.length > 0 && <div>
        <h3>Titulaires publiés</h3>
        <ul>{version.suppliers.map((party) => <li key={party.id}><Party party={party} /></li>)}</ul>
      </div>}
      <EvidenceList sources={version.sources} />
    </>
  );
}

export const metadata = { title: "Marchés publics" };

export default async function ContractsPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const page = readPage(await searchParams);
  const endpoint = `/api/organizations/${encodeURIComponent(id)}`;
  const [organization, contracts] = await Promise.all([
    getApi<Organization>(endpoint),
    getApi<Paged<Contract>>(withQuery(`${endpoint}/contracts`, { page, pageSize: 15 })),
  ]);
  if (!organization || !contracts) notFound();
  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(organization)}>{organization.name}</Link>
      <header className="page-heading">
        <h1>Marchés publics</h1>
        <p>Les versions reprennent les données publiées par les acheteurs, y compris les modifications disponibles.</p>
      </header>
      {contracts.items.length === 0 ? <Empty>Aucun marché publié sur cette page.</Empty> : (
        <ol className="timeline">
          {contracts.items.map((contract) => (
            <li key={contract.id}>
              <h2>{contract.object || "Objet non publié"}</h2>
              <p>Marché {contract.marketId} · Acheteur <Party party={contract.buyer} /></p>
              <Terms version={contract} />
              {contract.modifications.map((change) => (
                <details key={change.id} className="evidence">
                  <summary>Modification {change.number}</summary>
                  <div className="evidence-body"><Terms version={change} /></div>
                </details>
              ))}
            </li>
          ))}
        </ol>
      )}
      <Pagination result={contracts} path={`${entityPath(organization)}/marches`} query={{}} />
    </div>
  );
}
