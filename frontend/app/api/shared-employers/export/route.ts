import { withQuery } from "@/lib/api";
import { exportResponse } from "@/lib/export-response";
import {
  SHARED_EMPLOYERS_API_PATH, SHARED_EMPLOYERS_PAGE_SIZE, SHARED_EMPLOYERS_TIMEOUT_MS,
  isSharedEmployerSearchTerm, sharedEmployerPagination, sharedEmployerSearchError,
} from "@/lib/shared-employers";

export async function GET(request: Request) {
  const params = new URL(request.url).searchParams;
  const format = params.get("format") ?? "json";
  if (format !== "json" && format !== "csv") {
    return Response.json({ error: "Format d’export invalide." }, { status: 400 });
  }

  const q = params.get("q")?.trim() ?? "";
  if (!isSharedEmployerSearchTerm(q)) {
    return Response.json({ error: sharedEmployerSearchError }, { status: 400 });
  }

  const pagination = sharedEmployerPagination(params.get("after") || undefined, params.get("employer") || undefined,
    params.get("positionAfter") || undefined);
  if (!pagination) {
    return Response.json({ error: "Curseur d’export invalide." }, { status: 400 });
  }

  const path = withQuery(`${SHARED_EMPLOYERS_API_PATH}/export`, {
    q, ...pagination, format, limit: params.get("limit") || SHARED_EMPLOYERS_PAGE_SIZE,
  });
  return exportResponse(path, format, "demotrack-employeurs-communs",
    SHARED_EMPLOYERS_TIMEOUT_MS, { forwardHeaders: true });
}
