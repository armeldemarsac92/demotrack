# Demotrack

Demotrack permet de rechercher des personnes et organisations de la vie publique française, de parcourir leurs fonctions et relations documentées, et de retrouver les preuves qui les établissent. Les dates de début et de fin sont affichées avec la précision que fournit la source.

## Démarrer en local

Copier `.env.example` dans `.env` et définir les mots de passe locaux `POSTGRES_PASSWORD` et `RABBITMQ_PASSWORD`. Docker Compose lance PostgreSQL, RabbitMQ, l’API, le worker et le site Next.js. L’API et le worker appliquent les migrations PostgreSQL au démarrage.

```sh
docker compose up --build -d
docker compose exec backend dotnet Demotrack.dll collection-status
```

Le site est accessible sur [localhost:3000](http://localhost:3000), l’API sur [localhost:5080](http://localhost:5080) et sa description sur [localhost:5080/openapi/v1.json](http://localhost:5080/openapi/v1.json). Les ports exposés restent attachés à la boucle locale. Le volume `postgres-data` conserve les données lors de l’arrêt.

Le worker vérifie les sources programmées et publie les éditions validées via PostgreSQL et RabbitMQ. La page Sources et méthode distingue les dernières éditions acceptées de celles que les visiteurs peuvent consulter. `DEMOTRACK_CANONICAL_COLLECTION=false` désactive les collectes programmées. `DEMOTRACK_CANONICAL_ENRICHMENT=false` désactive les vérifications automatiques complémentaires.

Le worker analyse les décisions institutionnelles, les délégations de signature et les maintiens en détachement du JORF dans la file documentaire. Configurez `OPENAI_API_KEY`, `Canonical__MobilityReadingPilot__ProjectId` et `Canonical__MobilityReadingPilot__Region` avec la région du projet (`Europe` ou `Global`). Les analyses sans accès à OpenAI ou reportées par le budget commun de 10 USD par jour restent en file. Pour les imports JORF manuels sous Compose, utilisez `docker compose exec worker dotnet Demotrack.dll import jorf auto`.

`Canonical__JorfResponses__BatchStock=true` regroupe les nouvelles analyses de délégations de signature du stock JORF. Les éditions quotidiennes utilisent Responses directement. Le worker suit les lots déjà engagés avec le projet OpenAI qui les a soumis.

La collecte `bercy-biographies` utilise la file documentaire. Les autorisations sont définies sous `Canonical:BercyReading:Authorizations`, avec l’identifiant numérique du communiqué comme clé. Son entrée contient `ApprovedSha256`, l’empreinte de l’item RSS, et `TransferAuthorization`, la référence de l’autorisation couvrant le titre, les extraits choisis et les faits publics utilisés pour la continuité. `Passages` contient des objets avec `Paragraph`, le numéro du paragraphe d’origine, et `From` et `To`, les bornes UTF‑16 du fragment dans le texte collecté, début inclus et fin exclue. Une édition avec un communiqué admissible en attente d’autorisation laisse l’édition publiée active. Une réponse inexploitable reste dans le journal d’analyse et conserve l’édition précédente. Une nouvelle capture ou autorisation peut produire une nouvelle demande. Les réponses compatibles des autres communiqués restent réutilisables.

## Collectes manuelles

```sh
docker compose exec backend dotnet Demotrack.dll import dila
docker compose exec backend dotnet Demotrack.dll import hatvp
docker compose exec backend dotnet Demotrack.dll import assemblee
docker compose exec backend dotnet Demotrack.dll import assemblee-votes
docker compose exec backend dotnet Demotrack.dll import lobbying
docker compose exec backend dotnet Demotrack.dll import decp 2026-12
```

Importer les acteurs de chaque chambre avant leurs votes et amendements. Pour le JORF, `import jorf auto` vérifie le dernier stock officiel puis traite les archives quotidiennes manquantes disponibles. Les commandes `import jorf stock:2025` et `import jorf stock:1990-2026` chargent une année ou une plage historique. `import entreprises <SIREN>` vérifie un identifiant attesté par une source active.

## Exploitation et qualification

- [Architecture PostgreSQL, sources et essais réalisés](docs/refonte-postgresql.md)
- [Collectes, reprises, rectification et retrait](docs/exploitation.md)
- [Périmètre des données AGAS du Sénat](docs/senat-agas.md)
