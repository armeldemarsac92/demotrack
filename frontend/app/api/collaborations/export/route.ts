import { MAX_SEARCH_LENGTH, withQuery } from "@/lib/api";
import { isDeclaredCollaborationTerm } from "@/lib/canonical-declared-collaborations";
import { canonicalCursor } from "@/lib/canonical-graph";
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
  if (mode === "declared") {
    const rawAfter = params.get("after");
    const after = canonicalCursor(rawAfter ?? "");
    if (!isDeclaredCollaborationTerm(q) || (rawAfter !== null && (!after || Number(after) < 1))) {
      return Response.json({ error: "Paramètres de recherche invalides." }, { status: 400 });
    }
    return exportResponse(withQuery("/api/canonical/declared-collaborations/export", { q, format, after }),
      format, "demotrack-collaborations-declarees", undefined, { forwardHeaders: true });
  }
  if (q.length < 2 || q.length > MAX_SEARCH_LENGTH) {
    return Response.json({ error: `Indiquez un nom de 2 à ${MAX_SEARCH_LENGTH} caractères.` }, { status: 400 });
  }

  return exportResponse(
    withQuery("/api/canonical/collaborations/export", { q, format }),
    format, "demotrack-collaborations",
  );
}
