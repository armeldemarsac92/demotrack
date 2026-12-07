import { withQuery, getApi } from "@/lib/api";
import { type CanonicalSource } from "@/lib/canonical-graph";

type LobbyingPeriod = {
  startsOn: string;
  endsOn: string;
  publishedAt: string | null;
};

type LobbyingActivity = LobbyingPeriod & { subject: string; domains: string[] };
type LobbyingClient = { name: string; isFormer: boolean | null };

export type CanonicalLobbyingItem = (LobbyingActivity | LobbyingPeriod | LobbyingClient) & {
  observationId: string;
  proof: CanonicalSource & { collectedAt: string };
};

type CanonicalLobbyingPage = {
  organization: { id: string; name: string };
  items: CanonicalLobbyingItem[];
  next: string | null;
};

export function lobbyingCursor(value: string) {
  return /^\d{1,19}$/.test(value) && (value.length < 19 || value <= "9223372036854775807") ? value : undefined;
}

export function readCanonicalLobbying(id: string, view: "activities" | "exercises" | "clients", after?: string) {
  return getApi<CanonicalLobbyingPage>(withQuery(
    `/api/canonical/entities/${encodeURIComponent(id)}/lobbying`,
    { view, after },
  ));
}
