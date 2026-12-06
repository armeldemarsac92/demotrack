# Demotrack

Demotrack permet de parcourir l’organisation de l’État français et de retrouver le document qui établit chaque fonction publiée. Le référentiel DILA fournit une photographie des services et des fonctions qui y sont observées. Les dates de début et de fin sont affichées seulement lorsqu’un document les établit.

## Démarrer en local

Docker avec le plugin Compose est nécessaire. Copier `.env.example` dans `.env` et y définir un mot de passe Neo4j propre à ce projet.

```sh
docker compose up --build -d --wait
docker compose exec backend dotnet Demotrack.dll import dila
docker compose exec backend dotnet Demotrack.dll import hatvp
```

Le site est accessible sur [localhost:3000](http://localhost:3000), l’API sur [localhost:5080](http://localhost:5080) et sa description OpenAPI sur [localhost:5080/openapi/v1.json](http://localhost:5080/openapi/v1.json). Les ports exposés restent attachés à la boucle locale.

Le premier import télécharge l’archive officielle DILA et attend la validation du lot complet avant de publier les services, fonctions et relations hiérarchiques. Pour lancer un import au démarrage puis toutes les 24 heures, définir `DEMOTRACK_DILA_SCHEDULE=true` dans `.env` et recréer le service backend.

L’import HATVP publie des fonctions déclarées et leurs références. `DEMOTRACK_HATVP_SCHEDULE=true` active son import quotidien. Pour vérifier l’identité juridique d’un organisme dont une source active fournit le SIREN, lancer `docker compose exec backend dotnet Demotrack.dll import entreprises <SIREN>`. La recherche d’un SIREN absent des sources actives est refusée.

Pour le JORF, charger d’abord le dernier stock officiel, puis indiquer un fichier quotidien du répertoire DILA.

```sh
docker compose exec backend dotnet Demotrack.dll import jorf stock
docker compose exec backend dotnet Demotrack.dll import jorf JORF_20261205-212714.tar.gz
```

Le stock représente environ 1,6 Go au 8 novembre 2026. La qualification porte sur les mesures nominatives reconnues dans les trente jours précédant chaque archive. L’import complet du stock ne publie pas tout son historique.

```sh
docker compose logs backend
docker compose stop
```

Le volume Compose `neo4j-data` conserve le graphe lors de l’arrêt.

## Exploitation et couverture

- [Architecture et modèle du graphe](docs/architecture.md)
- [Sources et limites](docs/sources.md)
- [Qualité des imports réels](docs/qualite.md)
- [Observabilité, rectification et retrait](docs/exploitation.md)
- [Plan d’implémentation](docs/superpowers/plans/2026-12-06-demotrack.md)

Le déploiement public est soumis à la validation du cadre juridique et des modalités d’exercice des droits. Cette configuration sert à la qualification locale.
