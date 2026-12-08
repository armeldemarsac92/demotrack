# Sources et limites de couverture

Le [catalogue des schémas et jointures](catalogue-des-sources.md) décrit les champs lus et les clés vérifiées sur les échantillons officiels.

## DILA

Le connecteur lit le dernier export JSON complet du Référentiel de l’organisation administrative de l’État. Le producteur est Service-Public.gouv.fr / DILA. La Licence ouverte Etalab 2.0 et les conditions du jeu de données demandent le nom du fichier, sa date et son URL longue de téléchargement. Les preuves conservent ces éléments et le chemin JSON de l’enregistrement.

Les liens hiérarchiques publiés proviennent de `type_hierarchie = "Service Fils"`. Les rubriques sont identifiées avec `type_repertoire` et leurs liens sont affichés comme classement dans l’annuaire. `Autre hiérarchie` ne suffit pas à établir une relation parent–enfant. Les affectations sans identité et fonction explicites ne donnent pas de fiche. La date de modification d’un service ne date pas la prise de poste d’une personne. Les annuaires locaux et l’historique des versions sont hors de la photographie courante. [Référentiel DILA](https://www.data.gouv.fr/datasets/referentiel-de-lorganisation-administrative-de-letat)

La fiche d’un service administratif donne accès à son unité légale lorsque l’édition courante de la DILA et l’Annuaire des entreprises attestent le même SIREN, avec des identifiants compatibles. La fiche du service indique son SIRET lorsqu’il est renseigné. La fiche de l’unité légale indique le SIRET du siège. Plusieurs services peuvent partager le même SIREN et conservent leurs propres fiches et affectations. Le lien dépend de la disponibilité des deux preuves publiques. [API Recherche d’entreprises](https://www.data.gouv.fr/dataservices/api-recherche-dentreprises)

## Déclarations HATVP

Le connecteur lit le XML global en flux. Les activités professionnelles, les fonctions dirigeantes, le conseil et les participations financières directes sont extraits des rubriques d’intérêts publiées. Les relations à un employeur sont publiées lorsque son libellé est renseigné. Une fonction HATVP demeure déclarative. Les couples UUID et version désignent des déclarations et ne servent pas à fusionner des personnes.

La fiche de la personne affiche les participations directes déclarées avec le libellé public de la société et, selon les champs fournis, le pourcentage du capital et le nombre de parts. Chaque ligne renvoie à la version et au passage du dépôt. Le libellé sert à citer la société telle que déclarée. Un rapprochement avec une unité légale demanderait un identifiant attesté. La date affichée est celle du dépôt. Le schéma ne fournit ni dates de détention ni devise de valorisation. Demotrack affiche une valorisation en euros uniquement si la devise est explicite. Les intitulés masqués et les rubriques patrimoniales sont exclus. [Structure officielle de l’export HATVP](https://www.hatvp.fr/wordpress/wp-content/uploads/2017/07/opendata-structure.xlsx)

Une photographie valide remplace la photographie publique précédente. Un export incomplet ou dont la taille est anormale ne déclenche pas ce remplacement. Les déclarations retirées de l’export n’apparaissent plus dans les vues courantes après le prochain import réussi. La référence au chemin XML et à l’empreinte désigne la version collectée. L’accès à l’export courant ne garantit pas la disponibilité permanente d’une déclaration précédente. [Modalités de publication HATVP](https://www.hatvp.fr/consulter-les-declarations/?anchor=open-data)

## Journal officiel

La première intégration commence par un stock officiel couvrant au moins les trente jours précédant sa date. Le connecteur lit un stock en flux et peut sélectionner un intervalle complet depuis 1990 en une lecture. Le worker rattrape ensuite les incréments manquants et traite les corrections anciennes lorsque l’incrément contient les pièces permettant de rattacher le contenu à l’acte. Les dates de signature, de publication et d’effet sont conservées lorsqu’elles sont établies. La couverture décrit la période parcourue pour les formats et mesures reconnus par l’importateur. [Notice JORF](https://echanges.dila.gouv.fr/OPENDATA/JORF/DILA_JORF_Presentation_20170824.pdf)

## Sources étudiées

Les lignes suivantes documentent l’accès et les limites observées. Les volumes effectivement publiés sont fournis par `/api/canonical/statistics` et le suivi des collectes et des publications par `/api/canonical/publication-status`.

| Source | Données et conditions |
|---|---|
| [JORF](https://echanges.dila.gouv.fr/OPENDATA/JORF/) | Stock officiel depuis 1990 et flux incrémentaux sous Licence ouverte 2.0. Les articles et métadonnées XML sont rapprochés par identifiants. Les incréments contiennent aussi des révisions historiques. |
| [Déclarations HATVP](https://www.hatvp.fr/consulter-les-declarations/?anchor=open-data) | Export XML et données sous Licence ouverte. Les déclarations sont des affirmations publiées du déclarant. Elles peuvent disparaître à la fin de ses fonctions. Les rubriques privées sont hors périmètre. |
| [Recherche d’entreprises](https://www.data.gouv.fr/dataservices/api-recherche-dentreprises) | Accès sans authentification. La résolution certaine requiert un identifiant attesté. Respecter les restrictions de diffusion et la limite annoncée de 7 requêtes par seconde par IP. |
| [Wikidata](https://www.wikidata.org/wiki/Help:Data_access) | Données structurées sous CC0. Les références et les qualificatifs temporels sont disponibles sur les déclarations. Une relation professionnelle sensible requiert une corroboration primaire. |
| [RNE INPI](https://data.inpi.fr/content/editorial/Acces_API_Entreprises) | L’accès API exige un compte INPI Connect, la sélection de la base, l’acceptation de la licence et des identifiants techniques. La qualification avec un compte reste à faire. La licence impose des restrictions de rediffusion. |
| [Avis HATVP](https://www.hatvp.fr/consulter-les-deliberations-et-avis/) | La couverture est sélective. Un avis favorable documente un projet de mobilité et son examen. La licence spécifique de réutilisation des avis reste à vérifier. |
| [Décrets de déport](https://www.data.gouv.fr/datasets/registre-de-prevention-des-conflits-d-interets) | Le dernier export XML publié par le Premier ministre sur data.gouv.fr est contrôlé chaque jour, sous Licence ouverte Etalab. Demotrack reprend une fois chaque décret numéroté dont le lien Légifrance est exploitable, avec son numéro, sa date de signature et la fonction ministérielle. L’export couvre plusieurs gouvernements et sa date de mise à jour peut différer de celle de la [page du registre](https://www.info.gouv.fr/publications-officielles/registre-de-prevention-des-conflits-dinterets). La couverture porte sur les décrets signés. La validité, la prise d’effet, la portée et les abstentions en Conseil des ministres relèvent des textes et du registre officiels. |
| [Lobbying HATVP](https://www.hatvp.fr/open-data-repertoire/) | Export JSON quotidien sous Licence ouverte. Les actions sont déclarées, avec le plus souvent des catégories de responsables comme destinataires. Le répertoire est limité à l’année en cours et aux cinq précédentes. |
| [Assemblée nationale](https://data.assemblee-nationale.fr/) | Exports JSON par législature sous Licence ouverte. Les identifiants PA, PM et PO relient acteurs, mandats et organes. Les votes individuels sont limités aux scrutins publiés. |
| [Assemblée nationale, historique des députés](https://data.assemblee-nationale.fr/acteurs/historique-des-deputes) | L’import AMO30 conserve les identités des députés et les mandats datés à l’Assemblée de la XIᵉ à la XVIᵉ législature. Les identifiants PA, PM et PO sont partagés avec le flux courant. Le worker vérifie l’archive chaque semaine. |
| [Sénat](https://data.senat.fr/) | Archives SQL à lire comme des fichiers de données et licence spécifique exigeant source et date de mise à jour. DOSLEG contient des votes nominatifs pour les scrutins publics depuis octobre 2006. |
| [DECP](https://www.data.gouv.fr/datasets/donnees-essentielles-de-la-commande-publique-fichiers-consolides) | Consolidation sous Licence ouverte. Les fichiers contiennent des identifiants d’acheteur, de marché et parfois plusieurs titulaires. Les schémas changent selon la période. |
| Biographies et CADA | Des organigrammes nominatifs, descriptions de fonctions, délégations et notices professionnelles peuvent combler des lacunes. Examiner la communicabilité, la provenance et les conditions de réutilisation avant import manuel. |
