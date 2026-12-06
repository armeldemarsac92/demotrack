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
