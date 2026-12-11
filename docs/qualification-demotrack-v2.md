# Qualification Demotrack V2

## Lot 1 — Avis HATVP 2024-A-184

La référence est la PR #84 au commit `8dcd189`. L’avis du 16 mai 2024 comporte quatre pages de texte. Le catalogue courant le classe en « Reconversion professionnelle (agent) ». L’empreinte du PDF collecté est `bc94f1c00ffbfe9abc6ba9db04b7e2e31ab0f52b4bb7c0adf46fe7cbc9b6ebf2`. Le premier paragraphe de la page 1 fournit les deux constats attendus pour le titulaire Maxime Cermack. [Avis officiel HATVP, droits de reproduction réservés et strictement limités](https://www.hatvp.fr/wordpress/wp-content/uploads/2024/07/2024-A-184-Maxime-Cermack.pdf#page=1) · [Mentions légales](https://www.hatvp.fr/mentions-legales/)

| Assertion attendue | Repère | Période et visibilité en qualification |
| --- | --- | --- |
| Fonction exercée de conseiller parlementaire dans le cabinet d’Aurore Bergé, alors ministre des solidarités et des familles | Page 1 § 1, proposition qui commence par « qui occupait » | Du 28 juillet 2023 au 9 janvier 2024, précision jour. Fonction terminée, preuve publique. |
| Projet de rejoindre Télévision Française 1 en qualité de responsable des affaires publiques | Page 1 § 1, phrase qui commence par « L’intéressé souhaite » | Date inconnue. Projet et preuves de projet à diffusion restreinte. |

Le contrôle local des quatre pages a relevé des mentions professionnelles publiques, la saisine, l’analyse déontologique et les réserves. Cette pièce est destinée à la qualification non commerciale. Les conditions HATVP imposent de garder l’intégrité des passages, la source et la mention de droits. La sélection du projet API et la vérification de ses contrôles de rétention précèdent l’envoi à Responses. [Contrôles des données OpenAI](https://developers.openai.com/api/docs/guides/your-data)

### Paramètres de la tranche

Activer le traitement sur une base isolée dont le nom commence par `demotrack_qualification`. Le groupe de paramètres `Canonical__MobilityReadingPilot__` reçoit `Database`, `RequestKey`, `ApprovedSha256` et `TransferAuthorization`. La clé de demande du catalogue courant est `ethics:2024-A-184:f24a905ab0f954e1ad8efd4a5d6fa23e86b3763d8d424f1f56e9db4a98ba05af`. Associer `TransferAuthorization` à la référence de l’autorisation effective et à son périmètre. Une empreinte différente remet le transfert en attente. L’accès se configure avec `OPENAI_API_KEY` dans l’environnement du worker. `EuropeanRegion=true` sélectionne le domaine européen et le tarif régional si le projet est configuré pour ce traitement.

La demande entre par la file HATVP après admission et projection du catalogue. Le worker appelle Responses direct en mode standard avec `gpt-6-luna`, le texte des quatre pages, le schéma strict et `store: false`. La taille maximale du corps est de 64 Kio et la sortie est plafonnée à 5 000 tokens. Le budget partagé est de 10 USD par jour comptable parisien. [Tarifs Luna](https://developers.openai.com/api/docs/models/gpt-6-luna) · [API Responses](https://developers.openai.com/api/reference/resources/responses/methods/create)

### Vérifications réalisées

- Sur PostgreSQL 18 et RabbitMQ, le catalogue HATVP réel a admis et projeté 855 observations. La file comptait 827 demandes HATVP. La qualification a sélectionné une seule demande.
- Le lecteur 41 a traité le PDF réel. Le lot `rules:41:2024-05-16:capture:1` a admis une fonction terminée publique et un projet restreint. Les deux dates d’exercice des annotations correspondent aux valeurs admises.
- Sur PostgreSQL 18, le test concurrent est parti de 9,40 USD déjà consommés. Une seule réservation de 0,40 USD a abouti. La demande différée a conservé son échéance et son compteur. La libération du crédit a permis à la demande de redevenir réservable.

### Rejeu sur une réponse simulée

Les trois essais ont chargé le PDF officiel et intercepté uniquement la réponse HTTP de Responses. Le retour tronqué a produit `incomplete`. Le retour vide a produit `indeterminate_empty`. La révision 1 du lecteur 41 est restée active après les deux essais.

La réponse complète simulée a été persistée puis validée. Après expiration du bail, la commande standard d’enrichissement, démarrée sans clé OpenAI, a repris cette réponse et admis la révision 2. Le message `933e7916-28ae-8393-9d34-2cea04400d24` a été publié et le consommateur a écrit son reçu PostgreSQL. L’API `/api/canonical/entities/5b76244e-366b-894f-89d8-774ffa8b124a/positions` a renvoyé une seule fonction, `ended`, avec le titre, le producteur, l’empreinte et le passage UTF-8 `[747, 951)` de la page 1. La position `planned` est présente en base avec son passage `[953, 1092)` et reste absente de cette lecture. Un second rejeu sans clé a conservé la révision 2, les trois réponses d’essai et l’unique rattachement admis. Un retrait par URL vérifié dans une transaction annulée a rendu les deux positions invisibles dans la vue publique et a préservé les deux observations en base.

La compilation isolée a réussi sans avertissement. Les 277 tests ciblés couvrant le lecteur HATVP, le contrat Responses, la file, le budget et les options de collecte ont réussi. L’usage saisi par les réponses simulées sert uniquement aux essais de règlement du budget.

L’appel réel à Responses et son relevé d’usage restent à établir. Le corpus comparatif, la réconciliation intersources, les critères de bascule et la qualification en charge restent ouverts.

### Taille du chemin pendant la comparaison

Le relevé au commit `86bd79b` inclut les déplacements de l’hôte et le chemin complet du pilote. Par rapport à `8dcd189`, le diff backend compte 1 693 lignes C# ajoutées et 396 supprimées, soit un solde de +1 297. La migration ajoute 66 lignes SQL, trois tables, quatre index de contrainte ou d’unicité et deux colonnes dans la file existante. Les tests ajoutent 353 lignes. Le pilote réutilise le contrat `IEnrichmentProvider`, les baux, l’outbox et le reçu. Il comporte une consigne versionnée et un schéma strict dérivé des types. Les six fichiers du lecteur HATVP et de son mapping de référence comptaient 1 833 lignes C# à la base. Ils coexistent avec le pilote pour la comparaison. Le solde après retrait se mesure à la bascule qualifiée.
