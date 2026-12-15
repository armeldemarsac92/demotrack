import { isEntityId, sourcePath, type Evidence } from "@/lib/api";

const canonicalId = /^pg1:(?:person|organization|relationship|entity|position|decision|declaration|interest|ballot|vote|amendment|amendment-author|edge-[1-9]\d{0,18}):[a-z0-9-]{1,64}:[1-9]\d{0,18}:[a-zA-Z0-9_-]{1,2048}$/;

export function readSourceSegment(segment: string) {
  try {
    const id = decodeURIComponent(segment);
    if (id.startsWith("pg1:")) {
      return id.length <= 2200 && canonicalId.test(id)
        ? { id, endpoint: `/api/canonical/sources/${encodeURIComponent(id)}` }
        : null;
    }
    return isEntityId(id) ? { id, endpoint: `/api/sources/${encodeURIComponent(id)}` } : null;
  } catch {
    return null;
  }
}

export function sourcePermalink({ id, publicReference }: Pick<Evidence, "id" | "publicReference">) {
  const allowed = id.startsWith("pg1:") ? publicReference === true : publicReference !== false;
  return allowed ? sourcePath(id) : null;
}
