import type { Doubt, Organization, Reference } from "./core";

// doubts : les fiches que le texte ne désigne que par leur nom. Vide : le remplacement est établi.
export type Successor = Reference & { doubts: Doubt[] };
type Replaced = Pick<Organization, "id" | "replacedBy" | "moves">;

// Les successeurs directs. Plusieurs : l’organisme a été divisé, le visiteur choisit.
// Un même successeur attesté par deux pièces garde la plus sûre.
export function successors({ replacedBy, moves }: Pick<Replaced, "replacedBy" | "moves">): Successor[] {
  const texts = moves.flatMap(({ kind, newer, other, doubts }) => kind === "remplacement" && !newer && other ? [{ id: other.id, name: other.name, doubts }] : []);
  const found = new Map<string, Successor>();
  for (const next of [...replacedBy.map(({ id, name }) => ({ id, name, doubts: [] })), ...texts]) {
    const known = found.get(next.id);
    if (!known || next.doubts.length < known.doubts.length) found.set(next.id, next);
  }
  return [...found.values()];
}

// L’organisme actuel, au bout des remplacements, avec les doutes de chaque étape. S’arrête à une division, à une boucle ou à une fiche introuvable.
export async function currentOf(organization: Replaced, read: (id: string) => Promise<Replaced | null>): Promise<Successor[]> {
  const seen = [organization.id];
  let next = successors(organization);
  for (let step = 0; step < 6 && next.length === 1 && !seen.includes(next[0].id); step++) {
    const [{ id, doubts }] = next;
    seen.push(id);
    const after = await read(id);
    const further = after ? successors(after) : [];
    if (further.length === 0) break;
    next = further.map((one) => ({ ...one, doubts: [...new Map([...doubts, ...one.doubts].map((doubt) => [doubt.id, doubt])).values()] }));
  }
  return next.filter(({ id }) => id !== organization.id);
}
