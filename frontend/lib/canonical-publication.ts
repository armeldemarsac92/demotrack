import { getApi } from "@/lib/api";

export type Statistics = {
  organizations: number;
  persons: number;
  positions: number;
  hierarchyLinks: number;
  sources: number;
  checkedAt: string;
  contradictoryDates: number;
  unresolvedIdentityGroups: number;
};

export type Publication = {
  source: string;
  acceptedAt: string;
  publishedAt: string | null;
  hasPublication: boolean;
  editionOn: string | null;
  projectionPending: boolean;
  publicationFailed: boolean;
  projectionPendingSince: string | null;
  publicationAwaitingSend: boolean;
  projectionAwaitingReceipt: boolean;
  received: number | null;
  rejected: number | null;
};

export type SourceCheck = {
  source: string;
  selector: string | null;
  checkedAt: string | null;
  lastSuccessAt: string | null;
  nextDueAt: string | null;
  status: "running" | "interrupted" | "rate-limited" | "pending" | "catch-up" | "incomplete" | "failed" | "late" | "checked";
};

type PublicationStatus = {
  items: Publication[];
  checks: SourceCheck[];
  jorfCoverage: { filename: string; coverageStart: string; coverageEnd: string }[];
};

export function readCanonicalStatistics() {
  return getApi<Statistics>("/api/canonical/statistics", 17_000);
}

export function readCanonicalPublicationStatus() {
  return getApi<PublicationStatus>("/api/canonical/publication-status");
}
