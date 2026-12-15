import { getApi, withQuery, type Entity, type LobbyingAction, type LobbyingActivity, type LobbyingExercise } from "@/lib/api";
import { canonicalEvidence, type CanonicalFact } from "@/lib/source-evidence";

type LobbyingPeriod = {
  observationId: string;
  exerciseId: number;
  startsOn: string | null;
  endsOn: string | null;
  publishedAt: string | null;
  expenseBandEuro: string | null;
  proof: Omit<CanonicalFact, "evidenceId" | "publishedOn"> & { documentId: number; updatedAt: string | null };
};

type Activity = LobbyingPeriod & {
  subject: string;
  domains: string[];
  actions: (Omit<LobbyingAction, "sources"> & { locator: string })[];
  exerciseProof: LobbyingPeriod["proof"];
  exercisePublishedAt: string | null;
};

type LobbyingItem = LobbyingPeriod | Activity;

export function lobbyingCursor(value: string) {
  if (/^[1-9]\d{0,18}$/.test(value) && BigInt(value) <= 9223372036854775807n) return value;
}

export async function readCanonicalLobbying(id: string, view: "activities" | "exercises", after?: string) {
  const result = await getApi<{ organization: Pick<Entity, "id" | "name">; items: LobbyingItem[]; next: string | null }>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/lobbying`,
    { view, after },
  ));
  return result && { ...result, items: result.items.map(lobbyingEntry) };
}

function evidence(proof: LobbyingPeriod["proof"], publishedAt: string | null) {
  return {
    ...canonicalEvidence({ ...proof, evidenceId: proof.documentId, publishedOn: publishedAt, observedOn: null }),
    revision: proof.revision,
    updatedAt: proof.updatedAt,
  };
}

function lobbyingEntry(item: LobbyingItem): LobbyingActivity | LobbyingExercise {
  const { observationId, proof, publishedAt, expenseBandEuro } = item;
  const period = { startsAt: item.startsOn, endsAt: item.endsOn, expenseBandEuro };
  const source = evidence(proof, publishedAt);
  if (!("subject" in item)) return { ...period, id: observationId, publishedAt, sources: [source] };
  return {
    id: observationId, subject: item.subject, domains: item.domains, publishedAt,
    exercise: {
      ...period, id: String(item.exerciseId), publishedAt: item.exercisePublishedAt,
      sources: [evidence(item.exerciseProof, item.exercisePublishedAt)],
    },
    actions: item.actions.map((action) => ({ ...action, sources: [{ ...source, locator: action.locator }] })),
    sources: [source],
  };
}
