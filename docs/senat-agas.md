# Collaborateurs parlementaires du Sénat

Le quadrillage des deux PDF AGAS détermine les lignes et les cellules fusionnées. Chaque page fournit sa première cellule, son numéro et sa date d’édition. L’import compare les listes par employeur et par ordre alphabétique. Elles doivent porter la même date et contenir les mêmes couples employeur et collaborateur avec exactement le même nombre d’occurrences. L’astérisque d’annotation est écarté de la comparaison. [Liste par employeur](https://www.senat.fr/pubagas/liste_senateurs_collaborateurs.pdf) · [Liste alphabétique](https://www.senat.fr/pubagas/liste_collaborateurs_senateurs2.pdf)

Le rattachement demeure une candidature interne. Le libellé de l’employeur, hors civilité, doit correspondre à un nom complet unique dans le trombinoscope et dans l’export SQL. Les sources doivent désigner le même matricule `senmat`, avec un mandat sénatorial qui couvre la date de l’édition. La comparaison conserve les accents et harmonise la casse, les espaces et les apostrophes. Chaque candidature garde les localisateurs de l’option, de l’acteur et du mandat. Les autres lignes restent sans candidature. [Trombinoscope](https://www.senat.fr/trombinoaga/) · [Données sénateurs](https://data.senat.fr/les-senateurs/)

Une ligne atteste une mention à la date d’édition. Les dates contractuelles et l’identité individuelle du collaborateur restent indéterminées. Les occurrences d’un même nom gardent chacune leur localisateur. La réutilisation publique du PDF AGAS demande une vérification juridique propre à ce document. [Licence des données de data.senat.fr](https://data.senat.fr/licence/)

## Qualification interne

Sur une instance isolée disposant d’un worker RabbitMQ et de Neo4j, activer `SenatAgas__Enabled=true` pour les commandes AGAS et le worker. Importer d’abord le référentiel des mandats du Sénat et attendre sa projection, puis lancer l’import AGAS. L’export SQL téléchargé pendant l’import AGAS doit correspondre à celui projeté dans Neo4j. Une mise à jour de cet export exige une nouvelle projection du référentiel.

```sh
rtk dotnet run --project backend/Demotrack.csproj -- import senat
rtk env SenatAgas__Enabled=true dotnet run --project backend/Demotrack.csproj -- verify senat-agas
rtk env SenatAgas__Enabled=true dotnet run --project backend/Demotrack.csproj -- import senat-agas
```

`verify` traite les fichiers en mémoire et affiche leurs empreintes et les effectifs agrégés. L’import conserve le libellé sans civilité uniquement si le rapprochement désigne exactement un mandat sénatorial actif dans le référentiel projeté. La mention conserve la date d’édition, le localisateur PDF, le sélecteur de l’option dans l’index du trombinoscope et les références aux lignes de l’export SQL. Les lignes écartées contribuent au seul décompte agrégé. Les fichiers sources restent en mémoire pendant l’import. [Paquet PdfPig](https://www.nuget.org/packages/PdfPig/0.1.16)

Le worker confirme la nouvelle édition avec un reçu `ProcessedMessage` après validation du mandat dans l’export SQL exact qui a servi au rapprochement. Si le référentiel change, la projection reste en attente et l’édition courante est conservée. Relancer l’import AGAS après la projection du référentiel courant. Le réimport de l’édition courante à l’identique conserve le même événement. Une édition complète déjà observée peut remplacer une version incomplète du même jour. Les libellés de l’édition remplacée sont effacés, et ses références et clés de retrait sont conservées pour traiter une demande fondée sur cette édition. La consultation demeure interne.

La commande `withdraw <id de mention> <motif>` retire immédiatement le libellé. Elle limite les clés autorisées à celles qui figurent aussi dans l’édition visée par la demande. Une demande sur une édition antérieure peut ainsi bloquer le libellé corrigé d’une mention plus récente. `purge-withdrawn <id de mention>` efface les nœuds et leurs liens correspondants. En l’absence d’identifiant officiel du collaborateur, ce garde-fou porte sur la liste du sénateur concerné. Le rejeu d’événements et `projection rebuild senat-agas` appliquent les mêmes restrictions sur les données présentes dans Neo4j.

Pour l’édition du 6 décembre 2026, les 25 pages de la liste par employeur et les 24 pages de la liste alphabétique concordent sur 915 lignes. L’édition contient 346 libellés d’employeurs et 863 libellés de collaborateurs, dont 52 imprimés chez plusieurs employeurs. La commande a retourné 740 lignes avec un employeur corroboré et 175 lignes sans candidature. Une extraction indépendante avec Poppler concorde sur les 915 lignes par employeur, y compris les groupes poursuivis en début de page et la ligne annotée.

La qualification locale sur Neo4j 5.26 et RabbitMQ 4.4.1 a projeté les 740 mentions corroborées. Le contrôle a rejeté le PDF par employeur tronqué à sa première page ou à ses 24 premières pages, ainsi qu’un changement de multiplicité à effectif constant. L’import à l’identique a conservé la séquence initiale. La consultation directe de la source dans l’API publique a répondu HTTP 404. La liste publique des sources, les indicateurs de fraîcheur et les collaborations du sénateur contrôlé ne contenaient aucune donnée AGAS.
