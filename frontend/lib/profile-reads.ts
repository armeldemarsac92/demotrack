import { cache } from "react";
import { getApi, isCanonicalEntityId, readCanonicalEntity, withQuery, type Kind, type Organization, type Person, type VerifiedIdentity } from "@/lib/api";
import { readCanonicalDirectory } from "@/lib/canonical-directory";

type LegacyProfile = { organization: Organization; person: Person & Partial<VerifiedIdentity> };

export function legacyProfileEndpoint(id: string, kind: Kind) {
  return `/api/${kind === "person" ? "persons" : "organizations"}/${encodeURIComponent(id)}`;
}

export const readProfileEntity = cache(async <K extends Kind>(id: string, kind: K) => {
  const isUuid = isCanonicalEntityId(id);
  if (isUuid) {
    const canonical = await readCanonicalEntity(id);
    if (canonical) return canonical.kind === kind ? { canonical } : null;
    // Historical organization routes also used UUIDs. Check whether the canonical API is present.
    if (kind === "person" || await readCanonicalDirectory("organization", "roots", 1) !== null) return null;
  }

  const timeout = kind === "person" && id.startsWith("canonical:person:") ? 30_000 : undefined;
  const legacy = await getApi<LegacyProfile[K]>(legacyProfileEndpoint(id, kind), timeout);
  if (legacy) return { legacy };
  if (isUuid) return null;

  const resolved = await getApi<{ id: string }>(withQuery("/api/canonical/entities/resolve", { kind, sourceId: id }));
  if (!resolved) return null;
  if (!isCanonicalEntityId(resolved.id)) throw new Error("Identité canonique invalide");
  const canonical = await readCanonicalEntity(resolved.id);
  return canonical?.kind === kind ? { canonical } : null;
});
