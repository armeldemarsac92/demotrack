import { withQuery } from "@/lib/api";
import { exportResponse } from "@/lib/export-response";
import { SHARED_EMPLOYERS_TIMEOUT_MS, isSharedEmployerSearchTerm, sharedEmployerSearchError } from "@/lib/shared-employers";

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

  return exportResponse(withQuery("/api/shared-employers/export", { q, format }),
    format, "demotrack-employeurs-communs", SHARED_EMPLOYERS_TIMEOUT_MS);
}
