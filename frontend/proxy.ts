import { NextResponse, type NextRequest } from "next/server";
import { fetchApi, getApi, isCanonicalEntityId, readCareer, readEntitySegment } from "@/lib/api";
import { organizationSiren, readLegalUnitProfile } from "@/lib/canonical-legal-units";
import { ballotEndpoint, isVoteSource } from "@/lib/canonical-parliament";
import { readOrganizationMarket, readProcurementSelection, readPublishedContractVersion } from "@/lib/canonical-procurement";
import { invalidSelection, readSearchOrganization } from "@/lib/canonical-search";
import { legacyProfileEndpoint, readProfileEntity } from "@/lib/profile-reads";
import { readSourceSegment } from "@/lib/source-evidence";

async function missingProcurementRoute(id: string | null, params: URLSearchParams) {
  const selection = readProcurementSelection(params);
  if (!id || !selection) return true;
  const { marche: market, role, version } = selection;
  if (!isCanonicalEntityId(id)) return !!market || await getApi(legacyProfileEndpoint(id, "organization")) === null;

  const profile = await readProfileEntity(id, "organization");
  if (!profile || !market) return !profile;
  if (!profile.canonical || !await readOrganizationMarket(profile.canonical.id, market, role)) return true;
  return !!version && await readPublishedContractVersion(market, version, undefined, 1) === null;
}

// Check before the shared loading boundary starts streaming a 200 response.
export async function proxy(request: NextRequest) {
  const [, section, segment, subpage] = request.nextUrl.pathname.split("/");
  let missing = false;
  if (section === "recherche") {
    const params = request.nextUrl.searchParams;
    const organization = params.get("organizationId");
    missing = params.getAll("after").length > 1 || params.getAll("organizationId").length > 1 ||
      invalidSelection(params.get("after"), organization, readCareer(params.get("career") ?? "")) ||
      (!!organization && (await readSearchOrganization(organization).catch(() => undefined)) === null);
  } else if (section === "sources" || section === "scrutins") {
    const ballot = section === "scrutins" ? readEntitySegment(subpage) : null;
    const endpoint = section === "sources" ? readSourceSegment(segment)?.endpoint
      : ballot && isVoteSource(segment) ? ballotEndpoint(segment, ballot) : null;
    const response = endpoint ? await fetchApi(endpoint).catch(() => undefined) : undefined;
    await response?.body?.cancel().catch(() => undefined);
    missing = !endpoint || response?.status === 404;
  } else if (section === "organisations" && subpage === "marches") {
    missing = await missingProcurementRoute(readEntitySegment(segment), request.nextUrl.searchParams).catch(() => false);
  } else {
    const id = readEntitySegment(segment);
    if (subpage === "votes" || subpage === "amendements" || subpage === "interets" || subpage === "decisions") {
      missing = !id || ((subpage === "interets" || subpage === "decisions") && !isCanonicalEntityId(id)) ||
        (await readProfileEntity(id, "person", "canonical").catch(() => undefined)) === null;
    } else {
      if (!id) return NextResponse.next();
      const kind = section === "personnes" ? "person" : "organization";
      const siren = kind === "organization" && !subpage && organizationSiren(id);
      missing = siren ? (await readLegalUnitProfile(siren).catch(() => undefined)) === null
        : (await readProfileEntity(id, kind).catch(() => undefined)) === null;
    }
  }

  const headers = { "Cache-Control": "no-store" };
  return missing
    ? NextResponse.rewrite(new URL("/404", request.url), { status: 404, headers })
    : NextResponse.next({ headers });
}

export const config = { matcher: ["/recherche", "/sources/:id", "/scrutins/:source/:id", "/personnes/:id", "/personnes/:id/carriere", "/personnes/:id/votes", "/personnes/:id/amendements", "/personnes/:id/interets", "/personnes/:id/decisions", "/organisations/:id", "/organisations/:id/fonctions", "/organisations/:id/marches"] };
