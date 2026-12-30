import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";

const detail = (page: Page) => page.getByRole("complementary", { name: "Fiche choisie" });
const nodes = (page: Page) => page.locator(".explorer .node");

async function start(page: Page, query = "larcher", name = /G.rard Larcher/i) {
  await page.goto("/");
  await page.getByRole("link", { name: "Explorer", exact: true }).click();
  await page.getByRole("searchbox", { name: "Chercher une fiche de départ" }).fill(query);
  await page.getByRole("button", { name: "Chercher" }).click();
  await page.getByRole("region", { name: "Résultats" }).getByRole("link", { name }).first().click();
  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
  await expect(nodes(page).first()).toBeVisible();
}

test("ouvrir deux fiches de suite dans le graphe, puis la pièce d’un lien", async ({ page }) => {
  await start(page);
  // La fiche la plus proche d'un bord peut sortir d'un petit écran : tout voir d'abord.
  await page.getByRole("button", { name: "Tout voir" }).click();
  await page.getByRole("button", { name: "Sénat, organisme", exact: true }).click();
  await expect(detail(page).getByRole("heading", { level: 2, name: "Sénat", exact: true })).toBeVisible();
  const before = await nodes(page).count();
  await detail(page).getByRole("link", { name: "Ouvrir ses liens" }).click();
  await expect(page).toHaveURL(/ouvert=/);
  await expect.poll(() => nodes(page).count()).toBeGreaterThan(before);
  // L'adresse suffit à retrouver le graphe, et le retour referme la fiche.
  const [address, after] = [page.url(), await nodes(page).count()];
  await page.reload();
  await expect(nodes(page)).toHaveCount(after);
  await page.goBack();
  await expect(nodes(page)).toHaveCount(before);
  await page.goto(address);
  await detail(page).getByRole("link", { name: /^Pièce/ }).first().click();
  await expect(page).toHaveURL(/\/preuves\//);
  await expect(page.getByRole("link", { name: /officiel/ }).first()).toBeVisible();
});

test("parcourir le graphe au clavier", async ({ page }) => {
  await start(page);
  // Un identifiant en majuscules, comme celui d'une ancienne fiche, est remplacé par l'actuel.
  const from = new URL(page.url()).searchParams.get("de")!;
  await page.goto(`/explorer?de=${from.toUpperCase()}`);
  await expect(page).toHaveURL(new RegExp(`de=${from}$`));
  const chosen = page.locator(".explorer .node[tabindex='0']");
  await expect(chosen).toHaveCount(1);
  await chosen.focus();
  const first = await chosen.getAttribute("data-id");
  for (const key of ["ArrowUp", "ArrowLeft", "ArrowRight", "ArrowDown"]) {
    await page.keyboard.press(key);
    if (await chosen.getAttribute("data-id") !== first) break;
  }
  await expect(page.locator(".explorer .node:focus")).toHaveAttribute("aria-pressed", "true");
  expect(await chosen.getAttribute("data-id")).not.toBe(first);
  await detail(page).getByRole("link", { name: "Ouvrir ses liens" }).focus();
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/ouvert=/);
  await detail(page).getByRole("link", { name: /^Pièce/ }).first().focus();
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/\/preuves\//);
});

test("filtrer le graphe et relier deux fiches", async ({ page }) => {
  await start(page);
  await page.getByRole("searchbox", { name: "Relier à une autre fiche" }).fill("voynet");
  await page.getByRole("button", { name: "Chercher" }).click();
  await page.getByRole("region", { name: "Résultats" }).getByRole("link", { name: /Dominique Voynet/ }).click();
  await expect(page).toHaveURL(/vers=/);
  await expect(page.getByRole("button", { name: "Dominique Voynet, personne", exact: true })).toBeAttached();
  await expect(page.locator(".explorer .edge.route")).toHaveCount(4);
  // La liste donne aussi les étapes du chemin que rien n'a encore ouvertes.
  await page.getByText("Le même graphe, en liste").click();
  await expect(page.getByRole("region", { name: "Suite du chemin" }).getByRole("listitem")).toHaveCount(3);
  await page.getByText("Le même graphe, en liste").click();
  const all = await nodes(page).count();
  await page.getByRole("link", { name: "Marchés et groupes" }).click();
  await expect(page).toHaveURL(/famille=argent/);
  await expect(page.getByText(/^Aucun chemin en quatre liens au plus/)).toBeVisible();
  expect(await nodes(page).count()).toBeLessThan(all);
  await page.getByRole("link", { name: "Tous les liens" }).click();
  await expect(nodes(page)).toHaveCount(all);
  await page.getByText("Choisir les années et les types de lien").click();
  await page.getByRole("spinbutton", { name: "À" }).fill("1960");
  await page.getByRole("button", { name: "Filtrer" }).click();
  await expect(nodes(page)).toHaveCount(1);
});

