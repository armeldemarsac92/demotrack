import { expect, test, type Page } from "@playwright/test";

// Trois parcours d'AGENTS.md, sur le jeu d'exemple : une personne, un organisme, une preuve.

async function search(page: Page, query: string, name: RegExp) {
  await page.goto("/");
  await page.getByRole("searchbox").fill(query);
  await page.getByRole("button", { name: "Rechercher" }).click();
  await page.getByRole("region", { name: "Résultats" }).getByRole("link").filter({ has: page.getByText(name) }).first().click();
  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
}

async function fitsTheScreen(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBe(0);
}

test("chercher une personne et lire sa carrière sur une seule fiche", async ({ page }) => {
  await search(page, "lecornu", /S[eé]bastien Lecornu/i);
  // Une étape de l'annuaire, une du Journal officiel, une du Sénat : la carrière vient de plusieurs sources.
  const career = page.getByRole("main");
  await expect(career.getByRole("heading", { level: 3, name: "Premier ministre" }).first()).toBeVisible();
  await expect(career.getByRole("heading", { level: 3, name: "Sénateur" }).first()).toBeVisible();
  for (const source of ["Annuaire de l’administration", "Journal officiel", "Sénat"])
    await expect(career.locator("summary", { hasText: source }).first()).toBeVisible();
  await fitsTheScreen(page);
});

test("chercher un organisme et voir qui y a exercé", async ({ page }) => {
  await search(page, "sénat", /^Sénat$/);
  const row = page.getByRole("listitem").filter({ hasText: /Gérard Larcher/i }).filter({ hasText: "Sénateur" }).first();
  await expect(row).toContainText(/\d{4}/);
  await fitsTheScreen(page);
  await row.getByRole("link", { name: /Gérard Larcher/i }).click();
  await expect(page.getByRole("heading", { level: 1, name: /Gérard Larcher/i })).toBeVisible();
});

test("ouvrir la pièce d'un fait, à l'endroit cité", async ({ page }) => {
  await search(page, "retailleau", /Bruno Retailleau/i);
  const step = page.locator("details").filter({ hasText: "Journal officiel" }).first();
  await step.locator("summary").click();
  const proof = step.getByRole("listitem").filter({ has: page.getByRole("heading", { name: "Journal officiel" }) }).first();
  const excerpt = await proof.locator("blockquote").innerText();
  expect(excerpt).toMatch(/Retailleau/i);
  await proof.getByRole("link", { name: "Détail de la pièce" }).click();

  await expect(page.getByRole("heading", { level: 1, name: "Journal officiel" })).toBeVisible();
  await expect(page.locator("blockquote")).toHaveText(excerpt);
  await expect(page.getByRole("link", { name: "Page officielle" })).toHaveAttribute("href", /legifrance\.gouv\.fr\/jorf\/article_jo\/JORFARTI\d+$/);
  await expect(page.getByText(/^[0-9a-f]{64}$/)).toBeVisible();
  await fitsTheScreen(page);
});

