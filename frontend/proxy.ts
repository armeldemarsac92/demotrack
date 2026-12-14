import { NextResponse, type NextRequest } from "next/server";
import { fetchApi } from "@/lib/api";
import { canonicalSourceEndpoint } from "@/lib/source-evidence";

export async function proxy(request: NextRequest) {
  const endpoint = canonicalSourceEndpoint(request.nextUrl.pathname.slice("/sources/".length));
  if (!endpoint) return NextResponse.next();

  // Return the HTTP status before the shared loading boundary starts streaming.
  const response = await fetchApi(endpoint).catch(() => undefined);
  await response?.body?.cancel().catch(() => undefined);
  const headers = { "Cache-Control": "no-store" };
  if (response?.status === 404) {
    return NextResponse.rewrite(new URL("/404", request.url), { status: 404, headers });
  }
  return NextResponse.next({ headers });
}

export const config = { matcher: "/sources/:id" };
