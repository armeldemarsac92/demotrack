import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Locator, type Page } from "@playwright/test";

// Les mêmes parcours sans souris, puis un contrôle automatique de chaque type de page.

// Avance avec la touche Tabulation jusqu'à la cible. Chaque arrêt doit être visible à l'écran et montrer où l'on est.
async function tabTo(page: Page, target: Locator) {
  for (let step = 0; step < 400; step++) {
    await page.keyboard.press("Tab");
    const stop = page.locator(":focus");
    await expect(stop).toBeInViewport();
    expect(await stop.evaluate((element) => {
      const marked = element.matches("input[type=search]") ? element.parentElement! : element;
      return getComputedStyle(marked).outlineStyle;
    }), await stop.evaluate((element) => element.outerHTML.slice(0, 200))).not.toBe("none");
    if (await target.evaluate((element) => element === document.activeElement)) return;
  }
  throw new Error("Cible jamais atteinte au clavier.");
}

async function open(page: Page, target: Locator) {
  await tabTo(page, target);
  await page.keyboard.press("Enter");
}

async function search(page: Page, query: string, name: RegExp) {
  await page.goto("/");
  await open(page, page.getByRole("link", { name: "Aller au contenu" }));
  await tabTo(page, page.getByRole("searchbox"));
  await page.keyboard.type(query);
  await page.keyboard.press("Enter");
  await expect(page).toHaveTitle(new RegExp(query, "i"));
  await open(page, page.getByRole("region", { name: "Résultats" }).getByRole("link").filter({ has: page.getByText(name) }).first());
  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
}

test("une personne et sa pièce, au clavier", async ({ page }) => {
  await search(page, "retailleau", /Bruno Retailleau/i);
  const step = page.locator("details").filter({ hasText: "Journal officiel" }).first();
  await open(page, step.locator("summary"));
  await expect(step).toHaveAttribute("open");
  await open(page, step.getByRole("link", { name: /^Détail de la pièce/ }).first());
  await expect(page).toHaveURL(/\/preuves\//);
  await tabTo(page, page.getByRole("link", { name: /^(Page|Fichier) officiel/ }));
});

test("un organisme, puis une personne qui y a exercé, au clavier", async ({ page }) => {
  await search(page, "sénat", /^Sénat$/);
  await open(page, page.getByRole("link", { name: /Gérard Larcher/i }).first());
  await expect(page.getByRole("heading", { level: 1, name: /Gérard Larcher/i })).toBeVisible();
});

test("les filtres de la recherche, au clavier", async ({ page }) => {
  await page.goto("/recherche?q=lecornu");
  await tabTo(page, page.getByRole("combobox", { name: "Afficher" }));
  await page.keyboard.type("Organismes");
  await tabTo(page, page.getByRole("spinbutton", { name: "En fonction à partir de" }));
  await page.keyboard.type("2017");
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/type=organisme&de=2017/);
});

test("aucun défaut connu du contrôle automatique", async ({ page }) => {
  const visit = async (address: string) => {
    await page.goto(address);
    await page.locator("details").evaluateAll((all) => all.forEach((one) => one.setAttribute("open", "")));
    const { violations } = await new AxeBuilder({ page }).analyze();
    expect.soft(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth), address).toBe(0);
    expect.soft(violations.map((v) => `${address} · ${v.id} · ${v.nodes.length} · ${v.nodes[0].html.slice(0, 160)}`)).toEqual([]);
  };
  for (const address of ["/", "/recherche", "/recherche?q=lecornu", "/recherche?q=zzzz", "/methode", "/accessibilite", "/inconnue"]) await visit(address);
  await page.goto("/recherche?q=retailleau");
  const person = await page.getByRole("region", { name: "Résultats" }).getByRole("link").first().getAttribute("href");
  await visit(person!);
  await visit((await page.locator('a[href^="/preuves/"]').first().getAttribute("href"))!);
  await page.goto("/recherche?q=sénat&type=organisme");
  await visit((await page.getByRole("region", { name: "Résultats" }).getByRole("link").first().getAttribute("href"))!);
});
