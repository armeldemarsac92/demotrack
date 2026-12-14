import { FileText } from "lucide-react";
import { notFound } from "next/navigation";
import { EvidenceDetails } from "@/components/evidence";
import { type Evidence, getApi, readEntitySegment, sourcePath } from "@/lib/api";
import { canonicalSourceEndpoint } from "@/lib/source-evidence";

export const metadata = { title: "Référence documentaire" };

export default async function SourcePage({ params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  const canonicalEndpoint = canonicalSourceEndpoint(id);
  const legacyId = canonicalEndpoint ? null : readEntitySegment(id);
  const endpoint = canonicalEndpoint ?? (legacyId ? `/api/sources/${encodeURIComponent(legacyId)}` : null);
  if (!endpoint) notFound();
  const request = getApi<Evidence>(endpoint);
  const evidence = canonicalEndpoint
    ? await request.catch(() => undefined)
    : await request;
  if (evidence === null) notFound();

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><FileText size={18} aria-hidden="true" /> Référence documentaire</div>
        <h1>{evidence?.title ?? "Référence indisponible"}</h1>
      </header>
      {evidence ? <div className="reference-card"><EvidenceDetails evidence={evidence} /></div> : (
        <p className="reference-card" role="alert">
          La référence documentaire est temporairement indisponible. <a className="text-link" href={sourcePath(decodeURIComponent(id))}>Réessayer</a>
        </p>
      )}
    </div>
  );
}
