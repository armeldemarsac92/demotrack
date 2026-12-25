"use client";

import Link from "next/link";
import { useSelectedLayoutSegment } from "next/navigation";

export function Tabs({ base, tabs }: { base: string; tabs: [string, string][] }) {
  const current = useSelectedLayoutSegment() ?? "";
  return (
    <nav className="tabs" aria-label="Rubriques de la fiche">
      {tabs.map(([path, label]) => <Link href={path ? `${base}/${path}` : base} aria-current={path === current ? "page" : undefined} prefetch={false} key={path}>{label}</Link>)}
    </nav>
  );
}
