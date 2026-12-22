import { DECLARED_COLLABORATIONS_TIMEOUT_MS, MAX_SEARCH_LENGTH, withQuery } from "@/lib/api";
import { declaredCollaborationCursor, isDeclaredCollaborationTerm } from "@/lib/canonical-declared-collaborations";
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
    const after = declaredCollaborationCursor(rawAfter ?? "");
    if (!isDeclaredCollaborationTerm(q) || (rawAfter !== null && after === undefined)) {
      return Response.json({ error: "Paramètres de recherche invalides." }, { status: 400 });
    }
    return exportResponse(withQuery("/api/canonical/declared-collaborations/export", { q, format, after }), format,
      "demotrack-collaborations-declarees", DECLARED_COLLABORATIONS_TIMEOUT_MS, {
        forwardHeaders: true,
        fallbackOnNotFound: after ? undefined : withQuery("/api/collaborations/export", { q, mode, format }),
      });
  }
  if (q.length < 2 || q.length > MAX_SEARCH_LENGTH || q.includes("\0")) {
    return Response.json({ error: `Indiquez un nom de 2 à ${MAX_SEARCH_LENGTH} caractères.` }, { status: 400 });
  }

  const filename = "demotrack-collaborations";
  const criteria = { q, format };
  return exportResponse(withQuery("/api/canonical/collaborations/export", criteria), format, filename, undefined, {
    forwardHeaders: true,
    fallbackOnNotFound: withQuery("/api/collaborations/export", criteria),
  });
}