test("le graphe existe aussi en liste, sans défaut d’accessibilité connu", async ({ page }) => {
  await page.goto("/explorer");
  expect((await new AxeBuilder({ page }).analyze()).violations.map(({ id }) => id)).toEqual([]);
  await start(page);
  const linked = await nodes(page).count() - 1;
  await page.locator("details").evaluateAll((all) => all.forEach((one) => one.setAttribute("open", "")));
  await expect(page.getByRole("region", { name: /G.rard Larcher/i }).locator("ul.hierarchy > li")).toHaveCount(linked);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBe(0);
  expect((await new AxeBuilder({ page }).analyze()).violations.map(({ id, nodes: [one] }) => `${id} ${one.html.slice(0, 160)}`)).toEqual([]);
});

test("aller au graphe en un clic, depuis l’accueil et depuis chaque type de fiche", async ({ page }) => {
  await page.goto("/");
  await page.getByRole("link", { name: /: explorer ses liens$/ }).click();
  await expect(page).toHaveURL(/\/explorer\?de=/);
  await expect(nodes(page).nth(1)).toBeVisible();
  for (const [query, type] of [["larcher", "personne"], ["sénat", "organisme"]]) {
    await page.goto(`/recherche?${new URLSearchParams({ q: query, type })}`);
    await page.getByRole("region", { name: "Résultats" }).getByRole("link").first().click();
    await expect(page).toHaveURL(/\/(personnes|organisations)\//);
    const name = await page.getByRole("heading", { level: 1 }).textContent();
    await page.getByRole("link", { name: "Explorer ses liens" }).click();
    await expect(page).toHaveURL(/\/explorer\?de=/);
    await expect(page.getByRole("heading", { level: 1, name: name!, exact: true })).toBeVisible();
    await expect(nodes(page).nth(1)).toBeVisible();
  }
});

test("l’accueil mène à toutes les données", async ({ page }) => {
  await page.goto("/");
  await expect(page.getByText("Fonctions et relations datées")).toBeVisible();
  for (const [name, address] of [["Explorer", /\/explorer$/], ["Personnes", /type=personne/], ["Organismes", /type=organisme/], ["Passages", /\/passages/], ["Textes de loi", /\/textes/], ["Croisements", /\/croisements/]] as const)
    await expect(page.getByRole("region", { name: "Parcourir les données" }).getByRole("link", { name: new RegExp(`^${name}`) })).toHaveAttribute("href", address);
});

test("lire une carrière sur une frise, chaque période menant à sa fonction", async ({ page }) => {
  await page.goto("/recherche?q=larcher&type=personne");
  await page.getByRole("region", { name: "Résultats" }).getByRole("link", { name: /G.rard Larcher/i }).first().click();
  const career = page.getByRole("region", { name: "En un coup d’œil" });
  await expect(career).toBeVisible();
  await career.locator("details").evaluateAll((all) => all.forEach((one) => one.setAttribute("open", "")));
  // Chaque fonction de la fiche a sa barre, et chaque barre mène à sa fonction.
  const targets = await career.locator("a.bar").evaluateAll((bars) => bars.map((bar) => bar.getAttribute("href")!));
  expect(targets.length).toBeGreaterThan(1);
  expect(new Set(targets).size).toBe(await page.locator("[id^='e-']").count());
  for (const target of targets) await expect(page.locator(`[id="${target.slice(1)}"]`)).toHaveCount(1);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBe(0);
  await career.locator("a.bar").first().focus();
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/#e-/);
});

test("filtrer les passages depuis le diagramme, avec le même total", async ({ page }) => {
  await page.goto("/passages?sens=cabinet-lobbying");
  const flow = page.getByRole("region", { name: "Diagramme des passages" }).getByRole("link").first();
  const total = Number((await flow.getAttribute("aria-label") ?? await flow.textContent())!.match(/: (\d+)$/)![1]);
  await flow.focus();
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/[?&](type|organisme)=/);
  const [sure, unsure] = (await page.getByRole("status").textContent())!.match(/\d+/g)!.map(Number);
  expect(sure + unsure).toBe(total);
  expect((await new AxeBuilder({ page }).analyze()).violations.map(({ id, nodes: [one] }) => `${id} ${one.html.slice(0, 160)}`)).toEqual([]);
  await page.getByRole("link", { name: "Tous les types et tous les organismes" }).click();
  await expect(page).not.toHaveURL(/organisme=/);
});
