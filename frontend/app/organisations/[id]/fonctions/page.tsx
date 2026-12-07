import { notFound } from "next/navigation";
import { CanonicalPositionsPage } from "@/components/canonical-entity-profile";
import { readParam, type Query } from "@/lib/api";
import { chronologyCursor, isCanonicalEntityId } from "@/lib/canonical-graph";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: "Fonctions documentées" };

export default async function OrganizationCareersPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  return <CanonicalPositionsPage id={id} kind="organization" after={chronologyCursor(readParam(await searchParams, "after"))} />;
}
