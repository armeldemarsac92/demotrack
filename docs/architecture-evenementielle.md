# Synchronisation événementielle

PizzaBrain a été examiné sur main au commit `9608bdfe0b44`. Demotrack reprend la séparation des observations, des événements durables, de l’outbox et des projections. Le code de PizzaBrain conserve les reprises de backfill en base et tient une partie des délais de polling en mémoire. Demotrack rend aussi persistantes les échéances des sources. Les écritures et les verrous transactionnels sont mis en œuvre dans Neo4j. [Architecture PizzaBrain](https://github.com/armeldemarsac92/PizzaBrain/blob/9608bdfe0b4435bcf0e2494a671b7ca51ed3b147/docs/architecture_event_driven.md)

## DILA, premier flux vertical

1. Le connecteur télécharge et vérifie l’export officiel. La réconciliation vérifie la date et la couverture par rapport à la dernière version validée.
2. L’import conserve les observations normalisées et leurs preuves dans le graphe existant, avec les clés de photographie. Les observations préparées restent hors de la version courante.
3. Une transaction Neo4j clôt l’import, avance la dernière version acceptée et écrit ensemble l’événement `SourceSnapshotValidated` et son entrée d’outbox. Le journal conserve la séquence DILA, la référence de l’export, l’import, l’horodatage d’observation et les versions de contrat et de règle. Le premier événement est une observation initiale. La date de survenance métier est inconnue. La même photographie validée ne crée aucun événement supplémentaire.
4. Le relais d’outbox réserve une entrée avec un jeton et un délai d’expiration, attend la confirmation RabbitMQ, puis clôt sa réservation. Les reprises ont un délai borné. Les entrées épuisées restent consultables et réactivables. Les messages transportent l’identifiant de l’événement, la source, le document et sa séquence. Ils ne contiennent ni fichier ni données nominatives.
5. Le consommateur charge les données validées dans Neo4j. Une transaction applique la projection, conserve le marqueur d’événement traité et avance la séquence publique par source. Une livraison identique ne réapplique rien. Une livraison plus ancienne ne fait pas revenir la photographie. La version publique précédente reste active jusqu’à ce commit.
6. La reconstruction relit l’événement accepté et ses preuves conservées, sans appel au fournisseur. Les retraits et purges continuent à s’appliquer aux lectures et à la reconstruction. Une collecte identique ne rétablit pas une preuve purgée.

MassTransit.RabbitMQ est fixé à `8.5.12`, publié sous Apache 2.0 avec une cible .NET 10. Les confirmations du transport sont activées. Compose utilise des files durables sur un broker privé. Le worker réunit l’ordonnanceur, l’outbox et les consommateurs. L’API démarre indépendamment du broker. [Paquet publié](https://www.nuget.org/packages/MassTransit.RabbitMQ/8.5.12) · [Confirmations RabbitMQ](https://www.rabbitmq.com/docs/confirms)

## Unités de publication

- DILA, déclarations HATVP, lobbying et chambres parlementaires publient des photographies validées. Les scrutins et amendements conservent la version précise des acteurs à laquelle ils ont été rattachés.
- Chaque archive JORF validée apporte ses propres preuves. Le dernier stock et les incréments courants avancent indépendamment du rattrapage historique. Un décompte des archives validées en attente permet de détecter un retard même si les messages arrivent dans le désordre.
- DECP conserve la dernière édition validée par mois. La recherche d’entreprises vérifie les SIREN attestés et publie la dernière observation significative de chaque identité juridique.
- Les avis, déports et notices biographiques conservent la collection exacte de pièces. Une nouvelle édition active remplace la collection en une transaction.
- Le rapprochement de personnes conserve les identités sources, les pièces, les mandats qui corroborent le lien et sa révocation. Le bus transporte l’identifiant du lien et la version. Les profils Wikidata et les pièces CADA alimentent l’examen interne avec leur provenance.

Les échéances, tentatives et reprises sont persistées dans `SourceSchedule`. Une nouvelle publication peut solliciter une vérification d’identités ou de SIREN. Les traitements secondaires attendent lorsque la file d’événements prend du retard. Les vues de fraîcheur exposent les tentatives, les versions validées et la projection publique.

## Reprise

L’état de disponibilité de l’API dépend de Neo4j. Une interruption de RabbitMQ retarde les nouvelles projections. Les événements et les preuves validées restent dans Neo4j. La dernière photographie projetée reste consultable. Consulter les logs du worker et les résultats de fraîcheur pour distinguer collecte, validation et projection.

```sh
docker compose logs worker
docker compose exec backend dotnet Demotrack.dll outbox retry <uuid>
docker compose exec backend dotnet Demotrack.dll outbox replay <uuid>
docker compose exec backend dotnet Demotrack.dll projection rebuild dila
docker compose exec backend dotnet Demotrack.dll projection rebuild jorf
docker compose exec backend dotnet Demotrack.dll projection rebuild entreprises <SIREN>
```

`retry` remet en file un événement dont la livraison a épuisé ses tentatives. `replay` peut aussi republier une livraison déjà confirmée. Le consommateur utilise son registre Neo4j pour rendre ce rejeu idempotent. `projection rebuild` restaure la projection de la dernière photographie validée à partir des preuves présentes. Ces opérations passent par la CLI.

Au premier contrôle après mise à niveau, les archives JORF et les éditions DECP déjà publiées entrent dans le journal à partir de leurs imports réussis. Une reconstruction manuelle déclenche aussi cette reprise. Elle s’appuie sur les empreintes et les versions conservées en base. Dans l’environnement de qualification, cette opération a repris 56 archives et deux éditions existantes. La propagation des incréments JORF reprend à l’archive suivante. Si une lecture du stock compressé est interrompue en cours de fichier, le worker reprend cette archive entière.

Pour sauvegarder Neo4j Community, arrêter le worker, l’API et Neo4j. Écrire le dump dans un dossier protégé par des permissions privées. Restaurer sur un projet Compose dédié avec un volume neuf, puis démarrer Neo4j et l’API. Vérifier les retraits applicables avant de relancer le worker. [Sauvegarde Neo4j à froid](https://neo4j.com/docs/operations-manual/current/backup-restore/offline-backup/) · [Restauration](https://neo4j.com/docs/operations-manual/current/backup-restore/restore-dump/)

```sh
docker compose stop worker backend neo4j
docker compose run --rm --no-deps -T neo4j neo4j-admin database dump neo4j --to-stdout > demotrack.dump
docker compose -p demotrack-restauration run --rm --no-deps -T neo4j neo4j-admin database load neo4j --from-stdin < demotrack.dump
docker compose -p demotrack-restauration up -d neo4j backend
```

Avec un RabbitMQ neuf, lancer la récupération ci-dessous et la répéter jusqu’à obtenir zéro événement remis en file.

```sh
docker compose -p demotrack-restauration exec backend dotnet Demotrack.dll outbox recover
```

La commande réactive les envois confirmés dont la projection n’est pas enregistrée dans Neo4j, par lots de 100. Les entrées en attente reprennent directement. Après vérification des retraits applicables, démarrer le worker sur le même projet.

```sh
docker compose -p demotrack-restauration up -d worker
```

Une restauration locale sur un volume Neo4j et un broker neufs a rejoué une entrée sauvegardée en attente et conservé la purge.

Les traces distinguent la réconciliation, l’envoi à RabbitMQ et la projection. Une référence de trace relie l’envoi différé à l’import initial. Sur les mises à jour de requêtes Cypher, vérifier les transitions entre clauses en exécutant la transaction sur Neo4j 5.26. La compilation C# ne valide pas les requêtes incorporées.

## Vérification en environnement local

L’archive DILA du 6 décembre 2026 a fourni 7 803 organisations, 108 rubriques, 11 086 affectations et 7 906 liens. Deux imports du même JSON ont produit une séquence acceptée et une seule entrée d’outbox. Sur une base vierge, l’API indiquait une projection en attente et aucun fait public. Pendant l’arrêt de RabbitMQ, les tentatives de livraison ont échoué avec un délai de reprise et l’API est restée en état prêt. Après le redémarrage du broker, le worker a reçu la confirmation puis projeté la photographie.

Dans cette base de qualification, la purge d’une affectation et de sa fiche a été suivie du rejeu RabbitMQ et de la reconstruction du pointeur public après simulation de sa perte. La seconde livraison a été reconnue comme doublon. Le graphe reconstruit proposait 11 085 affectations et l’ancienne fiche répondait HTTP 404. [Archive DILA vérifiée](https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/FluxAnneeCourante/dila_refOrga_admin_Etat_fr_20261206.zip)

Les volumes, périodes et limites des sources vérifiées figurent dans le [rapport de qualification](qualite.md).
