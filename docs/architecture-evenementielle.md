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

Le relais vérifie toutes les 30 secondes les confirmations RabbitMQ dépourvues de reçu Neo4j. Une projection en cours renouvelle son bail de deux minutes toutes les 30 secondes. Chaque projection du worker dispose d’un délai maximal. `DEMOTRACK_PROJECTION_TIMEOUT_SECONDS` vaut 1 800 par défaut et borne également les transactions Neo4j de la projection.

Une fois le délai de grâce écoulé et le bail absent ou expiré, le relais remet en file le même événement. `DEMOTRACK_PROJECTION_GRACE_SECONDS` vaut 900 par défaut. Les délais suivant chaque confirmation sont de 15, 30, 60 puis 120 minutes avec ce réglage. Le relais tente au plus trois récupérations automatiques. Si la projection a démarré et que la dernière confirmation reste sans reçu, il conserve l’échec définitif. Si le consommateur n’a reçu aucune livraison, une livraison tardive peut encore produire le reçu. Un arrêt du worker préserve les délais et compteurs dans Neo4j.

Les reprises de publication RabbitMQ ont leur propre budget. Une exception du consommateur est enregistrée dans Neo4j avec son type et remonte dans la file d’erreurs MassTransit. La récupération repart de l’événement durable. Le contrôle qualité expose `confirmedWithoutProjection`, `projectionsInProgress`, `failedProjections` et `projectionsAwaitingDelivery`. Le résultat OpenTelemetry `projection_requeued` compte les remises en file. `projection_dead_letter` et `projection_awaiting_delivery` signalent la décision du relais à l’épuisement du budget.

Après résolution de la cause, `retry` réactive un échec définitif de publication ou de projection. `replay` peut aussi republier une livraison déjà confirmée. Le consommateur utilise son registre Neo4j pour rendre ce rejeu idempotent. `projection rebuild` restaure la projection de la dernière photographie validée à partir des preuves présentes.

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

La commande réactive jusqu’à 100 envois confirmés sans reçu, hors projections sous bail ou en échec définitif. Les entrées en attente reprennent directement. Après vérification des retraits applicables, démarrer le worker sur le même projet.

```sh
docker compose -p demotrack-restauration up -d worker
```

Une restauration locale sur un volume Neo4j et un broker neufs a rejoué une entrée sauvegardée en attente et conservé la purge.

Quand le seuil de backlog est dépassé, un créneau reste accessible à l’enrichissement dû le plus ancien après 30 minutes de retard. Le délai tient compte de l’échéance périodique, des demandes en attente et des déclenchements au démarrage. Les imports prioritaires gardent au moins un créneau disponible.

Les traces distinguent la réconciliation, l’envoi à RabbitMQ et la projection. Une référence de trace relie l’envoi différé à l’import initial. Sur les mises à jour de requêtes Cypher, vérifier les transitions entre clauses en exécutant la transaction sur Neo4j 5.26. La compilation C# ne valide pas les requêtes incorporées.

## Vérification en environnement local

L’archive DILA du 6 décembre 2026 a fourni 7 803 organisations, 108 rubriques, 11 086 affectations et 7 906 liens. Deux imports du même JSON ont produit une séquence acceptée et une seule entrée d’outbox. Sur une base vierge, l’API indiquait une projection en attente et aucun fait public. Pendant l’arrêt de RabbitMQ, les tentatives de livraison ont échoué avec un délai de reprise et l’API est restée en état prêt. Après le redémarrage du broker, le worker a reçu la confirmation puis projeté la photographie.

Dans cette base de qualification, la purge d’une affectation et de sa fiche a été suivie du rejeu RabbitMQ et de la reconstruction du pointeur public après simulation de sa perte. La seconde livraison a été reconnue comme doublon. Le graphe reconstruit proposait 11 085 affectations et l’ancienne fiche répondait HTTP 404. [Archive DILA vérifiée](https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/FluxAnneeCourante/dila_refOrga_admin_Etat_fr_20261206.zip)

Les volumes, périodes et limites des sources vérifiées figurent dans le [rapport de qualification](qualite.md).

### Reprise automatique qualifiée le 7 décembre 2026

Qualification locale sur Neo4j 5.26.34 et RabbitMQ 4.4.1 avec une copie dédiée. Le point de départ `d994e735` a importé l’archive DILA du 6 décembre, soit 11 086 affectations. Le test a temporairement rendu l’`ImportRun` indisponible après validation. RabbitMQ a confirmé l’envoi, MassTransit a enregistré l’échec et Neo4j comptait zéro reçu. Avec la réconciliation automatique, l’événement d’origine a été republié deux fois. La première reprise a encore échoué. Après rétablissement de l’`ImportRun`, la seconde reprise a produit un unique reçu `projected`. Aucune commande de reprise n’a été exécutée dans ce scénario. [Archive DILA vérifiée](https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/FluxAnneeCourante/dila_refOrga_admin_Etat_fr_20261206.zip)

Les autres scénarios utilisent des événements de qualification sur la même installation. Les délais de grâce ont été ramenés à une ou quatre secondes selon le scénario.

| Scénario | Résultat observé |
|---|---|
| Source inconnue | Une publication initiale et trois republications confirmées, aucun reçu, erreur conservée en état définitif. |
| Broker arrêté | Entrée conservée en attente après expiration de la publication. Le redémarrage du broker a permis sa confirmation et son traitement. |
| Verrou Neo4j retenu pendant un traitement | Le bail est passé de 120 à 150 secondes après la confirmation sans republication concurrente. Le délai configuré à 42 secondes a terminé la transaction bloquée. Après libération du verrou, le même événement a obtenu un reçu automatiquement. |
| Livraison en file après épuisement du budget | Entrée préparée avec trois récupérations déjà consommées et livrée derrière la projection bloquée. Le relais a signalé l’attente de livraison. Le consommateur a ensuite produit l’unique reçu sur l’envoi initial. |
| Séquence ancienne | Reçu `superseded`. Le pointeur de la photographie courante est resté à 1. |
| Rejeu après retrait | Une entrée du parcours avant retrait, HTTP 404 après retrait et rejeu. Le nombre de reçus de l’événement est resté à un. |
| Worker interrompu | Arrêt du processus pendant une projection sous bail. Après redémarrage, la première relivraison a rencontré le bail persistant. Le relais a republié le même événement après expiration et le worker a produit un unique reçu. |
| Enrichissement différé | Le contrôle `identity` a terminé pendant qu’un événement restait en attente depuis plus de 10 minutes. Il a aussi traité une demande vieille de 31 minutes alors que l’échéance périodique était encore à 30 jours. |

Le relevé OpenTelemetry contient le span `projection.reconcile` et les résultats des reprises. Le `PROFILE` de la sélection des confirmations anciennes a utilisé l’index composite `(status, publishedAt)` et l’index unique du reçu. Le test de contention porte sur un verrou de source. Le débit sous charge reste à mesurer.
