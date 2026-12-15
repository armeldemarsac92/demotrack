import { getApi, isCanonicalEntityId, isEntityId, withQuery, type Entity, type Kind } from "@/lib/api";
import { legacyProfileEndpoint } from "@/lib/profile-reads";
import { type CanonicalFact } from "@/lib/source-evidence";

type CanonicalSearchResult = {
  items: (Entity & { positions: []; matchedFacts: (CanonicalFact & { label: string; domains?: string[] | null })[] })[];
  next: string | null;
};

export type OrganizationSearchMode = "lobbying-topic";

export function readCanonicalSearch(criteria: { q: string; kind?: Kind; source?: string; mode?: OrganizationSearchMode }, after?: string, page?: number) {
  return getApi<CanonicalSearchResult>(withQuery("/api/canonical/search", { ...criteria, limit: 24, after, page }));
}

export function invalidSelection(after: string | null, organizationId: string | null, career?: string) {
  return (after !== null && !isCanonicalEntityId(after)) ||
    (organizationId !== null && (!career || !/^[a-z0-9:_ -]{1,200}$/i.test(organizationId)));
}

export async function readSearchOrganization(identity: string) {
  const organization = await getApi<Entity>(withQuery("/api/canonical/search/organization", { identity }));
  return organization ?? (isEntityId(identity) ? getApi<Entity>(legacyProfileEndpoint(identity, "organization")) : null);
}
