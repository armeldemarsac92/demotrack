import { getApi } from "@/lib/api";
import { type PublicDocumentaryEvidence } from "@/lib/canonical-graph";

export function decodeSourceSegment(segment: string): string | null {
  try {
    const id = decodeURIComponent(segment);
    return id.startsWith("pg1:") && id.length <= 2200 && /^[a-zA-Z0-9:_-]+$/.test(id) ? id : null;
  } catch {
    return null;
  }
}

export function sourceEvidenceEndpoint(id: string) {
  return `/api/canonical/sources/${encodeURIComponent(id)}`;
}

export function readSourceEvidence(id: string) {
  return getApi<PublicDocumentaryEvidence>(sourceEvidenceEndpoint(id));
}
