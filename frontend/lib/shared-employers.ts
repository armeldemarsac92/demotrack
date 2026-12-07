import { MAX_SEARCH_LENGTH, type Entity, type Position } from "@/lib/api";

export type SharedEmployer = {
  id: string;
  employer: Omit<Entity, "id"> & { id?: string | null; siren?: string | null };
  personCount: number;
  positions: Position[];
};

export const SHARED_EMPLOYERS_TIMEOUT_MS = 30_000;
export const sharedEmployerSearchError = `Saisissez entre 2 et ${MAX_SEARCH_LENGTH} caractères ou laissez le champ vide.`;

export function isSharedEmployerSearchTerm(q: string) {
  return q.length === 0 || (q.length >= 2 && q.length <= MAX_SEARCH_LENGTH);
}
