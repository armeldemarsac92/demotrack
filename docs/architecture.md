# Architecture et graphe

Demotrack utilise un monolithe ASP.NET Core sur .NET 10 LTS, le driver officiel Neo4j et un site Next.js. Neo4j Community héberge les données métier, leurs preuves et les statuts d’import. Le site appelle l’API REST en lecture seule. Compose limite l’accès direct à Neo4j au réseau des conteneurs.

## Référentiel DILA

`Organization` conserve l’identité stable d’un service DILA. `OrganizationRecord` porte son libellé et ses caractéristiques dans une version de l’export. La relation `DESCRIBED_BY` lie les deux et `SUPPORTED_BY` fournit la preuve. `PART_OF` relie service fils et parent avec l’identifiant du document et le localisateur précis de la relation.

`Person -[:HELD]-> Position -[:AT]-> Organization` représente une affectation professionnelle. `Position -[:SUPPORTED_BY]-> SourceDocument` porte la localisation de l’affectation dans le fichier. En l’absence d’identifiant DILA de personne, chaque identifiant est limité au service, à la fonction et au nom publié de l’affectation. Un changement de fonction peut donner lieu à une autre fiche. Si plusieurs lignes du même service partagent exactement cette clé, la fiche ambiguë est écartée. La date de l’export est la date d’observation.

`SourceDocument` conserve l’attribution, le lien d’origine, le nom du fichier, la date de version et la date de collecte. Pour la DILA, l’empreinte porte sur les octets du JSON et l’URL désigne l’archive datée. Les imports par lots sont protégés par un bail Neo4j propre à la source. `ImportRun` journalise l’exécution. `SourceState` pointe sur le document courant après validation et écriture complète. Un échec conserve la version publique précédente. Une observation ancienne demeure distincte dans le graphe et ne fixe pas de date de fin.

Les services et les rubriques du référentiel sont navigables. Les liens vers une rubrique portent un marqueur de classement de l’annuaire. Une inscription au référentiel ne suffit pas à qualifier le secteur d’une fonction.

## Parcours déclarés et registres

`Person -[:DECLARED]-> Declaration` lie l’identité professionnelle à une déclaration HATVP. `Position -[:DECLARED_IN]-> Declaration` distingue la fonction déclarée. Le lien vers `SourceDocument` garde l’UUID, la version, la date de dépôt et le chemin XML. Les organismes sont nommés tels que déclarés et restent propres à la déclaration quand leur identité juridique n’est pas établie. Les dates conservent leur précision et les périodes contradictoires sont signalées.

L’enrichissement Recherche d’entreprises associe des métadonnées juridiques à une organisation au moyen d’un SIREN déjà documenté. La relation `REGISTERED_AS` garde les métadonnées de l’unité légale et leur preuve. Elle ne modifie pas une fonction passée sur la base de l’état administratif actuel.

`Withdrawal` conserve la clé d’un fait ou d’une fiche retirés. Les lectures qui exposent faits ou fiches consultent ce registre, notamment la recherche et l’exploration.

Les décisions nominatives JORF portent un lien vers l’acte et l’article qui les attestent. Les scrutins et amendements conservent les identifiants parlementaires et la version du référentiel d’acteurs utilisée. Un marché et ses éditions gardent leurs acheteurs, titulaires et preuves propres à chaque version. Les avis déontologiques et les mesures de déport sont consultables à partir des références de leurs documents.

`CanonicalPerson` relie des identités sources via un `IdentityLink` réversible. L’activation dépend des documents et des mandats qui corroborent le rapprochement. Les modifications de preuve, les révocations et la purge agissent sur les lectures actives.

Le parcours d’un fait depuis la collecte jusqu’à sa publication est décrit dans [Synchronisation événementielle](architecture-evenementielle.md).
