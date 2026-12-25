import { notFound, redirect } from "next/navigation";
import { isId, readCore, type Person } from "@/lib/core";

export type PersonProps = { params: Promise<{ id: string }> };

export async function readPerson({ params }: PersonProps) {
  const { id } = await params;
  const person = isId(id) ? await readCore<Person>(`personnes/${id}`) : null;
  if (!person) notFound();
  // Une ancienne adresse mène à la fiche actuelle.
  if (person.id !== id.toLowerCase()) redirect(`/personnes/${person.id}`);
  return person;
}

// Les fonctions, activités et participations qui viennent d'une déclaration à la HATVP. Le mandat déclaré est déjà dans la carrière.
export const declared = (person: Person) => person.episodes.filter((e) => e.kind !== "mandat" && e.kind !== "mandat électif" && e.proofs.some((proof) => proof.source === "hatvp"));

type Query = { q?: string | string[]; de?: string | string[]; a?: string | string[]; page?: string | string[] };

// Ce que le visiteur cherche dans une liste, repris dans chaque lien de page.
export function readFilters(query: Query) {
  const one = (value?: string | string[]) => (Array.isArray(value) ? value[0] : value) ?? "";
  const year = (value?: string | string[]) => (/^\d{4}$/.test(one(value)) ? one(value) : "");
  return { page: /^[1-9]\d{0,3}$/.test(one(query.page)) ? Number(one(query.page)) : 1, q: one(query.q).trim().slice(0, 300), de: year(query.de), a: year(query.a) };
}

export const query = (values: Record<string, string | number>) => new URLSearchParams(Object.entries(values).filter(([, value]) => value !== "").map(([name, value]) => [name, String(value)])).toString();
