import { withQuery } from "@/lib/api";
import { exportResponse } from "@/lib/export-response";
import { SHARED_EMPLOYERS_API_PATH, SHARED_EMPLOYERS_PAGE_SIZE, SHARED_EMPLOYERS_TIMEOUT_MS, isSharedEmployerSearchTerm,
  sharedEmployerPagination, sharedEmployerSearchError } from "@/lib/shared-employers";

export async function GET(request: Request) {
  const params = new URL(request.url).searchParams;
  const format = params.get("format") ?? "json";
  if (params.getAll("format").length > 1 || (format !== "json" && format !== "csv")) {
    return Response.json({ error: "Format d’export invalide." }, { status: 400 });
  }

  const q = params.get("q")?.trim() ?? "";
  if (params.getAll("q").length > 1 || !isSharedEmployerSearchTerm(q)) {
    return Response.json({ error: sharedEmployerSearchError }, { status: 400 });
  }
  if (params.has("scope")) {
    if (params.getAll("scope").length !== 1 || params.get("scope") !== "search"
        || ["limit", "after", "employer", "positionAfter", "page", "pageSize"].some(key => params.has(key))) {
      return Response.json({ error: "Périmètre d’export invalide." }, { status: 400 });
    }
    return exportResponse(withQuery("/api/shared-employers/export", { q, format }),
      format, "demotrack-employeurs-communs", SHARED_EMPLOYERS_TIMEOUT_MS, { forwardHeaders: true });
  }
  const pagination = sharedEmployerPagination(params);
  const limit = params.get("limit") ?? String(SHARED_EMPLOYERS_PAGE_SIZE);
  if (!pagination || params.getAll("limit").length > 1
      || (!/^\d{1,3}$/.test(limit) || Number(limit) < 1 || Number(limit) > 100)) {
    return Response.json({ error: "Pagination invalide." }, { status: 400 });
  }
  const fallbackOnNotFound = !params.has("limit") && !pagination.page && !pagination.after && !pagination.employer
    ? withQuery("/api/shared-employers/export", { q, format }) : undefined;
  return exportResponse(withQuery(`${SHARED_EMPLOYERS_API_PATH}/export`, { q, format, ...pagination, limit }),
    format, "demotrack-employeurs-communs", SHARED_EMPLOYERS_TIMEOUT_MS, { forwardHeaders: true, fallbackOnNotFound });
}
