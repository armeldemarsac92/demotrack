import Link from "next/link";
import { notFound } from "next/navigation";
import { CanonicalOrganizationFunctions } from "@/components/canonical-organization-functions";
import { Pagination } from "@/components/directory";
import { Timeline } from "@/components/profile";
import { entityPath, getApi, isCanonicalEntityId, readCanonicalEntity, readEntitySegment, readPage, readPositionCursor, type Organization, type Paged, type Position, type Query, withQuery } from "@/lib/api";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: "Fonctions documentées" };

export default async function OrganizationCareersPage({ params, searchParams }: Props) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();

  if (isCanonicalEntityId(id)) {
    const organization = await readCanonicalEntity(id);
    if (organization?.kind !== "organization") notFound();
    const path = entityPath(organization);
    return (
      <div className="frame standard-page narrow">
        <Link className="back-link" href={path} prefetch={false}>{organization.name}</Link>
        <header className="page-heading"><h1>Fonctions documentées</h1></header>
        <CanonicalOrganizationFunctions id={organization.id} path={`${path}/fonctions`} after={readPositionCursor(await searchParams)} />
      </div>
    );
  }

  const page = readPage(await searchParams);
  const endpoint = `/api/organizations/${encodeURIComponent(id)}`;
  const [organization, career] = await Promise.all([
    getApi<Organization>(endpoint),
    getApi<Paged<Position>>(withQuery(`${endpoint}/career`, { page, pageSize: 24 })),
  ]);
  if (!organization || !career) notFound();

  return (
    <div className="frame standard-page narrow">
      <Link className="back-link" href={entityPath(organization)}>{organization.name}</Link>
      <header className="page-heading"><h1>Fonctions documentées</h1></header>
      <Timeline positions={career.items} entity={organization} />
      <Pagination result={career} path={`${entityPath(organization)}/fonctions`} query={{}} />
    </div>
  );
}
