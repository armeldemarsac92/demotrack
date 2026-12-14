import { NextResponse, type NextRequest } from "next/server";
import { fetchApi, readCareer, readEntitySegment } from "@/lib/api";
import { invalidSelection, readSearchOrganization } from "@/lib/canonical-search";
import { readProfileEntity } from "@/lib/profile-reads";
import { readSourceSegment } from "@/lib/source-evidence";

// Check before the shared loading boundary starts streaming a 200 response.
export async function proxy(request: NextRequest) {
  const [, section, segment] = request.nextUrl.pathname.split("/");
  let missing = false;
  if (section === "recherche") {
    const params = request.nextUrl.searchParams;
    const organization = params.get("organizationId");
    missing = params.getAll("after").length > 1 || params.getAll("organizationId").length > 1 ||
      invalidSelection(params.get("after"), organization, readCareer(params.get("career") ?? "")) ||
      (!!organization && (await readSearchOrganization(organization).catch(() => undefined)) === null);
  } else if (section === "sources") {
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

export const config = { matcher: ["/recherche", "/sources/:id", "/personnes/:id", "/personnes/:id/carriere", "/organisations/:id", "/organisations/:id/fonctions"] };
