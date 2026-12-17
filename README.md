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

### Préparer le schéma PostgreSQL

Configurer `ConnectionStrings__Demotrack` pour une base PostgreSQL de qualification, puis exécuter `dotnet run --project backend -- canonical migrate` depuis la racine. La commande applique les migrations d’ingestion, de messagerie et de connaissances. Elle peut être relancée sur la même base. Le démarrage habituel du site et du worker utilise encore la configuration ci-dessus.

### Lectures différées du Journal officiel sur PostgreSQL

Le worker PostgreSQL lance le suivi avec `dotnet run --project backend -- canonical worker`. L’import de stock se fait avec `dotnet run --project backend -- canonical import jorf stock`. Les éditions quotidiennes utilisent le traitement direct en priorité.

Pour activer les lots, vérifier que les droits couvrent aussi le dépôt de fichiers chez le fournisseur. Configurer le même projet et la même région (`Canonical__DocumentAnalysis__ProjectId` et `Canonical__DocumentAnalysis__Region`, `Europe` ou `Global`) pour l’import et le worker. Fournir `OPENAI_API_KEY` au worker via le gestionnaire de secrets. Chaque entrée de `Canonical__JorfReading__Authorizations` indique l’identifiant d’article `Id`, l’empreinte `Sha256` de l’archive, la référence du droit `Reference` et la `Destination` autorisée, SHA-256 en hexadécimal minuscule de la région, du caractère `:` et de l’identifiant de projet concaténés en UTF-8. Seul `MayPublish=true` permet de diffuser les apports vérifiés. Activer `Canonical__JorfResponses__BatchStock=true` sur les deux processus. Le worker suit les lots lorsque `Canonical__Enrichment__Enabled` est actif (par défaut), indépendamment du calendrier des collectes.

Les réservations partagent le plafond quotidien de 10 USD, heure de Paris. Après interruption, redémarrer le worker avec le même projet et la même région. Il retrouve les fichiers et demandes par leurs références, règle les réponses reçues et supprime les fichiers distants. Une ligne au sort incertain conserve sa provision. Pour revenir au direct, désactiver `BatchStock` et maintenir le suivi jusqu’au règlement et au nettoyage. Contrôler les phases dans `knowledge.document_analysis_remote_batch` et les provisions dans `knowledge.document_analysis_daily_budget`. Ne jamais relancer manuellement une demande dont l’exécution est incertaine.

## Synchronisation quotidienne

Compose lance le service `worker` avec la même image que l’API. Les échéances Neo4j permettent de rattraper les contrôles manqués au redémarrage. Deux groupes de sources peuvent être traités en parallèle. Les contrôles quotidiens démarrent à 05 h UTC par défaut. Le rattrapage des stocks JORF et les contrôles Wikidata ont une échéance hebdomadaire. La projection d’organisations déclenche des vérifications de SIREN attestés. Les notices biographiques font l’objet d’un contrôle périodique et sont aussi recherchées après la publication d’un nouveau référentiel sénatorial. Les pièces CADA sont importées à réception. Le RNE requiert un accès INPI.

```sh
docker compose logs worker
docker compose run --rm --no-deps backend sync
```

`DEMOTRACK_SYNC_HOUR_UTC` règle l’heure. Une surcharge `Sync__CadenceDays__<source>` règle la fréquence d’une source. `DEMOTRACK_SYNC_ON_START=true` déclenche aussi un contrôle au démarrage du worker. `DEMOTRACK_SYNC_ENABLED=false` désactive les collectes automatiques. Le relais d’outbox et la projection continuent à traiter les observations déjà validées. Les résultats des derniers contrôles et les prochaines échéances sont consultables sur `/api/data-freshness`.

Pour le JORF, charger d’abord le dernier stock officiel, puis indiquer un fichier quotidien du répertoire DILA.

```sh
docker compose exec backend dotnet Demotrack.dll import jorf stock
docker compose exec backend dotnet Demotrack.dll import jorf JORF_20261205-212714.tar.gz
docker compose exec backend dotnet Demotrack.dll import jorf stock:2025
docker compose exec backend dotnet Demotrack.dll import jorf stock:1990-2026
```

Le stock du 8 novembre 2026 représente 1,75 Go. `stock` sélectionne les trente jours précédant l’archive. `stock:AAAA` et `stock:AAAA-AAAA` sélectionnent une année ou une plage en un téléchargement et un parcours du stock. Une plage qui couvre les trente derniers jours peut servir de stock de départ aux incréments. Le job historique vérifie chaque semaine si un nouveau stock couvre une période supplémentaire.

## Imports complémentaires

```sh
docker compose exec backend dotnet Demotrack.dll import biographies
docker compose exec backend dotnet Demotrack.dll import ecologie-biographies
docker compose exec backend dotnet Demotrack.dll import bercy-biographies
docker compose exec backend dotnet Demotrack.dll import assemblee
docker compose exec backend dotnet Demotrack.dll import assemblee-archives
docker compose exec backend dotnet Demotrack.dll import assemblee-votes
docker compose exec backend dotnet Demotrack.dll import assemblee-amendments
docker compose exec backend dotnet Demotrack.dll import senat
docker compose exec backend dotnet Demotrack.dll import senat-votes
docker compose exec backend dotnet Demotrack.dll import senat-amendments
docker compose exec backend dotnet Demotrack.dll import lobbying
docker compose exec backend dotnet Demotrack.dll import decp 2026-12
docker compose exec backend dotnet Demotrack.dll import decp 2022
docker compose exec backend dotnet Demotrack.dll import ethics
docker compose exec backend dotnet Demotrack.dll import recusals
docker compose exec backend dotnet Demotrack.dll import recusals-stock
docker compose exec backend dotnet Demotrack.dll verify recusals-archives
```

Importer les acteurs avant leurs votes et amendements. Les contrôles par SIREN portent sur des identifiants déjà attestés dans les sources. Les documents de revue CADA, Wikidata et RNE sont traités par les commandes décrites dans les [procédures d’exploitation](docs/exploitation.md). Les mentions AGAS du Sénat ont une [procédure de qualification interne](docs/senat-agas.md).

L’import des déports lit l’export XML du Premier ministre. L’import du stock joint les articles originaux du JORF aux décrets recensés dans le registre. La commande `verify recusals-archives` vérifie les articles sélectionnés et affiche leurs références.

Le connecteur de biographies du ministère de la Transition écologique découvre les notices depuis l’index des ministres. Il publie les fonctions et périodes étayées par les notices. [Périmètre des sources et qualification](docs/qualite-carrieres.md)

La salle de presse de Bercy fournit un flux RSS de nominations. L’import extrait les prises de fonctions publiques confirmées par le titre et le communiqué. [Périmètre du flux et qualification](docs/qualite-carrieres.md#communiqués-de-nomination-de-bercy)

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
