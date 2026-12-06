import { FileText } from "lucide-react";
import { notFound } from "next/navigation";
import { EvidenceDetails } from "@/components/evidence";
import { type Evidence, getApi, readEntitySegment } from "@/lib/api";

export const metadata = { title: "Référence documentaire" };

export default async function SourcePage({ params }: { params: Promise<{ id: string }> }) {
  const id = readEntitySegment((await params).id);
  if (!id) notFound();
  const evidence = await getApi<Evidence>(`/api/sources/${encodeURIComponent(id)}`);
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
