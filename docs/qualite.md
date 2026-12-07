# Qualité des imports réels

## Photographie DILA du 6 décembre 2026

La qualification locale a utilisé le fichier `dila_refOrga_admin_Etat_fr_20261206.json` publié par Service-Public.gouv.fr / DILA. [Archive du 6 décembre 2026](https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/FluxAnneeCourante/dila_refOrga_admin_Etat_fr_20261206.zip)

| Mesure | Nombre |
|---|---:|
| Organisations | 7 803 |
| Rubriques de l’annuaire | 108 |
| Affectations nominatives publiées | 11 086 |
| Liens parent–enfant publiés | 7 906 |
| Racines affichées | 5 |
| Lignes reçues, services, affectations et liens parent–enfant | 28 874 |
| Lignes retenues | 26 903 |
| Lignes rejetées | 1 971 |

1 904 affectations ne fournissaient pas d’identité nominative. 65 liens pointaient vers un service absent de l’export et deux lignes partageaient la même clé d’affectation dans un service. Ces deux lignes sont restées hors publication. Les 275 liens étiquetés « Autre hiérarchie » n’entrent pas dans le décompte des liens parent–enfant.

L’import initial a échoué avant publication. L’API a conservé zéro fait visible. Après correction, la relance a publié les lots et un second import du même fichier a produit le statut `unchanged`, avec les mêmes volumes publics.

Les contrôles HTTP ont couvert l’annuaire, une fiche de personne, l’absence de date de début inventée, le localisateur de sa preuve, le lien vers l’organisation, le voisinage et l’export avec références. L’export OpenTelemetry en console a produit la trace d’import, les étapes de traitement et les métriques de durée, de volume et de résultat.

Chaque affectation s’appuie sur le nom et la fonction figurant dans sa ligne DILA. La source n’identifie pas la personne entre plusieurs affectations.

## Déclarations HATVP du 2 décembre 2026

