import { type Career, type CareerFilters, type Entity, type Kind, type Query, readCareerFilters, readParam, readSearch } from "@/lib/api";
import { type CanonicalPosition, type CanonicalSource } from "@/lib/canonical-graph";

export type OrganizationSearchMode = "lobbying-topic" | "lobbying-client" | "public-contracts";

type MatchedFact = CanonicalSource & { label: string; domains?: string[] | null; formerClient?: boolean | null };

export type CanonicalSearchResult = {
  items: (Entity & { positions?: CanonicalPosition[]; matchedFacts?: MatchedFact[] })[];
  next: string | null;
};

type CanonicalSearch = CareerFilters & {
  q: string;
  kind?: Kind;
  career?: Career;
  mode?: OrganizationSearchMode;
  organizationId?: string;
};

export function readCanonicalSearch(query: Query): CanonicalSearch {
  const { q, kind, career } = readSearch(query);
  const value = readParam(query, "mode");
  const mode = !career && (value === "lobbying-topic" || value === "lobbying-client" || value === "public-contracts")
    ? value : undefined;
  const filters = career ? readCareerFilters(query) : { source: mode ? undefined : readParam(query, "source") || undefined };
  return {
    q, kind: career ? "person" : mode ? "organization" : kind, career, mode,
    organizationId: readParam(query, "organizationId") || undefined,
    ...filters,
  };
}

export function searchPeriodError({ fromYear, toYear }: { fromYear?: string; toYear?: string }) {
  if ([fromYear, toYear].some((year) => year !== undefined && !/^[1-9][0-9]{3}$/.test(year))) {
    return "Indiquez des années entre 1000 et 9999.";
  }
  if (fromYear !== undefined && toYear !== undefined && Number(fromYear) > Number(toYear)) {
    return "L’année de fin doit être égale ou postérieure à l’année de début.";
  }
  return null;
}
