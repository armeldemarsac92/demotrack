import { MAX_SEARCH_LENGTH, careerFilterKeys, fetchApi, isEntityId, readCareer, readKind, withQuery } from "@/lib/api";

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
  try {
    const upstream = await fetchApi(withQuery("/api/search/export", { q, kind, career, organizationId, format, ...filters }));
    if (!upstream.ok) {
      await upstream.body?.cancel();
      const status = upstream.status >= 400 && upstream.status < 500 ? upstream.status : 502;
      return Response.json({ error: "L’export demandé est indisponible." }, { status });
    }
    return new Response(upstream.body, {
      headers: {
        "Content-Type": format === "csv" ? "text/csv; charset=utf-8" : "application/json",
        "Content-Disposition": `attachment; filename="demotrack-recherche.${format}"`,
        "Cache-Control": "no-store",
        "X-Content-Type-Options": "nosniff",
      },
    });
  } catch {
    return Response.json({ error: "Le service d’export est indisponible." }, { status: 502 });
  }
}
