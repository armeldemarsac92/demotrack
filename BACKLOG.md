# BACKLOG

Une ligne par idée ou remarque non retenue : date, origine, idée, raison. Rien ici n’est planifié. Le travail prévu est dans le projet GitHub « Demotrack ».

- 2026-12-25, revue Codex de #498 : ne pas publier l'état « Compteurs du nouveau cœur » quand le jeton est en lecture seule (PR de fork ou Dependabot). Non retenu : le dépôt n'en reçoit aucune.
- 2026-12-25, écriture de #349 : les adresses des fiches reposent sur les mentions. Si une nouvelle version d'un lecteur change le contenu de toutes ses lignes, leurs adresses changent aussi. À revoir avant l'ouverture au public, si le cas se présente.
- 2026-12-25, écriture de #354 : la HATVP publie aussi les fonctions bénévoles (2 758 lignes) et les collaborateurs parlementaires déclarés (4 756 lignes). Non retenu : le ticket ne les demande pas, et les collaborateurs viennent déjà de l'Assemblée et du Sénat.
- 2026-12-25, écriture de #358 : deux députés (pages bonnefoy-jean-yves-751 et meizonnet-nicolas-17348) ont une déclaration publiée sans identifiant parlementaire dans l'index. Lire le fichier individuel de tous les déclarants les relierait. Non retenu : environ 4 000 téléchargements de plus, hors du ticket.
- 2026-12-25, écriture de #357 : les éditions du Journal officiel contiennent aussi une liste d'articles supprimés. À lire avec l'étape 6, si un cas réel se présente.
- 2026-12-25, écriture de #361 : quatre députés (Christine Engrand, Gisèle Lelouis, Stéphane Rambaud, Anne-Cécile Violland) ont déclaré à la HATVP une date de naissance différente de celle de l'Assemblée. La règle les garde sur deux fiches, malgré le lien officiel. Un `override` suffit pour chacun.
- 2026-12-25, écriture de #364 : la mesure automatique porte sur tout le répertoire, où le nom seul ne suffit presque jamais à réunir. Un tirage d'un élu sur vingt, avec autant de noms que notre base, est plus exigeant (98,9 % à 99,2 % au lieu de 99,97 %). À ajouter à chaque calcul si Armel modifie la mesure d'AGENTS.md.
- 2026-12-25, revue de #530 : quand une table recalculée change de colonnes, le retrait et le retour à la version précédente échouent entre l'installation du nouveau programme et le premier calcul. Sans effet tant que rien n'est déployé. Au déploiement, lancer un calcul juste après chaque mise à jour, ou recréer le schéma.
- Une déclaration à la HATVP découpe parfois une même activité année par année (« Janvier 2023 – décembre 2023 », « Janvier 2024 – octobre 2024 »). Réunir des périodes qui se suivent, si les fiches restent difficiles à lire.
- Lire le nom des présidents dans la liste des groupements de BANATIC : 9 578 groupements, avec civilité, nom et prénom, sans date de prise de fonction.
- 2026-12-25, écriture de #440 : le répertoire SIRENE donne parfois une date de changement de nom fausse (Société du Grand Paris : 2019 au lieu de 2023 ; BNP Paribas : 1966). Le Journal officiel, à l'étape 6, donnera la bonne pour les organismes publics.
- 2026-12-25, écriture de #404 : l'Assemblée publie aussi les mises au point, où un député déclare après coup avoir voulu voter autrement. Le vote officiel ne change pas. Non retenu : le ticket ne le demande pas.
- Entre la lecture d'une archive et la publication du calcul, la liste des amendements cite l'archive la plus récente où la personne a signé, même pour un amendement que cette archive vient de corriger. L'écart dure jusqu'au calcul suivant (#590).
- Un même marché publié par deux plateformes, avec deux numéros, compte deux fois. Exemple probable : Karcher et Toulouse, 10 décembre 2025, numéros 25V et 202625V0520 (vérification de #620).
- Une fiche de lobbying peut dire qu'elle n'a aucune action à déclarer, et compter quand même pour une action : 2 cas certains sur 113 454, dont CACIB en 2019 (vérification de #621).
- Un même marché publié sous deux SIRET du même acheteur compte deux fois : marché 202525M015 (vérification de #621).
- Deux fonctions déclarées à un jour d'écart, ou sous deux titres successifs du même poste, comptent pour deux dans un croisement (vérification de #621).
- Une ligne d'un texte cité par l'annuaire est publiée sans retirer une date de naissance qu'elle contiendrait. Aucun cas sur 385 extraits réels (revue de #653).
- Le registre européen n'est lu que pour les inscrits dont le siège est en France. Un cabinet étranger qui a un client français n'apparaît pas sur la fiche de ce client (#465).
- Un mandat du BODACC reste sur une fiche à part quand le nom est courant ou que la forme sociale (« SAS », « SARL ») change le nom comparé de la société : 37 mandats sur 144 (vérification de #469).
- Parcours publié contredit par un acte (#791) : l'organisme n'est pas comparé, seul l'intitulé l'est. Deux postes de même nom dans deux organismes à moins de deux ans d'écart seraient confondus. Aucun cas sur 146 personnes, calcul 51.
- Parcours publié contredit par un acte (#791) : une fin connue à l'année est prise au 1er janvier, ce qui peut taire un désaccord. Aucun cas sur 135 fonctions, calcul 51.
- Comptes rendus de l'Assemblée, 2011 à 2022 : sur 91 685 interventions, une trentaine porte dans le fichier de la DILA le numéro d'un autre député (une lettre lue en séance, un ministre). Le fichier ne se contredit pas, le lecteur ne peut donc pas le voir. Piste : comparer le nom écrit au nom officiel du numéro avant de lier deux mentions (#796).
