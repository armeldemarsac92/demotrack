import { MAX_SEARCH_LENGTH, fetchApi, readKind, withQuery } from "@/lib/api";

export async function GET(request: Request) {
  const params = new URL(request.url).searchParams;
  const q = params.get("q")?.trim() ?? "";
  const kind = readKind(params.get("kind") ?? "");
  if (!q || q.length > MAX_SEARCH_LENGTH) return Response.json({ error: `Indiquez une recherche de 1 à ${MAX_SEARCH_LENGTH} caractères.` }, { status: 400 });
  try {
    const upstream = await fetchApi(withQuery("/api/search/export", { q, kind }));
    if (!upstream.ok) {
      await upstream.body?.cancel();
      const status = upstream.status >= 400 && upstream.status < 500 ? upstream.status : 502;
      return Response.json({ error: "L’export demandé est indisponible." }, { status });
    }
    return new Response(upstream.body, {
      headers: {
        "Content-Type": "application/json",
        "Content-Disposition": 'attachment; filename="demotrack-recherche.json"',
        "Cache-Control": "no-store",
        "X-Content-Type-Options": "nosniff",
      },
    });
  } catch {
    return Response.json({ error: "Le service d’export est indisponible." }, { status: 502 });
  }
}
