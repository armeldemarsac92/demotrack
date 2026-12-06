# Synchronisation événementielle

PizzaBrain a été examiné sur main au commit `9608bdfe0b44`. Demotrack reprend la séparation des observations, des événements durables, de l’outbox et des projections. Le code de PizzaBrain conserve les reprises de backfill en base et tient une partie des délais de polling en mémoire. Demotrack rend aussi persistantes les échéances des sources. Les écritures et les verrous transactionnels sont mis en œuvre dans Neo4j. [Architecture PizzaBrain](https://github.com/armeldemarsac92/PizzaBrain/blob/9608bdfe0b4435bcf0e2494a671b7ca51ed3b147/docs/architecture_event_driven.md)

## DILA, premier flux vertical

1. Le connecteur télécharge et vérifie l’export officiel. La réconciliation vérifie la date et la couverture par rapport à la dernière version validée.
2. L’import conserve les observations normalisées et leurs preuves dans le graphe existant, avec les clés de photographie. Les observations préparées restent hors de la version courante.
3. Une transaction Neo4j clôt l’import, avance la dernière version acceptée et écrit ensemble l’événement `SourceSnapshotValidated` et son entrée d’outbox. Le journal conserve la séquence DILA, la référence de l’export, l’import, l’horodatage d’observation et les versions de contrat et de règle. Le premier événement est une observation initiale. La date de survenance métier est inconnue. La même photographie validée ne crée aucun événement supplémentaire.
4. Le relais d’outbox réserve une entrée avec un jeton et un délai d’expiration, attend la confirmation RabbitMQ, puis clôt sa réservation. Les reprises ont un délai borné. Les entrées épuisées restent consultables et réactivables. Les messages transportent l’identifiant de l’événement, la source, le document et sa séquence. Ils ne contiennent ni fichier ni données nominatives.
5. Le consommateur charge les données validées dans Neo4j. Une transaction applique la projection, conserve le marqueur d’événement traité et avance la séquence publique par source. Une livraison identique ne réapplique rien. Une livraison plus ancienne ne fait pas revenir la photographie. La version publique précédente reste active jusqu’à ce commit.
6. La reconstruction relit l’événement accepté et ses preuves conservées, sans appel au fournisseur. Les retraits et purges continuent à s’appliquer aux lectures et à la reconstruction. Une collecte identique ne rétablit pas une preuve purgée.

MassTransit.RabbitMQ est fixé à `8.5.12`, publié sous Apache 2.0 avec une cible .NET 10. Les confirmations du transport sont activées. Compose utilise une file durable sur un broker privé. Le worker réunit pour ce premier flux l’ordonnanceur, l’outbox et le consommateur. L’API démarre indépendamment du broker. [Paquet publié](https://www.nuget.org/packages/MassTransit.RabbitMQ/8.5.12) · [Confirmations RabbitMQ](https://www.rabbitmq.com/docs/confirms)

## Lots suivants

- Planification persistante et recueil de la fraîcheur. Enregistrer prochain contrôle, résultat, version acceptée et projetée, échecs et curseurs. Conserver un bail et une capacité bornée par source.
- HATVP puis JORF. Traiter les dépublications comme telles. Parcourir le stock historique JORF en une lecture autant que possible et séparer le rattrapage des incréments courants.
- Identités et enrichissement. Conserver les identifiants observés, ajouter un rapprochement réversible avec preuves, puis déclencher les recherches externes dédupliquées. Les cas ambigus restent à examiner.
- Sources complémentaires. Migrer une source à la fois sur le même pipeline et mesurer les preuves jusqu’à la consultation.
- Reprise et qualité. Qualifier avec des données officielles, un arrêt du broker, des doublons de livraison, un replay et le maintien des retraits. Vérifier la lisibilité de l’état des sources et des réservations.
