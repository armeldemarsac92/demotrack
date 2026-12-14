import { NextResponse, type NextRequest } from "next/server";
import { fetchApi, readEntitySegment } from "@/lib/api";
import { readProfileEntity } from "@/lib/profile-reads";
import { readSourceSegment } from "@/lib/source-evidence";

// Check before the shared loading boundary starts streaming a 200 response.
export async function proxy(request: NextRequest) {
  const [, section, segment] = request.nextUrl.pathname.split("/");
  let missing = false;
  if (section === "sources") {
    const source = readSourceSegment(segment);
    const response = source ? await fetchApi(source.endpoint).catch(() => undefined) : undefined;
    await response?.body?.cancel().catch(() => undefined);
    missing = source === null || response?.status === 404;
  } else {
    const id = readEntitySegment(segment);
    if (!id) return NextResponse.next();
    const kind = section === "personnes" ? "person" : "organization";
    missing = (await readProfileEntity(id, kind).catch(() => undefined)) === null;
  }

  const headers = { "Cache-Control": "no-store" };
  return missing
    ? NextResponse.rewrite(new URL("/404", request.url), { status: 404, headers })
    : NextResponse.next({ headers });
}

export const config = { matcher: ["/sources/:id", "/personnes/:id", "/personnes/:id/carriere", "/organisations/:id", "/organisations/:id/fonctions"] };
