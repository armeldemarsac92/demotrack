import type { NextConfig } from "next";

const config: NextConfig = {
  output: "standalone",
  agentRules: false,
  experimental: { agentUpgrade: false },
  poweredByHeader: false,
  turbopack: { root: __dirname },
  // Les pages de l'ancien site mènent à la fiche ou à la recherche, en attendant leurs données. Rien de définitif : certaines reviendront.
  redirects: async () => [
    ["/personnes/:id/(amendements|carriere|collaborations|collaborations-declarees|decisions|interets|votes)", "/personnes/:id"],
    ["/organisations/:id/(fonctions|lobbying|marches)", "/organisations/:id"],
    ["/(annuaire|explorer|personnes)", "/recherche"],
    ["/recherche/(collaborations|employeurs-communs)", "/recherche"],
    ["/scrutins", "/recherche"],
    ["/scrutins/(assemblee|senat)/:path*", "/recherche"],
    ["/(mesures|sources)", "/methode"],
    ["/sources/:id", "/methode"],
  ].map(([source, destination]) => ({ source, destination, permanent: false })),
};

export default config;
