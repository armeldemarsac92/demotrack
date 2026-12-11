import { notFound } from "next/navigation";
import { CanonicalEntityProfile } from "@/components/canonical-entity-profile";
import { readParam, type Query } from "@/lib/api";
import { canonicalCursor, isCanonicalEntityId, readCanonicalEntity } from "@/lib/canonical-graph";

type Props = { params: Promise<{ id: string }>; searchParams: Promise<Query> };

export async function generateMetadata({ params }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) return { title: "Personne" };
  const person = await readCanonicalEntity(id).catch(() => null);
  return { title: person?.kind === "person" ? person.name : "Personne" };
}

export default async function PersonPage({ params, searchParams }: Props) {
  const { id } = await params;
  if (!isCanonicalEntityId(id)) notFound();
  const person = await readCanonicalEntity(id);
  if (person?.kind !== "person") notFound();
  return <CanonicalEntityProfile entity={person} after={canonicalCursor(readParam(await searchParams, "after"))} />;
}
