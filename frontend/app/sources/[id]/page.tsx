import { FileText } from "lucide-react";
import { notFound } from "next/navigation";
import { EvidenceDetails } from "@/components/evidence";
import { type Evidence, getApi, readEntitySegment } from "@/lib/api";
import { canonicalSourceEndpoint } from "@/lib/source-evidence";

export const metadata = { title: "Référence documentaire" };

function sourceEndpoint(segment: string) {
  const canonical = canonicalSourceEndpoint(segment);
  if (canonical) return canonical;

  const id = readEntitySegment(segment);
  return id ? `/api/sources/${encodeURIComponent(id)}` : null;
}

export default async function SourcePage({ params }: { params: Promise<{ id: string }> }) {
  const endpoint = sourceEndpoint((await params).id);
  if (!endpoint) notFound();
  const evidence = await getApi<Evidence>(endpoint);
  if (!evidence) notFound();

  return (
    <div className="frame standard-page narrow">
      <header className="page-heading">
        <div className="overline"><FileText size={18} aria-hidden="true" /> Référence documentaire</div>
        <h1>{evidence.title}</h1>
      </header>
      <div className="reference-card"><EvidenceDetails evidence={evidence} /></div>
    </div>
  );
}
