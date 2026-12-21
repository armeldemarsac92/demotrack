import { getApi, INSTITUTIONAL_SEARCH_TIMEOUT_MS, isCanonicalEntityId, withQuery, type CanonicalPosition, type Career, type CareerFilters, type Entity, type Kind } from "@/lib/api";
import { type CanonicalFact } from "@/lib/source-evidence";

type MatchedFact = CanonicalFact & {
  label: string;
  domains?: string[] | null;
  clientIdentifierType?: string | null;
  clientIdentifier?: string | null;
  formerClient?: boolean | null;
  contractKey?: string | null;
  versionKey?: string | null;
};

type CanonicalSearchResult = {
  items: (Entity & { positions: CanonicalPosition[]; matchedFacts: MatchedFact[]; corroborated?: boolean })[];
  next: string | null;
};

export type OrganizationSearchMode = "lobbying-topic" | "lobbying-client" | "public-contracts";

export function readCanonicalSearch(criteria: CareerFilters & {
  q: string; kind?: Kind; mode?: OrganizationSearchMode; career?: Career; organizationId?: string;
}, after?: string, page?: number) {
  return getApi<CanonicalSearchResult>(withQuery("/api/canonical/search", { ...criteria, limit: 24, after, page }),
    criteria.career === "institutional" ? INSTITUTIONAL_SEARCH_TIMEOUT_MS : undefined);
}

export function invalidSelection(after: string | null, organizationId: string | null, career?: string) {
  return (after !== null && !isCanonicalEntityId(after)) ||
    (organizationId !== null && (!career || !/^[a-z0-9:_ -]{1,200}$/i.test(organizationId)));
}

export async function readSearchOrganization(identity: string) {
  const organization = await getApi<Entity>(withQuery("/api/canonical/search/organization", { identity }));
  return organization?.kind === "organization" && isCanonicalEntityId(organization.id) ? organization : null;
}
