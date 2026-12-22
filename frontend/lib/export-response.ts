import { fetchApi } from "@/lib/api";

export async function exportResponse(
  path: string, format: "csv" | "json", filename: string, timeoutMs?: number, options?: { forwardHeaders: boolean; fallbackOnNotFound?: string },
) {
  try {
    let upstream = await fetchApi(path, timeoutMs);
    if (upstream.status === 404 && options?.fallbackOnNotFound) {
      await upstream.body?.cancel();
      upstream = await fetchApi(options.fallbackOnNotFound, timeoutMs);
    }
    if (!upstream.ok) {
      await upstream.body?.cancel();
      const status = upstream.status >= 400 && upstream.status < 500 ? upstream.status : 502;
      return Response.json({ error: "L’export demandé est indisponible." }, { status });
    }

    const headers = new Headers({
      "Content-Type": format === "csv" ? "text/csv; charset=utf-8" : "application/json",
      "Content-Disposition": `attachment; filename="${filename}.${format}"`,
      "Cache-Control": "no-store",
      "X-Content-Type-Options": "nosniff",
    });
    if (options?.forwardHeaders) {
      for (const name of ["Content-Type", "Content-Disposition", "X-Next-Cursor"]) {
        const value = upstream.headers.get(name);
        if (value) headers.set(name, value);
      }
    }
    return new Response(upstream.body, { headers });
  } catch {
    return Response.json({ error: "Le service d’export est indisponible." }, { status: 502 });
  }
}
