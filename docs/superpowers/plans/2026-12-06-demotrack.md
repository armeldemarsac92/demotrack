# Plan d’implémentation Demotrack

**Objectif.** Permettre l’exploration de l’État français et des parcours et relations professionnelles que des documents permettent d’établir.

**Architecture.** Un monolithe ASP.NET Core importe et qualifie les faits dans Neo4j Community. Une application Next.js consulte l’API publique en lecture seule. Compose lie les trois services sur un réseau local.

**Mandat.** Plateforme citoyenne de transparence institutionnelle française.

## Décisions

- Utiliser un export complet DILA, traiter les lignes par lots et publier une photographie en changeant un pointeur après validation. Chaque photographie demeure identifiable dans le graphe. La disparition d’une affectation renseigne la couverture de la nouvelle photographie, sans dater la fin d’une fonction.
- Garder des identifiants propres à chaque source. Comparer les noms pour suggérer un examen et exiger une corroboration professionnelle pour toute fusion. Un SIREN publié permet de résoudre une personne morale, en tenant compte du rôle et de la période documentés.
- Stocker les faits normalisés et les références aux documents. Éviter la persistance des archives brutes contenant des informations hors périmètre. Limiter les données affichées à des champs professionnels explicitement mappés.
- Limiter les opérations d’entretien à la CLI, conserver les motifs et appliquer les retraits avant toute republication. Lier l’accès public à la validation du cadre juridique.

## Lots

- [x] **0. Socle.** Dans `backend/`, configurer .NET LTS, le driver Neo4j, OpenAPI et OpenTelemetry. Dans `compose.yaml` et `.env.example`, définir les services locaux et l’accès à la base. Vérifier la connexion à Neo4j, le démarrage et le statut HTTP.
- [x] **1. DILA.** Valider le ZIP officiel, mapper les services, les affectations et les liens hiérarchiques, puis publier après contrôle. Vérifier les volumes dans le graphe, les documents et localisateurs par HTTP et la stabilité du graphe au second import.
- [ ] **2. JORF.** Vérifier les archives et la licence. Relier les articles à leurs actes, extraire des mesures nominatives récentes avec leur portée et leurs dates et n’effectuer les rapprochements qu’avec des preuves corroborantes. Vérifier plusieurs parcours et étendre la couverture vers 1990.
- [ ] **3. Parcours déclarés.** Importer les rubriques d’intérêts HATVP retenues en lecture XML sécurisée, lier chaque expérience à sa version publiée et gérer les dépublications. Résoudre les sociétés concernées via Recherche d’entreprises avec identifiant fiable. Vérifier des séquences public–privé réelles et la minimisation.
- [ ] **4. Consultation.** Dans `frontend/`, livrer accueil, recherche et export, annuaire, fiches, chronologie et exploration de voisinage. Vérifier en navigateur un parcours de recherche vers une relation et sa preuve, sur ordinateur et mobile. Présenter les lacunes par source.
- [ ] **5. Enrichissement.** Qualifier Wikidata, INPI, avis HATVP, déports et biographies ciblées. Conserver les mobilités envisagées comme telles. Documenter les sources indisponibles et les prérequis. Prévoir l’intégration manuelle des documents obtenus après une demande administrative.
- [ ] **6. Exercice du pouvoir.** Mapper lobbying, votes et amendements de l’Assemblée et du Sénat. Vérifier les distinctions entre catégorie et personne nommée, vote individuel et vote de groupe. Ouvrir les recherches transversales alimentées.
- [ ] **7. Commande publique.** Importer les DECP par lots, lier les acheteurs et titulaires sur des identifiants documentés et distinguer marché et modification. Contrôler plusieurs marchés réels par entreprise et administration.
- [ ] **8. Livraison.** Auditer idempotence, identités ambiguës, références, retrait, volumes et observabilité sur les données réelles. Compléter le README, l’architecture et le modèle de graphe, le catalogue, les procédures d’exploitation et le rapport de qualité. Soumettre une revue indépendante et préparer la branche de livraison.
