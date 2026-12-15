# Collaborateurs parlementaires du Sénat

Le quadrillage des deux PDF AGAS détermine les lignes et les cellules fusionnées. Chaque page fournit sa première cellule, son numéro et sa date d’édition. L’import compare les listes par employeur et par ordre alphabétique. Elles doivent porter la même date et contenir les mêmes couples employeur et collaborateur avec exactement le même nombre d’occurrences. L’astérisque d’annotation est écarté de la comparaison. [Liste par employeur](https://www.senat.fr/pubagas/liste_senateurs_collaborateurs.pdf) · [Liste alphabétique](https://www.senat.fr/pubagas/liste_collaborateurs_senateurs2.pdf)

Le rattachement demeure une candidature interne. Le libellé de l’employeur, hors civilité, doit correspondre à un nom complet unique dans le trombinoscope et dans l’export SQL. Les sources doivent désigner le même matricule `senmat`, avec un mandat sénatorial qui couvre la date de l’édition. La comparaison conserve les accents et harmonise la casse, les espaces et les apostrophes. Chaque candidature garde les localisateurs de l’option, de l’acteur et du mandat. Les autres lignes restent sans candidature. [Trombinoscope](https://www.senat.fr/trombinoaga/) · [Données sénateurs](https://data.senat.fr/les-senateurs/)

Une ligne atteste une mention à la date d’édition. Les dates contractuelles et l’identité individuelle du collaborateur restent indéterminées. Les occurrences d’un même nom gardent chacune leur localisateur. La réutilisation publique du PDF AGAS demande une vérification juridique propre à ce document. [Licence des données de data.senat.fr](https://data.senat.fr/licence/)

## Revue interne sur PostgreSQL

Activer `SenatAgas__Enabled=true` uniquement sur l’instance de revue. La planification peut être coupée avec `Sync__Sources__senat-agas=false`. L’activation de cette seule échéance ne suffit pas pour autoriser l’import. La vérification lit les quatre fichiers en mémoire et donne les effectifs et empreintes sans connexion à une base.

```sh
rtk env SenatAgas__Enabled=true dotnet run --project backend/Demotrack.csproj -- canonical verify senat-agas
rtk dotnet run --project backend/Demotrack.csproj -- canonical import senat
```

Attendre le reçu du travailleur pour le référentiel. Le travailleur activé effectue le contrôle chaque jour et après projection d’un nouveau référentiel. Pendant l’attente, il interroge PostgreSQL toutes les quinze secondes. En cas d’erreur de collecte, une nouvelle tentative a lieu après quinze minutes. Pour lancer le contrôle manuellement après le reçu, utiliser la commande suivante.

```sh
rtk env SenatAgas__Enabled=true dotnet run --project backend/Demotrack.csproj -- canonical import senat-agas
```

`waiting` signale un référentiel absent, retiré, en attente de projection ou différent de l’archive téléchargée. Aucun lot AGAS n’est accepté dans ce cas. Vérifier l’export et son reçu. Une livraison identique ne crée aucun événement. À réception de l’édition, `ingestion.current_senat_agas_candidate` donne les seules candidatures internes dont les trois appuis sont encore valides. Les PDF et les libellés sans mandat unique ne sont pas enregistrés.

Pour retirer une mention, fournir sa clé d’occurrence ou sa clé de retrait sur l’entrée standard de `canonical withdraw senat-agas observation`. Utiliser `canonical withdraw senat-agas document` pour l’édition. Le retrait efface le libellé et conserve les repères nécessaires au traitement des corrections. Contrôler le résultat dans la vue interne, puis après `canonical rebuild senat-agas`. Les documents et les candidatures restent absents de l’API publique.

## Qualification interne sur Neo4j

Sur une instance isolée disposant d’un worker RabbitMQ et de Neo4j, activer `SenatAgas__Enabled=true` pour les commandes AGAS et le worker. Importer d’abord le référentiel des mandats du Sénat et attendre sa projection, puis lancer l’import AGAS. L’export SQL téléchargé pendant l’import AGAS doit correspondre à celui projeté dans Neo4j. Une mise à jour de cet export exige une nouvelle projection du référentiel.

```sh
rtk dotnet run --project backend/Demotrack.csproj -- import senat
rtk env SenatAgas__Enabled=true dotnet run --project backend/Demotrack.csproj -- verify senat-agas
rtk env SenatAgas__Enabled=true dotnet run --project backend/Demotrack.csproj -- import senat-agas
```

`verify` traite les fichiers en mémoire et affiche leurs empreintes et les effectifs agrégés. L’import conserve le libellé sans civilité uniquement si le rapprochement désigne exactement un mandat sénatorial actif dans le référentiel projeté. La mention conserve la date d’édition, le localisateur PDF, le sélecteur de l’option dans l’index du trombinoscope et les références aux lignes de l’export SQL. Les lignes écartées contribuent au seul décompte agrégé. Les fichiers sources restent en mémoire pendant l’import. [Paquet PdfPig](https://www.nuget.org/packages/PdfPig/0.1.16)

Le worker confirme la nouvelle édition avec un reçu `ProcessedMessage` après validation du mandat dans l’export SQL exact qui a servi au rapprochement. Avec `DEMOTRACK_SENAT_AGAS_ENABLED=true` dans Compose, le worker vérifie l’édition chaque jour et après chaque nouvelle projection du référentiel sénatorial. Une attente du référentiel prend fin à cette projection. Les autres échecs gardent leurs délais de reprise. Si le référentiel change pendant l’import, l’édition courante est conservée. Le réimport de l’édition courante à l’identique conserve le même événement. Une édition complète déjà observée peut remplacer une version incomplète du même jour. Les libellés de l’édition remplacée sont effacés, et ses références et clés de retrait sont conservées pour traiter une demande fondée sur cette édition. La consultation demeure interne.

Une projection sénatoriale qui arrive pendant un contrôle AGAS en attente conserve son échéance immédiate à la clôture du bail. La qualification Neo4j a rejoué les deux ordres d’opération et a vérifié que les délais d’une erreur fournisseur continuent de s’appliquer.

La commande `withdraw <id de mention> <motif>` retire immédiatement le libellé. Elle limite les clés autorisées à celles qui figurent aussi dans l’édition visée par la demande. Une demande sur une édition antérieure peut ainsi bloquer le libellé corrigé d’une mention plus récente. `purge-withdrawn <id de mention>` efface les nœuds et leurs liens correspondants. En l’absence d’identifiant officiel du collaborateur, ce garde-fou porte sur la liste du sénateur concerné. Le rejeu d’événements et `projection rebuild senat-agas` appliquent les mêmes restrictions sur les données présentes dans Neo4j.

Pour l’édition du 6 décembre 2026, les 25 pages de la liste par employeur et les 24 pages de la liste alphabétique concordent sur 915 lignes. L’édition contient 346 libellés d’employeurs et 863 libellés de collaborateurs, dont 52 imprimés chez plusieurs employeurs. La commande a retourné 740 lignes avec un employeur corroboré et 175 lignes sans candidature. Une extraction indépendante avec Poppler concorde sur les 915 lignes par employeur, y compris les groupes poursuivis en début de page et la ligne annotée.

La qualification locale sur Neo4j 5.26 et RabbitMQ 4.4.1 a projeté les 740 mentions corroborées. Le contrôle a rejeté le PDF par employeur tronqué à sa première page ou à ses 24 premières pages, ainsi qu’un changement de multiplicité à effectif constant. L’import à l’identique a conservé la séquence initiale. La consultation directe de la source dans l’API publique a répondu HTTP 404. La liste publique des sources, les indicateurs de fraîcheur et les collaborations du sénateur contrôlé ne contenaient aucune donnée AGAS.

Le 7 décembre, le téléchargement SQL en direct a donné une archive de 444 octets sans bloc `COPY`. L’import l’a refusée. Pour vérifier le déclenchement séparément, la qualification a rejoué l’événement issu de l’archive officielle complète du 6 décembre avec un fournisseur HTTP contrôlé pour le seul fichier SQL. La projection des 26 310 mandats a demandé la collecte AGAS. Le worker a pris son bail 12,8 secondes plus tard, a lu les deux PDF publiés et a projeté automatiquement 740 mentions sur 915. `Sync__RunOnStart` était désactivé et aucune commande d’import AGAS n’a été exécutée dans ce scénario. Un passage forcé avec `Sync__Sources__senat-agas=true` et `SenatAgas__Enabled=false` n’a pris aucun bail AGAS. [Export du Sénat](https://data.senat.fr/les-senateurs/)
