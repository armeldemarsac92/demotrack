import { INSTITUTIONAL_SEARCH_TIMEOUT_MS, MAX_SEARCH_LENGTH, careerFilterKeys, isEntityId, readCareer, readKind, withQuery } from "@/lib/api";
import { exportResponse } from "@/lib/export-response";

export async function GET(request: Request) {
  const params = new URL(request.url).searchParams;
  const format = params.get("format") ?? "json";
  if (format !== "json" && format !== "csv") {
    return Response.json({ error: "Format d’export invalide." }, { status: 400 });
  }
  const q = params.get("q")?.trim() ?? "";
  const career = readCareer(params.get("career") ?? "");
  const kind = career ? "person" : readKind(params.get("kind") ?? "");
  const organizationId = params.get("organizationId") ?? undefined;
  const filters = Object.fromEntries(careerFilterKeys.map((key) => [key, params.get(key) || undefined]));
  if (organizationId !== undefined && (!career || !isEntityId(organizationId))) {
    return Response.json({ error: "Filtre d’organisation invalide." }, { status: 400 });
  }
  if ((!q && !career) || q.length > MAX_SEARCH_LENGTH) {
    return Response.json({ error: "Indiquez un terme de recherche ou un filtre de parcours." }, { status: 400 });
  }
  return exportResponse(withQuery("/api/search/export", { q, kind, career, organizationId, format, ...filters }),
    format, "demotrack-recherche", career === "institutional" ? INSTITUTIONAL_SEARCH_TIMEOUT_MS : undefined);
}
