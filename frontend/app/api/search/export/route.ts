import { INSTITUTIONAL_SEARCH_TIMEOUT_MS, MAX_SEARCH_LENGTH, isOrganizationSearchIdentity, withQuery } from "@/lib/api";
import { isCanonicalEntityId } from "@/lib/canonical-graph";
import { readCanonicalSearch, searchPeriodError } from "@/lib/canonical-search";
import { exportResponse } from "@/lib/export-response";

export async function GET(request: Request) {
  const params = new URL(request.url).searchParams;
  const format = params.get("format") ?? "json";
  if (format !== "json" && format !== "csv") {
    return Response.json({ error: "Format d’export invalide." }, { status: 400 });
  }
  const search = readCanonicalSearch(Object.fromEntries(params));
  const { q, career, mode, organizationId, source } = search;
  if (params.has("organizationId") && (!career || !organizationId || !isOrganizationSearchIdentity(organizationId))) {
    return Response.json({ error: "Filtre d’organisation invalide." }, { status: 400 });
  }
  if ((!q && !career && !mode && !source) || (params.get("q")?.trim().length ?? 0) > MAX_SEARCH_LENGTH) {
    return Response.json({ error: "Indiquez un terme de recherche, une source, un parcours ou un mode de recherche." }, { status: 400 });
  }
  const periodError = searchPeriodError(search);
  if (periodError) return Response.json({ error: periodError }, { status: 400 });

  const after = params.get("after") || undefined;
  if (after && !isCanonicalEntityId(after)) {
    return Response.json({ error: "Curseur d’export invalide." }, { status: 400 });
  }
  const path = withQuery("/api/canonical/search/export", {
    ...search, after, format, limit: params.get("limit") || undefined,
  });
  return exportResponse(path, format, "demotrack-recherche",
    career === "institutional" ? INSTITUTIONAL_SEARCH_TIMEOUT_MS : undefined, { forwardHeaders: true });
}
