import { notFound } from "next/navigation";
import { CanonicalEntityProfile } from "@/components/canonical-entity-profile";
import { readParam, type Query } from "@/lib/api";
import { canonicalCursor, isCanonicalEntityId, readCanonicalEntity } from "@/lib/canonical-graph";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export async function generateMetadata({ params }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) return { title: "Organisation" };
  const organization = await readCanonicalEntity(id).catch(() => null);
  return { title: organization?.kind === "organization" ? organization.name : "Organisation" };
}

export default async function OrganizationPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  const organization = await readCanonicalEntity(id);
  if (organization?.kind !== "organization") notFound();
  return <CanonicalEntityProfile entity={organization} after={canonicalCursor(readParam(await searchParams, "after"))} />;
}
