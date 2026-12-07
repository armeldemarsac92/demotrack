import { MAX_SEARCH_LENGTH, withQuery } from "@/lib/api";
import { exportResponse } from "@/lib/export-response";

export async function GET(request: Request) {
  const params = new URL(request.url).searchParams;
  const format = params.get("format") ?? "json";
  if (format !== "json" && format !== "csv") {
    return Response.json({ error: "Format d’export invalide." }, { status: 400 });
  }

  const q = params.get("q")?.trim() ?? "";
  if (q.length < 2 || q.length > MAX_SEARCH_LENGTH) {
    return Response.json({ error: `Indiquez un nom de 2 à ${MAX_SEARCH_LENGTH} caractères.` }, { status: 400 });
  }

  return exportResponse(withQuery("/api/collaborations/export", { q, format }), format, "demotrack-collaborations");
}
