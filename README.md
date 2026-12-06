# Demotrack

Demotrack permet de parcourir l’organisation de l’État français et de retrouver le document qui établit chaque fonction publiée. Le référentiel DILA fournit une photographie des services et des fonctions qui y sont observées. Les dates de début et de fin sont affichées seulement lorsqu’un document les établit.

## Démarrer en local

Docker avec le plugin Compose est nécessaire. Copier `.env.example` dans `.env` et définir les deux mots de passe locaux `NEO4J_PASSWORD` et `RABBITMQ_PASSWORD`.

```sh
docker compose up --build -d --wait
docker compose exec backend dotnet Demotrack.dll import dila
docker compose exec backend dotnet Demotrack.dll import hatvp
```

Le site est accessible sur [localhost:3000](http://localhost:3000), l’API sur [localhost:5080](http://localhost:5080) et sa description OpenAPI sur [localhost:5080/openapi/v1.json](http://localhost:5080/openapi/v1.json). Les ports exposés restent attachés à la boucle locale.

Le premier import DILA télécharge et valide l’archive officielle. Le worker publie ensuite la photographie validée en passant par l’outbox Neo4j et RabbitMQ. La page Sources et méthode distingue la version validée de celle que les visiteurs peuvent consulter.

L’import HATVP publie des fonctions déclarées et leurs références. Pour vérifier l’identité juridique d’un organisme dont une source active fournit le SIREN, lancer `docker compose exec backend dotnet Demotrack.dll import entreprises <SIREN>`. Le SIREN doit être attesté par une source active.

## Synchronisation quotidienne

Compose lance le service `worker` avec la même image que l’API. Il contrôle les sources à 05 h UTC par défaut et peut exécuter deux traitements indépendants en parallèle. Il compare les validateurs HTTP disponibles, traite les archives JORF manquantes depuis le stock et vérifie les éditions DECP déjà importées ainsi que le mois le plus récent publié. Le référentiel juridique est actualisé pour les SIREN déjà enrichis. Les pièces CADA restent importées manuellement. Le RNE est isolé derrière l’accès INPI configuré.

```sh
docker compose logs worker
docker compose run --rm --no-deps backend sync
```

`DEMOTRACK_SYNC_HOUR_UTC` règle l’heure. `DEMOTRACK_SYNC_ON_START=true` déclenche aussi un contrôle au démarrage du worker. `DEMOTRACK_SYNC_ENABLED=false` désactive le cycle automatique. Les résultats des derniers contrôles sont consultables sur la page Sources et méthode et sur `/api/data-freshness`.

Pour le JORF, charger d’abord le dernier stock officiel, puis indiquer un fichier quotidien du répertoire DILA.

```sh
docker compose exec backend dotnet Demotrack.dll import jorf stock
docker compose exec backend dotnet Demotrack.dll import jorf JORF_20261205-212714.tar.gz
docker compose exec backend dotnet Demotrack.dll import jorf stock:2025
```

Le stock représente environ 1,6 Go au 8 novembre 2026. Par défaut, le connecteur retient les mesures nominatives reconnues dans les trente jours précédant l’archive. `stock:AAAA` cible une année complète depuis 1990 et nécessite une lecture intégrale du stock.

## Imports complémentaires

```sh
docker compose exec backend dotnet Demotrack.dll import biographies
docker compose exec backend dotnet Demotrack.dll import assemblee
docker compose exec backend dotnet Demotrack.dll import assemblee-votes
docker compose exec backend dotnet Demotrack.dll import assemblee-amendments
docker compose exec backend dotnet Demotrack.dll import senat
docker compose exec backend dotnet Demotrack.dll import senat-votes
docker compose exec backend dotnet Demotrack.dll import senat-amendments
docker compose exec backend dotnet Demotrack.dll import lobbying
docker compose exec backend dotnet Demotrack.dll import decp 2026-12
docker compose exec backend dotnet Demotrack.dll import ethics
docker compose exec backend dotnet Demotrack.dll import recusals
```

Importer les acteurs avant leurs votes et amendements. Les contrôles par SIREN portent sur des identifiants déjà attestés dans les sources. Les documents de revue CADA, Wikidata et RNE sont traités par les commandes décrites dans les [procédures d’exploitation](docs/exploitation.md).

```sh
docker compose logs backend
docker compose stop
```

Le volume Compose `neo4j-data` conserve le graphe lors de l’arrêt.

## Exploitation et couverture

- [Architecture et modèle du graphe](docs/architecture.md)
- [Synchronisation événementielle et reprise de l’outbox](docs/architecture-evenementielle.md)
- [Sources et limites](docs/sources.md)
- [Qualité des imports réels](docs/qualite.md)
- [Observabilité, rectification et retrait](docs/exploitation.md)
- [Plan d’implémentation](docs/superpowers/plans/2026-12-06-demotrack.md)

Le déploiement public est soumis à la validation du cadre juridique et des modalités d’exercice des droits. Cette configuration sert à la qualification locale.
