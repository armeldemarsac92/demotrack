import type { Metadata } from "next";
import Link from "next/link";
import { Waypoints } from "lucide-react";
import "@fontsource-variable/instrument-sans";
import "@fontsource/instrument-serif/400.css";
import "@fontsource/instrument-serif/400-italic.css";
import "./globals.css";

export const metadata: Metadata = {
  title: { default: "Demotrack · Annuaire documenté de l’État", template: "%s · Demotrack" },
  description: "Explorez les administrations françaises, les fonctions documentées et les sources qui les attestent.",
};

function Brand() {
  return <Link className="brand" href="/"><span className="brand-icon"><Waypoints size={20} aria-hidden="true" /></span>Demotrack</Link>;
}

export default function RootLayout({ children }: Readonly<{ children: React.ReactNode }>) {
  return (
    <html lang="fr">
      <body>
        <a className="skip-link" href="#contenu">Aller au contenu</a>
        <header className="site-header">
          <div className="frame header-inner">
            <Brand />
            <nav aria-label="Navigation principale">
              <Link href="/recherche">Recherche</Link>
              <Link href="/explorer">Explorer</Link>
              <Link href="/passages">Passages</Link>
              <Link href="/textes">Textes de loi</Link>
              <Link href="/croisements">Croisements</Link>
              <Link href="/methode">Méthode</Link>
            </nav>
          </div>
        </header>
        <main className="site-main" id="contenu" tabIndex={-1}>{children}</main>
        <footer className="site-footer">
          <div className="frame footer-inner">
            <div><Brand /><p>Annuaire documenté de l’État</p></div>
            <nav aria-label="Navigation de pied de page">
              <Link href="/methode">Sources et méthode</Link>
              <Link href="/methode#rectification">Signaler une erreur</Link>
              <Link href="/accessibilite">Accessibilité : non conforme</Link>
            </nav>
          </div>
        </footer>
      </body>
    </html>
  );
}
