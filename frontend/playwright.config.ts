import { defineConfig, devices } from "@playwright/test";

// Les parcours se lancent sur le site démarré par « docker compose up », avec le jeu d'exemple.
export default defineConfig({
  testDir: "parcours",
  forbidOnly: true,
  use: { baseURL: process.env.DEMOTRACK_SITE_URL ?? "http://localhost:3000", channel: "chrome", locale: "fr-FR" },
  projects: [
    { name: "ordinateur", use: devices["Desktop Chrome"] },
    { name: "téléphone", use: devices["Pixel 7"] },
  ],
});