test("ouvrir la pièce d'un lien entre deux organismes", async ({ page }) => {
  await search(page, "sénat", /^Sénat$/);
  const link = page.getByRole("complementary").getByRole("listitem").filter({ hasText: "Institutions et juridictions" });
  await link.getByRole("link", { name: "Pièce" }).click();
  await expect(page).toHaveURL(/\/preuves\//);
  await expect(page.locator("blockquote")).toHaveText("Institutions et juridictions > Sénat");
  await expect(page.getByText("est classé dans")).toBeVisible();
  await expect(page.getByText(/^[0-9a-f]{64}$/)).toBeVisible();
  await fitsTheScreen(page);
});

test("ouvrir la pièce du numéro SIREN d'un organisme", async ({ page }) => {
  await search(page, "métropole du grand paris", /^Métropole du Grand Paris$/);
  await page.getByRole("link", { name: /Pièce : SIREN/ }).click();
  await expect(page).toHaveURL(/\/preuves\//);
  await expect(page.getByText(/figure dans cette source/)).toBeVisible();
  await expect(page.getByText(/^[0-9a-f]{64}$/).first()).toBeVisible();
  await fitsTheScreen(page);
});

test("une ancienne adresse mène à une page qui existe", async ({ page }) => {
  await search(page, "retailleau", /Bruno Retailleau/i);
  const person = new URL(page.url()).pathname;
  for (const [old, now] of [[`${person}/interets`, person], [`${person}/carriere`, person], ["/annuaire", "/recherche"], ["/scrutins/senat/2025-1", "/recherche"], ["/sources", "/methode"]]) {
    expect((await page.goto(old))?.status()).toBe(200);
    expect(new URL(page.url()).pathname).toBe(now);
  }
  // Une personne sans amendement n'a pas de liste vide.
  await search(page, "lecornu", /S.bastien Lecornu/i);
  const other = new URL(page.url()).pathname;
  await page.goto(`${other}/amendements`);
  expect(new URL(page.url()).pathname).toBe(other);
});

test("Un scrutin montre qui a voté, et la fiche de chacun", async ({ page }) => {
  await page.goto("/scrutins/VTANR5L14V1");
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Scrutin n° 1 du 3 juillet 2012");
  // Le groupe du jour ouvre sa fiche et sa pièce.
  const group = page.locator("li").filter({ hasText: "Ce jour-là : Groupe Socialiste, républicain et citoyen" });
  await expect(group).toHaveCount(1);
  for (const [link, path] of [["Groupe Socialiste, républicain et citoyen", "/organisations/"], ["Pièce : Groupe Socialiste, républicain et citoyen", "/preuves/"]]) {
    const href = await group.getByRole("link", { name: link, exact: true, includeHidden: true }).getAttribute("href");
    expect(href).toContain(path);
    expect((await page.request.get(href!)).status()).toBe(200);
  }
  const absent = page.getByRole("region", { name: "Non-votants (26)" });
  await expect(absent).toContainText("La source ne dit pas qu’elles étaient absentes");
  await absent.getByText("Voir les noms (26)").click();
  await absent.getByRole("link", { name: /Carlotti/i }).click();
  await expect(page.getByRole("heading", { level: 1 })).toContainText(/Carlotti/i);
});

test("une loi se suit de son dépôt à sa promulgation, avec ceux qui l'ont portée", async ({ page }) => {
  await page.goto("/");
  await page.getByRole("navigation", { name: "Navigation principale" }).getByRole("link", { name: "Textes de loi" }).click();
  await page.getByRole("searchbox", { name: "Sujet ou numéro de loi" }).fill("2025-379");
  await page.getByRole("button", { name: "Filtrer" }).click();
  await page.getByRole("link", { name: /sûreté dans les transports/ }).click();
  await expect(page.getByText("Loi n° 2025-379 du 28 avril 2025")).toBeVisible();
  const path = page.getByRole("region", { name: "Le parcours du texte" });
  await expect(path.getByRole("heading", { level: 3 })).toHaveText(["1ère lecture · Sénat", "1ère lecture · Assemblée nationale", "Commission Mixte Paritaire", "Conseil constitutionnel", "Promulgation de la loi"]);
  await expect(path.getByText("Partiellement conforme")).toBeVisible();
  // En commission mixte paritaire, chaque vote dit sa chambre.
  await expect(path.getByText("18 mars 2025 · Assemblée nationale")).toBeVisible();
  await fitsTheScreen(page);
  await expect(page.getByText("Présenté par")).toContainText("Philippe Tabarot");
  await path.getByRole("link", { name: "Nadine Bellurot" }).first().click();
  await expect(page.getByRole("heading", { level: 1 })).toContainText("Nadine Bellurot");
  await page.goBack();
  await page.getByRole("main").getByRole("link", { name: /^Pièce : 1ère lecture · Sénat, / }).first().click();
  await expect(page.locator("blockquote")).toBeVisible();
  await expect(page.getByText(/^[0-9a-f]{64}$/)).toBeVisible();
  expect((await page.goto("/textes/inconnu"))?.status()).toBe(404);
});

test("Un scrutin du Sénat dit quand le résultat et les noms diffèrent", async ({ page }) => {
  await page.goto("/scrutins/senat-2024-93");
  await expect(page.getByText("Pour : 114 dans le résultat, 115 dans la liste des noms.")).toBeVisible();
  await expect(page.getByText("Contre : 206 dans le résultat, 205 dans la liste des noms.")).toBeVisible();
  await page.goto("/scrutins/senat-2026-118");
  await expect(page.getByText("ne donnent pas le même compte")).toHaveCount(0);
  await fitsTheScreen(page);
});

test("les votes d'une élue des deux assemblées, filtrés, avec leur pièce officielle", async ({ page }) => {
  await search(page, "carlotti", /Marie-Arlette Carlotti/i);
  const tabs = page.getByRole("navigation", { name: "Rubriques de la fiche" });
  await expect(tabs.getByRole("link", { name: "Carrière" })).toHaveAttribute("aria-current", "page");
  await tabs.getByRole("link", { name: "Votes" }).click();
  await expect(page.getByRole("link", { name: /Scrutin officiel/ }).first()).toHaveAttribute("href", /^https:\/\/www\.senat\.fr\/scrutin-public\//);
  await expect(page.getByRole("link", { name: /Scrutin officiel/ }).last()).toHaveAttribute("href", /^https:\/\/www\.assemblee-nationale\.fr\/dyn\/14\/scrutins\/\d+$/);
  await fitsTheScreen(page);
  await page.getByRole("searchbox", { name: "Sujet ou texte" }).fill("introuvable");
  await page.getByRole("button", { name: "Filtrer" }).click();
  await expect(page.getByText("Aucun vote ne correspond à cette recherche.")).toBeVisible();
  await page.getByRole("link", { name: "Tout afficher" }).click();
  await expect(page.getByRole("link", { name: /Scrutin officiel/ }).first()).toBeVisible();
});

test("les questions d'une députée : la réponse, ou le temps écoulé sans elle", async ({ page }) => {
  await search(page, "voynet", /Dominique Voynet/);
  await page.getByRole("link", { name: "Questions", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Questions au Gouvernement" })).toBeVisible();
  await expect(page.getByText(/^Réponse le .+, après [\d\s]+ jours?$/).first()).toBeVisible();
  await fitsTheScreen(page);
  await page.getByRole("link", { name: /^Sans réponse \(/ }).click();
  await expect(page.getByText(/^Sans réponse depuis [\d\s]+ jours?$/).first()).toBeVisible();
  await expect(page.getByText(/^Réponse le/)).toHaveCount(0);
  await expect(page.getByRole("link", { name: /^Pièce : / }).first()).toHaveAttribute("href", /^\/preuves\//);
});

test("les amendements d'une députée élue en 2017, avant juillet 2024", async ({ page }) => {
  await search(page, "panot", /Mathilde Panot/);
  await page.getByRole("navigation", { name: "Rubriques de la fiche" }).getByRole("link", { name: "Amendements" }).click();
  await expect(page.getByText(/de juillet 2012 à juin 2024/)).toBeVisible();
  await expect(page.getByRole("link", { name: "Amendement n° CD48", exact: true })).toHaveAttribute("href", "https://www.assemblee-nationale.fr/dyn/15/amendements/0155/CION-DVP/CD48");
  await expect(page.getByText(/Déposé le 22 septembre 2017/)).toBeVisible();
  await fitsTheScreen(page);
  await page.getByRole("link", { name: "Pièce : Amendement n° CD48" }).click();
  await expect(page.getByText(/^[0-9a-f]{64}$/)).toBeVisible();
  await page.goto("/methode#sources");
  await expect(page.getByRole("heading", { name: "L’activité des parlementaires, depuis quand ?" })).toBeVisible();
  await expect(page.getByText(/^Depuis octobre 2011\. Avant juin 2022, .* sans les propos des ministres/)).toBeVisible();
});

test("les amendements d'une députée, filtrés, avec leur page officielle", async ({ page }) => {
  await search(page, "voynet", /Dominique Voynet/);
  await page.getByRole("navigation", { name: "Rubriques de la fiche" }).getByRole("link", { name: "Amendements" }).click();
  await expect(page.getByRole("link", { name: "Amendement n° CE198", exact: true })).toHaveAttribute("href", "https://www.assemblee-nationale.fr/dyn/17/amendements/0772/CION-ECO/CE198");
  await expect(page.getByRole("link", { name: "Déposés (1)" })).toHaveAttribute("aria-current", "page");
  await page.getByRole("link", { name: "Pièce : Amendement n° CE198" }).click();
  await expect(page.getByText(/^Amendement n° CE198 \(/)).toBeVisible();
  await expect(page.getByText(/^[0-9a-f]{64}$/)).toBeVisible();
  await page.goBack();
  await page.getByRole("combobox", { name: "Sort" }).selectOption("Rejeté");
  await page.getByRole("button", { name: "Filtrer" }).click();
  await expect(page.getByRole("link", { name: "Déposés (0)" })).toBeVisible();
  await page.getByRole("combobox", { name: "Sort" }).selectOption("Adopté");
  await page.getByRole("button", { name: "Filtrer" }).click();
  await expect(page.getByRole("link", { name: "Déposés (1)" })).toBeVisible();
  await expect(page.getByText(/Adopté le \d/)).toBeVisible();
  await page.getByLabel("De", { exact: true }).fill("2026");
  await page.getByRole("button", { name: "Filtrer" }).click();
  await expect(page.getByRole("link", { name: "Déposés (0)" })).toBeVisible();
  await expect(page.getByText(/^[0-9a-f]{64}$/).first()).toBeVisible();
  await fitsTheScreen(page);
});

test("un sénateur a les mêmes onglets qu'un député", async ({ page }) => {
  await search(page, "retailleau", /Bruno Retailleau/i);
  const tabs = page.getByRole("navigation", { name: "Rubriques de la fiche" });
  await tabs.getByRole("link", { name: "Votes" }).click();
  await expect(page.getByRole("link", { name: /Scrutin officiel/ }).first()).toHaveAttribute("href", /^https:\/\/www\.senat\.fr\/scrutin-public\//);
  await tabs.getByRole("link", { name: "Amendements" }).click();
  await expect(page.getByText("Au Sénat, depuis 2001.")).toBeVisible();
  await expect(page.getByRole("link", { name: "Amendement n° 194", exact: true })).toHaveAttribute("href", "https://www.senat.fr/amendements/2008-2009/145/Amdt_194.html");
});

test("les intérêts déclarés d'une personne ont leur onglet et leur pièce", async ({ page }) => {
  await search(page, "larcher", /G.rard Larcher/i);
  await page.getByRole("navigation", { name: "Rubriques de la fiche" }).getByRole("link", { name: "Intérêts déclarés" }).click();
  await expect(page.getByRole("heading", { level: 2, name: /Activités et fonctions|Participations/ }).first()).toBeVisible();
  const step = page.locator("details").filter({ hasText: "Déclaration à la HATVP" }).first();
  await step.locator("summary").click();
  await expect(step.locator('a[href^="https://www.hatvp.fr/"]').first()).toBeVisible();
  await fitsTheScreen(page);
});

test("voir le lobbying déclaré par un organisme et celui mené pour lui", async ({ page }) => {
  await search(page, "engie", /^ENGIE$/i);
  const section = page.getByRole("region", { name: "Lobbying" });
  await expect(section.getByText("Aucune personne n’est nommée dans le répertoire.").first()).toBeHidden();
  await section.getByText("Détail").first().click();
  await expect(section.getByText("Aucune personne n’est nommée dans le répertoire.").first()).toBeVisible();
  await expect(section.getByRole("table", { name: "Par année de début d’exercice" }).first()).toBeVisible();
  await section.getByRole("link", { name: "Voir toutes les actions menées pour cet organisme" }).click();
  await expect(page.getByRole("link", { name: "Menées pour cet organisme (1)" })).toHaveAttribute("aria-current", "page");
  await expect(page.getByRole("link", { name: "FRANCE GAZ", exact: true })).toBeVisible();
  await fitsTheScreen(page);
  await page.getByRole("main").getByRole("link", { name: /^Pièce : / }).first().click();
  await expect(page.locator("blockquote")).toBeVisible();
  await expect(page.getByText(/^[0-9a-f]{64}$/)).toBeVisible();
});

test("les dépenses de lobbying d’un organisme, exercice par exercice", async ({ page }) => {
  await search(page, "engie", /^ENGIE$/i);
  const section = page.getByRole("region", { name: "Lobbying" });
  await expect(section.getByText(/^de 2 250 000 à 2 500 000 €/)).toHaveCount(2);
  await section.getByRole("link", { name: "Voir les 3 exercices" }).click();
  await expect(page.getByText("de 1 250 000 à 1 500 000 €, 7 personnes employées")).toBeVisible();
  await page.getByText(/^Sujets déclarés/).first().click();
  await expect(page.getByText(/, 1 action$/).first()).toBeVisible();
  await fitsTheScreen(page);
  await page.getByRole("link", { name: /^Pièce : exercice du/ }).first().click();
  await expect(page.locator("blockquote")).toContainText("Dépenses");
});

test("les clients d’un lobbyiste mènent à leur fiche", async ({ page }) => {
  await search(page, "france gaz", /^FRANCE GAZ$/i);
  const section = page.getByRole("region", { name: "Lobbying" });
  await section.getByText(/^Clients déclarés/).click();
  await section.getByRole("link", { name: /^ENGIE$/i }).first().click();
  await expect(page.getByRole("heading", { level: 1, name: /^ENGIE$/i })).toBeVisible();
});

test("voir les marchés passés et obtenus par un organisme", async ({ page }) => {
  // Les deux marchés figurent dans les fichiers de 2024 et de 2026 : ils ne comptent qu’une fois, dans leur dernière version.
  await search(page, "mairie du cannet", /cannet/i);
  const section = page.getByRole("region", { name: "Marchés publics" });
  await expect(section.getByRole("heading", { name: "Marchés passés : 2" })).toBeVisible();
  await expect(section.getByText("2 modifications")).toHaveCount(2);
  await search(page, "engie", /^ENGIE$/i);
  await expect(section.getByRole("table", { name: "Par année de notification" })).toBeVisible();
  await section.getByRole("link", { name: "Voir tous les marchés obtenus" }).click();
  await expect(page.getByRole("link", { name: "Obtenus (2)" })).toHaveAttribute("aria-current", "page");
  await expect(page.getByText("1 000 000 €")).toBeVisible();
  await fitsTheScreen(page);
  await page.getByRole("link", { name: /^Pièce : / }).first().click();
  await expect(page.locator("blockquote")).toContainText("Marché n°");
  await expect(page.getByRole("link", { name: /decp-20\d\d\.json$/ })).toBeVisible();
  await expect(page.getByText(/^[0-9a-f]{64}$/)).toBeVisible();
  await fitsTheScreen(page);
});

test("voir le mandat et la fonction exécutive d’une conseillère régionale", async ({ page }) => {
  await search(page, "pecresse", /p[ée]cresse/i);
  await expect(page.getByRole("heading", { name: "Conseiller régional" })).toHaveCount(1);
  await expect(page.getByRole("heading", { name: "Présidente de la Région" })).toBeVisible();
  await fitsTheScreen(page);
});

test("un dépôt de comptes confirme le nom d’un organisme à une date", async ({ page }) => {
  await search(page, "totalenergies", /^TOTALENERGIES SE$/i);
  const section = page.getByRole("region", { name: "Comptes déposés" });
  await expect(section.getByText("FONDATION D'ENTREPRISE TOTAL").first()).toBeVisible();
  await expect(section.getByRole("link", { name: /exercice clos le 31 décembre 2011/ })).toHaveAttribute("href", "https://www.journal-officiel.gouv.fr/pages/associations-detail-annonce/?q.id=id:542051180_31122011");
  await page.getByRole("main").getByRole("link", { name: /^Pièce : comptes clos le / }).first().click();
  await expect(page.locator("blockquote")).toBeVisible();
  await expect(page.getByText(/^[0-9a-f]{64}$/)).toBeVisible();
});

test("les fiches reliées à une personne, puis ce qu'elle partage avec une autre", async ({ page }) => {
  await search(page, "voynet", /Dominique Voynet/);
  await page.getByRole("link", { name: "Voir les fiches reliées" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Dominique Voynet" })).toBeVisible();
  const functions = page.getByRole("region", { name: "Mandat", exact: true });
  await expect(functions.getByRole("link", { name: /^Pièce : Assemblée nationale/ })).toHaveAttribute("href", /^\/preuves\//);
  await fitsTheScreen(page);
  // Un type choisi reste choisi d'une page à l'autre.
  await page.goto(`${page.url().split("?")[0]}?type=mandat&filtre=1`);
  await expect(functions.getByRole("link", { name: "En commun avec Assemblée nationale" })).toHaveAttribute("href", /type=mandat/);
  await functions.getByRole("link", { name: "En commun avec Assemblée nationale" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Dominique Voynet et Assemblée nationale" })).toBeVisible();
  await expect(page.getByRole("region", { name: "Liens directs" }).getByRole("link", { name: /^Pièce/ }).first()).toBeVisible();
  await expect(page.getByRole("heading", { name: /^Fiches reliées aux deux/ })).toBeVisible();
  await fitsTheScreen(page);
});

test("les personnes qui cumulent deux rôles, avec la pièce de chacun", async ({ page }) => {
  await page.goto("/");
  await page.getByRole("navigation", { name: "Navigation principale" }).getByRole("link", { name: "Croisements" }).click();
  await page.getByLabel("Premier rôle").selectOption("Votant (scrutin)");
  await page.getByLabel("Second rôle").selectOption("Mandat");
  await page.getByRole("button", { name: "Croiser" }).click();
  const results = page.getByRole("region", { name: "Résultats" });
  await expect(results.getByRole("link", { name: /^Pièce : .*Votant \(scrutin\)/ }).first()).toHaveAttribute("href", /^\/preuves\//);
  await fitsTheScreen(page);
  await results.getByRole("link", { name: /^Pièce : .*Mandat/ }).first().click();
  await expect(page.getByRole("heading", { level: 2, name: "Ce qu’elle atteste" })).toBeVisible();
});

test("partir d'une activité pour rejoindre une personne", async ({ page }) => {
  await search(page, "voynet", /Dominique Voynet/);
  await page.getByRole("navigation", { name: "Rubriques de la fiche" }).getByRole("link", { name: "Amendements" }).click();
  await page.getByRole("link", { name: "Pièce : Amendement n° CE198" }).click();
  await page.getByRole("link", { name: "Trouver le chemin vers une fiche" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Depuis Amendement n° CE198" })).toBeVisible();
  await page.getByRole("searchbox", { name: "Chercher l’autre fiche" }).fill("voynet");
  await page.getByRole("button", { name: "Chercher" }).click();
  await page.getByRole("region", { name: "Résultats" }).getByRole("link", { name: /Dominique Voynet/ }).click();
  await expect(page.locator("ol.path > li")).toHaveCount(1);
  await expect(page.getByText("Dominique Voynet : auteur")).toBeVisible();
  await fitsTheScreen(page);
});

test("trouver le chemin entre deux personnes, chaque étape avec sa période et sa pièce", async ({ page }) => {
  await search(page, "larcher", /G.rard Larcher/i);
  await page.getByRole("link", { name: "Trouver le chemin vers une autre fiche" }).click();
  await page.getByRole("searchbox", { name: "Chercher l’autre fiche" }).fill("voynet");
  await page.getByRole("button", { name: "Chercher" }).click();
  await page.getByRole("region", { name: "Résultats" }).getByRole("link", { name: /Dominique Voynet/ }).click();
  await expect(page.getByRole("heading", { level: 1, name: "De Gérard Larcher à Dominique Voynet" })).toBeVisible();
  const steps = page.locator("ol.path > li");
  await expect(steps).toHaveCount(4);
  for (const step of await steps.all()) await expect(step.getByRole("link", { name: /^Pièce/ }).first()).toHaveAttribute("href", /^\/preuves\//);
  await fitsTheScreen(page);
  // Un type décoché le reste. Avant leurs fonctions, il n'y a pas de chemin.
  await page.getByText("Types de lien").first().click();
  await page.getByRole("checkbox", { name: "Action de lobbying", exact: true }).uncheck();
  await expect(page.getByRole("checkbox", { name: "Participation financière" })).not.toBeChecked();
  await page.getByRole("button", { name: "Filtrer" }).click();
  await expect(steps).toHaveCount(4);
  await page.getByText("Types de lien").first().click();
  await expect(page.getByRole("checkbox", { name: "Action de lobbying", exact: true })).not.toBeChecked();
  for (const box of await page.getByRole("checkbox", { checked: true }).all().then((all) => all.reverse())) await box.uncheck();
  await page.getByRole("button", { name: "Filtrer" }).click();
  await expect(page.getByText(/^Aucun chemin en quatre liens au plus/)).toBeVisible();
  await page.goBack();
  await expect(steps).toHaveCount(4);
  await page.getByRole("spinbutton", { name: "À" }).fill("1960");
  await page.getByRole("button", { name: "Filtrer" }).click();
  await expect(page.getByText(/^Aucun chemin en quatre liens au plus/)).toBeVisible();
  await expect(page.getByText("Un lien sans date est écarté.")).toBeVisible();
  await page.goBack();
  await steps.first().getByRole("link", { name: /^Pièce/ }).first().click();
  await expect(page.getByRole("link", { name: /officiel/ }).first()).toBeVisible();
});

test("voir les collègues possibles d’une personne, avec leur période et leur pièce", async ({ page }) => {
  await search(page, "riallot", /Annie RIALLOT/i);
  await page.getByRole("link", { name: "Collègues possibles" }).click();
  const place = page.getByRole("region", { name: "Cour de justice de la République" });
  await expect(place.getByRole("link", { name: /Rémy HEITZ/i })).toBeVisible();
  await expect(place.getByText(/^En même temps, au moins (de|en) /).first()).toBeVisible();
  await fitsTheScreen(page);
  await place.getByRole("link", { name: /^Pièce/ }).first().click();
  await expect(page).toHaveURL(/\/preuves\//);
});

test("voir les administrations placées sous l’autorité d’un ministre, avec le décret", async ({ page }) => {
  await search(page, "retailleau", /Bruno Retailleau/i);
  await page.getByRole("link", { name: /^Ministère de l.Intérieur$/i }).first().click();
  await expect(page.getByRole("heading", { name: /Administrations sous son autorité/ })).toBeVisible();
  await page.getByRole("link", { name: "Direction des Français à l'étranger et de l'administration consulaire", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Sous l’autorité de" })).toBeVisible();
  // Le décret ne donne que des noms : la fiche et la pièce le disent.
  await expect(page.getByText(/^Rattachement probable de Ministère de l.Intérieur/).first()).toBeVisible();
  await page.getByRole("link", { name: /^Décret publié le 11 octobre 2024/ }).click();
  await expect(page.getByText("est placé sous l’autorité de")).toBeVisible();
  await expect(page.getByText(/^Rattachement probable de Ministère de l.Intérieur/)).toBeVisible();
  await expect(page.getByRole("link", { name: /officiel/ }).first()).toHaveAttribute("href", /JORFARTI000050330230/);
  await fitsTheScreen(page);
});

test("voir les sujets dont un ministre est écarté, jusqu'au décret", async ({ page }) => {
  await search(page, "lecornu", /S[eé]bastien Lecornu/i);
  const recusals = page.getByRole("region", { name: "Sujets confiés à un autre ministre" });
  await expect(recusals.getByRole("listitem")).toHaveCount(2);
  const latest = recusals.getByRole("listitem").first();
  await expect(latest.getByText("Décret signé le 31 octobre 2025. Aucune abrogation connue.")).toBeVisible();
  await fitsTheScreen(page);
  await latest.getByRole("link", { name: /^Pièce/ }).click();
  await expect(page.getByText("parquet national financier").first()).toBeVisible();
});

test("lister les personnes passées par un cabinet et par le lobbying, avec leurs pièces", async ({ page }) => {
  await page.goto("/passages");
  await expect(page.getByRole("heading", { level: 1, name: "Passages entre public et privé" })).toBeVisible();
  await page.getByRole("link", { name: "Cabinet ou Parlement, et lobbying" }).click();
  const passage = page.getByRole("article").first();
  await expect(passage.getByText("Ordre inconnu")).toBeVisible();
  await expect(passage.locator("li")).toHaveCount(2);
  for (const episode of await passage.locator("li").all()) await expect(episode.getByRole("link", { name: /^Pièce/ }).first()).toHaveAttribute("href", /^\/preuves\//);
  await fitsTheScreen(page);
});

test("voir à quelles réunions une députée est présente, sans confondre avec ses votes", async ({ page }) => {
  await search(page, "voynet", /Dominique Voynet/i);
  await page.getByRole("link", { name: "Présences" }).click();
  await expect(page.getByRole("heading", { level: 2, name: "Présences aux réunions" })).toBeVisible();
  await expect(page.getByText("1 présent, 0 excusé, 1 absent")).toBeVisible();
  // La troisième réunion a eu lieu sans liste publiée : elle compte, mais ne dit rien de la députée.
  await expect(page.getByRole("link", { name: "Commission des affaires sociales" }).first()).toBeVisible();
  await expect(page.getByText("ont tenu 3 réunions. La liste est publiée pour 2, soit 67 %.")).toBeVisible();
  await fitsTheScreen(page);
  await page.getByRole("listitem").filter({ hasText: "Absent" }).getByRole("link", { name: /^Pièce/ }).click();
  await expect(page.getByText("Dominique Voynet : absent.")).toBeVisible();
});

test("voir comment une eurodéputée a voté, le compte de tous les votants, et sa présence", async ({ page }) => {
  await search(page, "loiseau", /Nathalie Loiseau/i);
  await page.getByRole("link", { name: "Votes" }).click();
  await page.getByRole("link", { name: /viande bovine de haute qualité.*procédure d'approbation/ }).click();
  await expect(page.getByText("Tous les eurodéputés sont comptés. Seuls les élus de France sont nommés ici.")).toBeVisible();
  await expect(page.getByRole("heading", { level: 2, name: "Pour (457)" })).toBeVisible();
  await page.getByText("Voir les noms (1)").click();
  await expect(page.getByRole("link", { name: /Nathalie LOISEAU/i })).toBeVisible();
  await fitsTheScreen(page);
  await page.goBack();
  await page.getByRole("link", { name: "Présences" }).click();
  await expect(page.getByText("2 présent, 0 excusé, 0 absent")).toBeVisible();
});

test("ce qu'une eurodéputée a porté : rapports, interventions et question", async ({ page }) => {
  await search(page, "loiseau", /Nathalie LOISEAU/i);
  const tabs = page.getByRole("navigation", { name: "Rubriques de la fiche" });
  await tabs.getByRole("link", { name: "Travaux au Parlement européen" }).click();
  await expect(page.getByRole("link", { name: "Rapports (1)" })).toHaveAttribute("aria-current", "page");
  await expect(page.getByRole("link", { name: /relations politiques entre l’Union européenne et la Syrie/ }).first()).toHaveAttribute("href", "https://www.europarl.europa.eu/doceo/document/A-10-2026-0278_FR.html");
  await fitsTheScreen(page);
  await page.getByRole("link", { name: "Interventions (3)" }).click();
  await expect(page.getByRole("link", { name: /Escalade des frappes russes/ }).first()).toHaveAttribute("href", /CRE-10-2026-10-20-INT-2-00\d\d-0000_FR\.html$/);
  await tabs.getByRole("link", { name: "Questions" }).click();
  await expect(page.getByRole("heading", { name: "Questions aux institutions européennes" })).toBeVisible();
  await expect(page.getByText(/^Réponse le/)).toBeVisible();
  await fitsTheScreen(page);
});

test("ce qu'un élu a dit en séance : un extrait, et le lien vers le passage du compte rendu", async ({ page }) => {
  await search(page, "retailleau", /Bruno Retailleau/i);
  await page.getByRole("link", { name: "Interventions" }).click();
  await expect(page.getByRole("heading", { level: 2, name: "Interventions en séance (3)" })).toBeVisible();
  await expect(page.getByText(/à l’Assemblée depuis octobre 2011 .* Avant juin 2022, .* numéro officiel des ministres/)).toBeVisible();
  await expect(page.getByRole("link", { name: /^Situation à Mayotte/ })).toHaveAttribute("href", "https://www.assemblee-nationale.fr/dyn/17/comptes-rendus/seance/CRSANR5L17S2025O1N002#3513161");
  await expect(page.getByRole("link", { name: /^Expression des groupes sur la situation politique/ })).toHaveAttribute("href", "https://www.senat.fr/seances/s202407/s20240718/s20240718_mono.html#int31");
  await expect(page.getByText(/^…de mal-développement et aussi sur le plan sanitaire/)).toBeVisible();
  await page.getByLabel("Sujet").fill("mayotte");
  await page.getByRole("button", { name: "Filtrer" }).click();
  await expect(page.getByRole("heading", { level: 2, name: "Interventions en séance (1)" })).toBeVisible();
});

test("ce qu'une députée élue en 2017 a dit avant juin 2022, d'après le Journal officiel", async ({ page }) => {
  await search(page, "panot", /Mathilde Panot/i);
  await page.getByRole("link", { name: "Interventions" }).click();
  await expect(page.getByRole("link", { name: /^Mobilités/ })).toHaveAttribute("href", /^https:\/\/www\.assemblee-nationale\.fr\/15\/cri\/2018-2019\/2019027\d\.asp#\d+$/);
  await expect(page.getByText(/^Nous demandons la suppression de l’article/)).toBeVisible();
  await fitsTheScreen(page);
});

test("voir auprès de quel ministre un conseiller a travaillé, d'après sa signature", async ({ page }) => {
  await search(page, "chartier", /Owen CHARTIER/i);
  await expect(page.getByText(/^Auprès de/).first()).toBeVisible();
  await fitsTheScreen(page);
  await page.getByRole("link", { name: /Elisabeth Moreno/i }).first().click();
  await expect(page.getByRole("heading", { level: 1, name: /Elisabeth Moreno/i })).toBeVisible();
  await page.getByRole("link", { name: "Voir les fiches reliées" }).click();
  await expect(page.getByRole("link", { name: /Owen CHARTIER/i }).first()).toBeVisible();
});

test("voir une nomination annoncée au Conseil des ministres, sans décret relié", async ({ page }) => {
  await search(page, "gwenola chambon", /Gwenola CHAMBON/i);
  await expect(page.getByText("Annoncée", { exact: true }).first()).toBeVisible();
  await expect(page.getByText(/Philharmonie de Paris/).first()).toBeVisible();
  await fitsTheScreen(page);
  const step = page.locator("details").filter({ hasText: "Conseil des ministres" }).first();
  await step.locator("summary").click();
  await step.getByRole("link", { name: "Détail de la pièce" }).first().click();
  await expect(page.getByRole("link", { name: "Page officielle" })).toHaveAttribute("href", /elysee\.fr\/emmanuel-macron\/2026\/12\/17\//);
});

test("un poste connu par une seule délégation de signature est signalé, sans date de début", async ({ page }) => {
  await search(page, "camille tubiana", /Camille Tubiana/i);
  const post = page.locator("li").filter({ has: page.getByRole("heading", { name: "Directrice du cabinet", exact: true }) });
  await expect(post.getByText("Connu par une délégation de signature")).toBeVisible();
  await expect(post.getByText(/^Attestée le 25 juillet 2022/)).toBeVisible();
  await fitsTheScreen(page);
});

test("voir ce qu'un organisme déclare à Bruxelles, et avec quelle pièce", async ({ page }) => {
  await search(page, "engie", /^ENGIE/i);
  const section = page.getByRole("region", { name: "Lobbying à Bruxelles" });
  await expect(section.getByText("de 2 000 000 à 2 249 999 €")).toBeVisible();
  await expect(section.getByText("Entreprise ou groupe")).toBeVisible();
  await fitsTheScreen(page);
  await section.getByRole("link", { name: /^Pièce/ }).click();
  await expect(page.getByText(/inscrit sous le numéro 90947457424-20|inscrit sous le numéro 88317675703-01/).first()).toBeVisible();
});

test("voir qui un organisme a rencontré à la Commission européenne, et sur quel sujet", async ({ page }) => {
  await search(page, "engie", /^ENGIE/i);
  const section = page.getByRole("region", { name: "Rencontres à la Commission européenne" });
  await expect(section.getByRole("heading", { name: "State of play of Energy sector" })).toBeVisible();
  await fitsTheScreen(page);
  await section.getByRole("link", { name: "Stéphane Séjourné" }).first().click();
  await expect(page.getByRole("heading", { level: 1, name: "Stéphane Séjourné" })).toBeVisible();
  await expect(page.getByRole("region", { name: "Rencontres à la Commission européenne" }).getByRole("link", { name: /^ENGIE/i }).first()).toBeVisible();
});

test("un organisme absent de la dernière édition du registre européen est signalé, et ses rencontres restent", async ({ page }) => {
  await search(page, "qwant", /^QWANT/i);
  await expect(page.getByRole("region", { name: "Lobbying à Bruxelles" }).getByText("Vu pour la dernière fois au registre le 30 juin 2026.", { exact: false })).toBeVisible();
  const meetings = page.getByRole("region", { name: "Rencontres à la Commission européenne" });
  await expect(meetings.getByText("DuckDuckGo, Inc., Ecosia")).toBeVisible();
  await fitsTheScreen(page);
});

test("qui a rencontré le Président, à quelle heure et avec quelle pièce", async ({ page }) => {
  await search(page, "retailleau", /Bruno RETAILLEAU/i);
  const diary = page.getByRole("region", { name: "Agendas publics" });
  await expect(diary.getByRole("heading", { name: "Entretien avec Bruno Retailleau, ministre de l’Intérieur." })).toBeVisible();
  await expect(diary.getByText("21 octobre 2024, 10h00, Présidence de la République")).toBeVisible();
  await fitsTheScreen(page);
  await diary.getByRole("link", { name: /^Pièce/ }).first().click();
  await expect(page.locator('a[href="https://www.elysee.fr/agenda-octobre-2024"]').first()).toBeVisible();
});

test("les rencontres, auditions et actions de lobbying d'un organisme sur une même page datée", async ({ page }) => {
  await search(page, "engie", /^ENGIE/i);
  await page.getByRole("link", { name: "Voir rencontres, auditions et lobbying dans l’ordre des dates" }).click();
  await expect(page.getByText("Leur proximité ne prouve aucun lien entre eux.")).toBeVisible();
  await expect(page.getByText(/^Rencontre à la Commission européenne, 22 janvier 2025/)).toBeVisible();
  await expect(page.getByText(/^Action de lobbying déclarée, exercice du/).first()).toBeVisible();
  await expect(page.getByRole("link", { name: /^Pièce/ }).first()).toBeVisible();
  await fitsTheScreen(page);
});

test("passer d'une filiale à sa société mère, avec la date et la pièce", async ({ page }) => {
  await search(page, "totalenergies petrochemicals", /PETROCHEMICALS/i);
  const links = page.getByRole("complementary", { name: "Organisation" });
  await expect(links.getByRole("heading", { name: "Société mère" })).toBeVisible();
  await links.getByRole("link", { name: "Pièce : TotalEnergies SE" }).click();
  await expect(page.getByText("a ses comptes consolidés par")).toBeVisible();
  await expect(page.locator('a[href="https://search.gleif.org/#/record/529900V5RP61YY24YV05"]').first()).toBeVisible();
  await page.goBack();
  await links.getByRole("link", { name: /^TotalEnergies SE$/i }).click();
  await expect(links.getByRole("heading", { name: "Filiales connues ici (1)" })).toBeVisible();
  await fitsTheScreen(page);
});

test("qui une commission de l'Assemblée a entendu : la personne, l'organisme représenté et le compte rendu", async ({ page }) => {
  await search(page, "lecornu", /S[ée]bastien LECORNU/i);
  const heard = page.getByRole("region", { name: "Auditions à l’Assemblée nationale" });
  await expect(heard).toContainText("9 avril 2025");
  await expect(heard).toContainText("Au titre de : ministre des Armées");
  await search(page, "pouyanne", /Patrick POUYANN[ÉE]/i);
  await heard.getByRole("link", { name: /^TotalEnergies( SE)?$/i }).click();
  await expect(page.getByRole("heading", { level: 1, name: /^TotalEnergies/i })).toBeVisible();
  await expect(heard).toContainText("Personnes entendues : Patrick POUYANNE (président-directeur général de TotalEnergies)");
  await fitsTheScreen(page);
  await heard.getByRole("link", { name: /^Pièce/ }).click();
  await expect(page.locator('a[href="https://www.assemblee-nationale.fr/dyn/opendata/CRCANR5L17S2026PO59048N110.html"]').first()).toBeVisible();
});
