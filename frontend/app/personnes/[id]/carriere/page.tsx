import { notFound } from "next/navigation";
import { CanonicalPositionsPage } from "@/components/canonical-entity-profile";
import { readParam, type Query } from "@/lib/api";
import { chronologyCursor, isCanonicalEntityId } from "@/lib/canonical-graph";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export const metadata = { title: "Chronologie des fonctions" };

export default async function CareerPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  return <CanonicalPositionsPage id={id} kind="person" after={chronologyCursor(readParam(await searchParams, "after"))} />;
}