L’import Neo4j a lu 6 249 déclarations. Il a retenu 6 180 versions comprenant des intérêts, écarté 67 déclarations de patrimoine et identifié deux doublons de contenu utile. La photographie contient 58 366 fonctions déclarées reliées à un employeur ou à une institution déclarée. Quatre périodes à précision comparable sont contradictoires et signalées comme telles. Les fiches représentent des identités propres à une déclaration. Les noms d’employeurs déclarés peuvent désigner une même organisation et leurs fiches demeurent distinctes en l’absence de preuve d’identité juridique. [Export global HATVP](https://www.hatvp.fr/livraison/merge/declarations.xml)

Le parcours source fonctionne avec l’UUID du document, sa version, sa date de dépôt et la localisation dans le XML. L’export brut contient aussi des données privées. Les rubriques importées sont sélectionnées en lecture et l’export brut n’est pas conservé.

## Journal officiel et identité juridique

Le stock JORF du 8 novembre 2026 a fourni 2 556 650 fichiers de texte et 2 866 524 fichiers d’article. Le filtre nominatif récent a retenu **40 mesures dans 40 actes**. Le flux du 5 décembre a fourni 304 fichiers de texte et 3 131 articles, dont **5 mesures dans 3 actes**. Chaque mesure garde l’identifiant JORFTEXT, le localisateur de l’article, l’extrait pertinent et les dates distinguées dans l’acte. Les identités restent propres aux mesures lorsqu’un document de rapprochement manque. [Stock et flux DILA](https://echanges.dila.gouv.fr/OPENDATA/JORF/)

La fiche DILA de la Direction interministérielle du numérique renvoie au SIREN 130025265. La recherche d’entreprises a confirmé cette clé et fourni la dénomination juridique et le SIRET du siège. Le parcours de consultation et l’ouverture de la preuve ont été vérifiés à 1 366 px et à 390 px. [API Recherche d’entreprises](https://recherche-entreprises.api.gouv.fr/docs/)

En sélection historique `stock:1990-2026`, le même stock a fourni 6 848 mesures dans 6 116 actes, en un parcours de 307 secondes. Les dates de publication effectivement attestées vont du 14 janvier 1990 au 6 novembre 2026. L’import conserve 3 771 dates d’effet inconnues. Le sous-ensemble de 2025 compte 837 mesures dans 762 actes. Le second import a gardé les mêmes compteurs, identifiants et preuves. [Stock officiel JORF](https://echanges.dila.gouv.fr/OPENDATA/JORF/Freemium_jorf_global_20261108-140000.tar.gz)

Le rattrapage des incréments a traité 53 archives du 8 novembre au 6 décembre et retenu 63 mesures dans 59 actes avant déduplication entre archives. La qualification RabbitMQ a projeté le stock historique et un incrément officiel du 5 décembre. L’API affiche les fenêtres parcourues et les preuves disponibles. La couverture porte sur les types d’actes et les formats reconnus par l’extracteur. [Répertoire des archives JORF](https://echanges.dila.gouv.fr/OPENDATA/JORF/)

## Sources complémentaires vérifiées

| Source | Volume constaté et portée |
|---|---|
| Assemblée nationale | 574 acteurs, 392 organes et 17 843 mandats. 10 362 scrutins et 1 519 969 positions publiées par le producteur, dont 1 429 968 rattachées. 90 001 positions restent sans acteur résolu. |
| Sénat | 2 015 acteurs, 766 organes, 26 310 mandats. 5 001 scrutins et 1 730 088 positions rattachées à un acteur. 9 732 lignes sans scrutin valide ont été écartées. |
| Amendements | 33 391 amendements AN et 9 642 du Sénat sur la fenêtre d’import de 90 jours. Les archives contiennent respectivement 824 713 et 43 751 mentions nominatives. Les signatures visibles portent un identifiant parlementaire attesté. |
| Lobbying HATVP | 4 129 déclarants, 24 630 exercices, 113 608 activités et 22 848 mentions de clients. Les catégories de responsables visés restent celles déclarées. |
| Commande publique | Décembre 2026, 30 214 marchés et 31 505 versions. L’extraction a distingué 17 448 modifications et 890 incohérences de dates. Qualification indépendante d’octobre 2026 sur 104 140 marchés et 106 622 versions. |
| Avis HATVP | 834 références du catalogue officiel. Chaque référence conserve le numéro, la date, le type et le sens publié lorsqu’il existe. |
| Déports | 108 décrets recensés dans l’export XML officiel du 23 septembre 2026, après quatre doublons et un lien malformé écarté. Trois articles ont aussi été revérifiés dans le stock du JORF pour le détail de leur portée et leurs dates d’effet. |
| Notices biographiques | Deux notices institutionnelles et quatre fonctions vérifiées. Sur dix notices sénatoriales sélectionnées par matricule, huit rubriques « Profession » ont produit une piste interne et deux sont restées inconclusives. |
| Wikidata | 17 assertions de deux QID et leurs révisions et références. Ces pistes restent internes. |
| CADA | Une pièce de qualification tirée de l’organigramme officiel et une assertion. Les assertions sont conservées pour examen. Le scénario vérifie une publication officielle. |

## Identités et contrôles

Le contrôle des positions sans acteur ni organisme accepte un mandat électif HATVP sans organisme lorsque sa ligne appartient à la déclaration du même acteur et que les deux localisateurs concordent dans le même document. L’export officiel de qualification contient 17 112 mandats de ce type. Un mandat de test portant le localisateur d’une autre déclaration a été compté comme incohérent.

Le relevé `quality coverage` indique `positionsWithSector` parmi les positions visibles avec une preuve localisée. Les valeurs vides et « inconnu » laissent la position dans le dénominateur.

La qualification consolidée a publié une personne canonique et un parcours multisource. Le parcours de Jean-Marie Rausch réunit trois mandats précis du Sénat et le poste privé attesté par l’Élysée, en conservant la précision des dates. Le rejeu d’une ancienne validation après révocation a maintenu la fiche consolidée en HTTP 404. La restauration explicite a revalidé les pièces actives. [Notice du Sénat](https://www.senat.fr/senateur/rausch_jean_marie74042q.html) · [Notice de l’Élysée](https://www.elysee.fr/emmanuel-macron/2024/01/08/deces-de-jean-marie-rausch)

L’audit de la base de qualification réunissant DILA, HATVP, biographies et les deux chambres a relevé 2 631 groupes de mentions aux noms identiques et 6 841 fiches à vérifier. Les groupes restent en revue. Les recherches d’employeurs explicitement documentés ont produit deux groupes de candidats internes. La qualification de la résolution juridique a confirmé au moins une unité légale par identifiant attesté, la DINUM.

Le contrôle de cohérence périodique rapporte les faits sans preuve, les rattachements manquants, les contradictions de dates, les identités ambiguës, les réservations expirées et les événements sans traitement. En qualification, il a relevé quatre périodes contradictoires et aucun poste sans preuve ni rattachement. Un message confirmé sans reçu de projection a été signalé alors que l’outbox était en retard. L’arrêt de RabbitMQ, la récupération après confirmation sans acquittement de projection, le rejeu, la reconstruction après perte de pointeur et la restauration Neo4j sur volume neuf ont été vérifiés localement.

L’accès INPI reste indisponible faute de compte qualifié. Les dates inconnues, les mentions ambiguës et les preuves de mobilité envisagée ne sont pas transformées en postes confirmés. Le cadre juridique, les durées des sauvegardes et la qualification des documents réellement reçus restent à établir avant une exploitation publique.
