import { NextResponse, type NextRequest } from "next/server";
import { fetchApi } from "@/lib/api";
import { decodeSourceSegment, sourceEvidenceEndpoint } from "@/lib/source-evidence";

export async function proxy(request: NextRequest) {
  const segment = request.nextUrl.pathname.slice("/sources/".length);
  const id = decodeSourceSegment(segment);
  if (!id) return missing(request);

  const response = await fetchApi(sourceEvidenceEndpoint(id));
  await response.body?.cancel();
  return response.status === 404 ? missing(request) : NextResponse.next();
}

function missing(request: NextRequest) {
  // Resolve the missing page before the shared loading boundary commits an HTTP 200.
  return NextResponse.rewrite(new URL("/404", request.url), {
    status: 404,
    headers: { "Cache-Control": "no-store" },
  });
}

export const config = { matcher: "/sources/:id" };
