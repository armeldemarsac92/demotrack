export function canonicalSourceEndpoint(segment: string): string | null {
  try {
    const id = decodeURIComponent(segment);
    if (id.length <= 2200 && /^pg1:(?:person|position|organization|relationship|edge-[1-9]\d{0,18}):[a-zA-Z0-9:_-]+$/.test(id)) {
      return `/api/canonical/sources/${encodeURIComponent(id)}`;
    }
  } catch {
    return null;
  }
  return null;
}
