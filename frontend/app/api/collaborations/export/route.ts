import { DECLARED_COLLABORATIONS_TIMEOUT_MS, MAX_SEARCH_LENGTH, withQuery } from "@/lib/api";
import { exportResponse } from "@/lib/export-response";

export async function GET(request: Request) {
  const params = new URL(request.url).searchParams;
  const format = params.get("format") ?? "json";
  if (format !== "json" && format !== "csv") {
    return Response.json({ error: "Format d’export invalide." }, { status: 400 });
  }

  const mode = params.get("mode");
  if (mode !== null && mode !== "declared") {
    return Response.json({ error: "Mode de recherche invalide." }, { status: 400 });
  }

  const q = params.get("q")?.trim() ?? "";
  if (q.length < 2 || q.length > MAX_SEARCH_LENGTH || q.includes("\0")) {
    return Response.json({ error: `Indiquez un nom de 2 à ${MAX_SEARCH_LENGTH} caractères.` }, { status: 400 });
  }

  if (mode === "declared") {
    return exportResponse(withQuery("/api/collaborations/export", { q, format, mode }), format,
      "demotrack-collaborations-declarees", DECLARED_COLLABORATIONS_TIMEOUT_MS);
  }

  const filename = "demotrack-collaborations";
  const criteria = { q, format };
  const canonical = await exportResponse(withQuery("/api/canonical/collaborations/export", criteria), format, filename);
  return canonical.status === 404
    ? exportResponse(withQuery("/api/collaborations/export", criteria), format, filename)
    : canonical;
}
