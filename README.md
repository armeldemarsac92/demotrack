# Demotrack

Demotrack retrouve qui a exercé quelle fonction publique en France, où et quand, avec quels employeurs privés, et ouvre la pièce qui l'atteste. Il ne lit que des données publiques sous licence ouverte.

Le but, l'architecture, les règles et l'ordre de travail sont dans [AGENTS.md](AGENTS.md). Les sources sont décrites dans [docs/sources.md](docs/sources.md).

## Démarrer

Il faut Docker avec le plugin Compose.

```sh
docker compose up --build -d
```

Le site répond sur [localhost:3000](http://localhost:3000) et l'API sur [localhost:5080/api/etat](http://localhost:5080/api/etat). Les ports ne sont ouverts que sur la machine.

Au premier démarrage, le site montre un petit jeu d'exemple : huit responsables publics et les pièces réelles qui les citent. Chercher « Lecornu » ou « Larcher » pour commencer. Rien n'est téléchargé auprès des sources.

## Lire les vraies données

```sh
docker compose down -v
echo 'DEMOTRACK_SAMPLE=' >> .env
docker compose up --build -d
docker compose logs -f application
```

`down -v` efface la base et les fichiers déjà collectés : le jeu d'exemple ne se mélange pas aux vraies données. La première collecte télécharge environ 4 Go et interroge aussi le répertoire des entreprises nom par nom : compter plusieurs heures. Ensuite, le calcul tourne chaque nuit à 3 h, heure de Paris, et ne relit que ce qui a changé. Les autres réglages sont dans [.env.example](.env.example).

## Commandes

À lancer avec `docker compose exec application dotnet Demotrack.dll …`

| Commande | Effet |
| --- | --- |
| `fetch [source]` | Collecte et lit une source, ou toutes. `fetch llm` relève les réponses du LLM et envoie les questions nouvelles. |
| `build` | Recalcule tout et publie, si les mesures sont bonnes. |
| `build précédent` | Remet en ligne la version précédente. |
| `build forcer <motif>` | Publie malgré une mesure insuffisante. |
| `withdraw <source> <clé> <motif>` | Retire tout de suite une ligne du site, et pour de bon. |
| `override <réunir\|séparer> <mention> <mention> <motif>` | Impose ou interdit un rapprochement au prochain calcul. |

## Développer

PostgreSQL 18, .NET 10 et Node.js 22.

```sh
export ConnectionStrings__Demotrack='Host=localhost;Username=postgres;Password=…;Database=demotrack'
export Demotrack__Sample=backend/Exemple
dotnet run --project backend -- serve

cd frontend && npm ci && npm run dev
```

Avant une PR : `dotnet test tests/Demotrack.Tests`, puis `npm run typecheck`, `npm run lint` et `npm run build` dans `frontend`. Les parcours au navigateur (`npm run parcours`, avec Chrome) se lancent sur le site démarré avec le jeu d'exemple.
