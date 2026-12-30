-- Schéma du nouveau cœur, en deux parties séparées par une ligne repère.
-- Partie 1 : le schéma « core », conservé d'un calcul à l'autre.
-- Partie 2 : les tables recalculées, créées dans un schéma neuf à chaque calcul (voir search_path).
-- Les identifiants uuid sont tirés du contenu : relire les mêmes fichiers redonne les mêmes lignes.

CREATE EXTENSION IF NOT EXISTS pg_trgm;
CREATE EXTENSION IF NOT EXISTS unaccent;
CREATE SCHEMA IF NOT EXISTS core;

-- Une édition d'un fichier source. Le fichier compressé est rangé sur disque sous son empreinte.
CREATE TABLE IF NOT EXISTS core.document (
    id             uuid PRIMARY KEY,
    source         text NOT NULL,
    external_id    text NOT NULL,               -- nom stable du fichier chez le producteur
    sha256         text NOT NULL,
    url            text NOT NULL,
    license        text NOT NULL,
    published_on   date,                        -- date d'édition annoncée par le producteur
    byte_count     bigint NOT NULL,
    fetched_at     timestamptz NOT NULL,
    checked_at     timestamptz NOT NULL,        -- dernier contrôle où ce contenu était encore en ligne
    reader_version integer,                     -- version du lecteur qui l'a lu, vide si non lu
    reading        jsonb,                       -- nombre de lignes par type et de rejets par raison
    UNIQUE (source, external_id, sha256)
);

-- Une personne telle qu'une pièce la nomme.
CREATE TABLE IF NOT EXISTS core.person_mention (
    id              uuid PRIMARY KEY,
    source          text NOT NULL,
    record_key      text NOT NULL,
    content_hash    text NOT NULL,
    document_id     uuid NOT NULL REFERENCES core.document,
    locator         text NOT NULL,
    excerpt         text NOT NULL,
    first_seen      date NOT NULL,
    last_seen       date NOT NULL,
    raw_name        text NOT NULL,              -- écriture d'origine
    given_names     text NOT NULL,
    family_name     text NOT NULL,
    usage_name      text,
    civility        text,
    birth_raw       text,                       -- sert au calcul, jamais publié
    identifiers     jsonb NOT NULL DEFAULT '[]',  -- [{authority, value}]
    attributes      jsonb NOT NULL DEFAULT '{}',  -- corps, ministère, etc.
    UNIQUE (source, record_key, content_hash)
);

-- Un organisme tel qu'une pièce le nomme.
CREATE TABLE IF NOT EXISTS core.org_mention (
    id              uuid PRIMARY KEY,
    source          text NOT NULL,
    record_key      text NOT NULL,
    content_hash    text NOT NULL,
    document_id     uuid NOT NULL REFERENCES core.document,
    locator         text NOT NULL,
    excerpt         text NOT NULL,
    first_seen      date NOT NULL,
    last_seen       date NOT NULL,
    label           text NOT NULL,
    kind            text,
    identifiers     jsonb NOT NULL DEFAULT '[]',
    attributes      jsonb NOT NULL DEFAULT '{}',
    UNIQUE (source, record_key, content_hash)
);

-- Un fait : fonction exercée, relation entre organismes ou changement de nom.
CREATE TABLE IF NOT EXISTS core.claim (
    id              uuid PRIMARY KEY,
    source          text NOT NULL,
    record_key      text NOT NULL,
    content_hash    text NOT NULL,
    document_id     uuid NOT NULL REFERENCES core.document,
    locator         text NOT NULL,
    excerpt         text NOT NULL,
    first_seen      date NOT NULL,
    last_seen       date NOT NULL,
    kind            text NOT NULL,
    person_id       uuid REFERENCES core.person_mention,
    org_id          uuid REFERENCES core.org_mention,
    other_person_id uuid REFERENCES core.person_mention,  -- élu employeur, par exemple
    other_org_id    uuid REFERENCES core.org_mention,     -- organisme parent, par exemple
    title           text,
    starts_raw      text,
    starts_on       date,
    starts_precision text CHECK (starts_precision IN ('day', 'month', 'year')),
    ends_raw        text,
    ends_on         date,
    ends_precision  text CHECK (ends_precision IN ('day', 'month', 'year')),
    attributes      jsonb NOT NULL DEFAULT '{}',
    UNIQUE (source, record_key, content_hash)
);

-- Un objet public daté : scrutin, amendement, marché, action de lobbying, avis…
CREATE TABLE IF NOT EXISTS core.activity (
    id              uuid PRIMARY KEY,
    source          text NOT NULL,
    record_key      text NOT NULL,
    content_hash    text NOT NULL,
    document_id     uuid NOT NULL REFERENCES core.document,
    locator         text NOT NULL,
    excerpt         text NOT NULL,
    first_seen      date NOT NULL,
    last_seen       date NOT NULL,
    kind            text NOT NULL,
    title           text NOT NULL,
    starts_raw      text,
    starts_on       date,
    starts_precision text CHECK (starts_precision IN ('day', 'month', 'year')),
    ends_raw        text,
    ends_on         date,
    ends_precision  text CHECK (ends_precision IN ('day', 'month', 'year')),
    status          text,
    amount          numeric,
    parent_id       uuid REFERENCES core.activity,
    details         jsonb NOT NULL DEFAULT '{}',
    since_build     bigint NOT NULL DEFAULT 0,  -- le premier calcul qui montre cette ligne
    until_build     bigint,                     -- le premier qui ne la montre plus : une version plus récente l'a remplacée
    UNIQUE (source, record_key, content_hash)
);

CREATE TABLE IF NOT EXISTS core.participation (
    id              uuid PRIMARY KEY,
    source          text NOT NULL,
    record_key      text NOT NULL,
    content_hash    text NOT NULL,
    document_id     uuid NOT NULL REFERENCES core.document,
    locator         text NOT NULL,
    excerpt         text NOT NULL,
    first_seen      date NOT NULL,
    last_seen       date NOT NULL,
    activity_id     uuid NOT NULL REFERENCES core.activity,
    person_id       uuid REFERENCES core.person_mention,
    org_id          uuid REFERENCES core.org_mention,
    role            text NOT NULL,
    value           text,
    CHECK (num_nonnulls(person_id, org_id) = 1),
    since_build     bigint NOT NULL DEFAULT 0,  -- le premier calcul qui montre cette ligne
    until_build     bigint,                     -- le premier qui ne la montre plus : une version plus récente l'a remplacée
    UNIQUE (source, record_key, content_hash)
);

CREATE INDEX IF NOT EXISTS claim_person ON core.claim (person_id);
CREATE INDEX IF NOT EXISTS claim_org ON core.claim (org_id);
CREATE INDEX IF NOT EXISTS claim_other_person ON core.claim (other_person_id) WHERE other_person_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS claim_other_org ON core.claim (other_org_id) WHERE other_org_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS activity_parent ON core.activity (parent_id) WHERE parent_id IS NOT NULL;
-- Les scrutins d'un dossier, les amendements d'un texte, les textes d'un dossier du Sénat.
CREATE INDEX IF NOT EXISTS activity_dossier ON core.activity ((details->>'dossier')) WHERE details->>'dossier' IS NOT NULL;
CREATE INDEX IF NOT EXISTS activity_text ON core.activity ((details->>'texte')) WHERE kind = 'amendement';
CREATE INDEX IF NOT EXISTS activity_effect ON core.activity ((details->>'texte')) WHERE kind = 'entrée en vigueur';
CREATE INDEX IF NOT EXISTS activity_page ON core.activity ((details->>'page')) WHERE kind = 'texte';
-- Les mentions qui portent un numéro officiel : une sur quatre.
CREATE INDEX IF NOT EXISTS org_mention_numbered ON core.org_mention (id) WHERE identifiers <> '[]';
CREATE INDEX IF NOT EXISTS participation_activity ON core.participation (activity_id);
-- Avec le rôle : savoir si un élu a posé une question ne relit pas ses 25 000 votes.
CREATE INDEX IF NOT EXISTS participation_person_role ON core.participation (person_id, role) WHERE person_id IS NOT NULL;
DROP INDEX IF EXISTS core.participation_person;
CREATE INDEX IF NOT EXISTS participation_org ON core.participation (org_id) WHERE org_id IS NOT NULL;
-- Relire un document remplace ses lignes, table par table.
CREATE INDEX IF NOT EXISTS person_mention_document ON core.person_mention (document_id);
CREATE INDEX IF NOT EXISTS org_mention_document ON core.org_mention (document_id);
CREATE INDEX IF NOT EXISTS claim_document ON core.claim (document_id);
CREATE INDEX IF NOT EXISTS activity_document ON core.activity (document_id);
CREATE INDEX IF NOT EXISTS participation_document ON core.participation (document_id);

CREATE TABLE IF NOT EXISTS core.llm_answer (
    input_sha256   text NOT NULL,
    prompt_version text NOT NULL,
    model          text NOT NULL,
    batch_id       text,
    state          text NOT NULL,
    answer         jsonb,
    cost_usd       numeric NOT NULL DEFAULT 0,
    requested_at   timestamptz NOT NULL,
    answered_at    timestamptz,
    PRIMARY KEY (input_sha256, prompt_version, model)
);

CREATE TABLE IF NOT EXISTS core.override (
    first_mention  uuid NOT NULL,
    second_mention uuid NOT NULL,
    decision       text NOT NULL CHECK (decision IN ('réunir', 'séparer')),
    author         text NOT NULL,
    reason         text NOT NULL,
    decided_at     timestamptz NOT NULL,
    CHECK (first_mention < second_mention),
    PRIMARY KEY (first_mention, second_mention)
);

CREATE TABLE IF NOT EXISTS core.withdrawal (
    source       text NOT NULL,
    record_key   text NOT NULL,
    reason       text NOT NULL,
    withdrawn_at timestamptz NOT NULL,
    PRIMARY KEY (source, record_key)
);

CREATE TABLE IF NOT EXISTS core.build (
    id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    started_at  timestamptz NOT NULL,
    finished_at timestamptz,
    state       text NOT NULL CHECK (state IN ('en cours', 'publié', 'bloqué', 'échoué', 'précédent', 'remplacé')),
    message     text,
    measures    jsonb NOT NULL DEFAULT '{}'
);

-- RECONSTRUIT

CREATE TABLE person (
    id          uuid PRIMARY KEY,
    name        text NOT NULL,
    given_names text NOT NULL,
    family_name text NOT NULL,
    usage_name  text,
    level       text NOT NULL CHECK (level IN ('établi', 'probable')),
    overridden  boolean NOT NULL DEFAULT false  -- une décision manuelle s'applique
);

CREATE TABLE person_member (
    mention_id uuid PRIMARY KEY,
    source     text NOT NULL,                   -- clé de la mention, pour un retrait immédiat
    record_key text NOT NULL,
    person_id  uuid NOT NULL REFERENCES person,
    level      text NOT NULL CHECK (level IN ('établi', 'probable')),
    score      double precision,                -- vide pour un lien certain ou une mention seule
    reasons    text[] NOT NULL
);
CREATE INDEX ON person_member (person_id);

CREATE TABLE person_redirect (
    old_id    uuid PRIMARY KEY,
    person_id uuid NOT NULL REFERENCES person
);

CREATE TABLE org (
    id         uuid PRIMARY KEY,
    name       text NOT NULL,
    kind       text,
    sector     text,
    sector_level text CHECK (sector_level IN ('établi', 'probable')),
    sector_reason text,
    sector_proof uuid,                          -- la mention qui l'atteste ; vide : déduit du nom
    siren      text,
    overridden boolean NOT NULL DEFAULT false,  -- une décision manuelle s'applique
    identified boolean NOT NULL                 -- faux : simple libellé, sans référentiel
);

CREATE TABLE org_member (
    mention_id uuid PRIMARY KEY,
    source     text NOT NULL,                   -- clé de la mention, pour un retrait immédiat
    record_key text NOT NULL,
    org_id     uuid NOT NULL REFERENCES org,
    label      text NOT NULL,                   -- le nom lu, à côté des autres noms de la fiche : une école en a 26 000
    level      text NOT NULL CHECK (level IN ('établi', 'probable')),
    score      double precision,
    reasons    text[] NOT NULL
);
CREATE INDEX ON org_member (org_id);

CREATE TABLE org_redirect (
    old_id uuid PRIMARY KEY,
    org_id uuid NOT NULL REFERENCES org
);

CREATE TABLE episode (
    id               uuid PRIMARY KEY,
    person_id        uuid NOT NULL REFERENCES person,
    org_id           uuid REFERENCES org,
    kind             text NOT NULL,
    title            text NOT NULL,
    starts_raw       text,
    starts_on        date,
    starts_precision text,
    ends_raw         text,
    ends_on          date,
    ends_precision   text,
    first_seen       date NOT NULL,              -- première et dernière date où une pièce dit la fonction exercée
    last_seen        date NOT NULL,
    level            text NOT NULL CHECK (level IN ('établi', 'probable')),
    years            integer[] NOT NULL DEFAULT '{}' -- les années où la fonction est certaine
);
CREATE INDEX ON episode (kind);
CREATE INDEX ON episode (person_id);
CREATE INDEX ON episode (org_id);

-- La pièce, le repère et l'extrait sont recopiés : une preuve en ligne ne dépend pas d'une relecture en cours.
CREATE TABLE episode_evidence (
    episode_id  uuid NOT NULL REFERENCES episode,
    claim_id    uuid NOT NULL,
    source      text NOT NULL,                  -- clé du fait, pour un retrait immédiat
    record_key  text NOT NULL,
    document_id uuid NOT NULL,                  -- core.document : URL, empreinte, licence, dates
    page        text,                           -- page publique de la pièce, quand elle existe
    locator     text NOT NULL,
    excerpt     text NOT NULL,
    proves      text[] NOT NULL,                -- personne, fonction, organisme, début, fin
    level       text NOT NULL CHECK (level IN ('établi', 'probable')),
    PRIMARY KEY (episode_id, claim_id)
);
CREATE INDEX ON episode_evidence (claim_id);
-- L'état des 26 000 fonctions d'une grande école se calcule sans ouvrir leurs pièces.
CREATE INDEX ON episode_evidence (episode_id) WHERE 'fin' = ANY (proves);

-- Un lien entre deux fiches. Il repose sur un épisode et ses preuves, sur un fait entre organismes, sur une activité partagée ou, pour un homonyme, sur un score.
CREATE TABLE edge (
    id          uuid PRIMARY KEY,
    kind        text NOT NULL,
    from_kind   text NOT NULL CHECK (from_kind IN ('personne', 'organisme')),
    from_id     uuid NOT NULL,
    to_kind     text NOT NULL CHECK (to_kind IN ('personne', 'organisme')),
    to_id       uuid NOT NULL,
    label       text,
    starts_on   date,
    ends_on     date,
    last_seen   date,                           -- lien entre organismes : dernière édition qui le donne
    years       integer[] NOT NULL DEFAULT '{}', -- les années où le lien est certain. 0 : des activités sans date
    episode_id  uuid REFERENCES episode,
    claim_id    uuid,                           -- le fait, avec sa clé et sa pièce
    source      text,
    record_key  text,
    document_id uuid,
    locator     text,
    excerpt     text,
    score       double precision,
    reasons     text[] NOT NULL DEFAULT '{}',
    activity_id uuid,                           -- la plus récente des activités partagées. Les dates vont de la première à la dernière.
    recent      uuid[],                         -- les trois plus récentes de chaque année
    counts      integer[],                      -- combien d'activités, dans l'ordre de years
    shared      integer,                        -- combien d'activités de ce type
    from_roles  text[],
    to_roles    text[],
    level       text CHECK (level IN ('établi', 'probable')),
    from_crowded boolean NOT NULL DEFAULT false, -- la fiche de départ a trop de liens de ce type pour servir d'étape
    to_crowded  boolean NOT NULL DEFAULT false,
    CHECK (num_nonnulls(episode_id, claim_id, activity_id, score) = 1),
    CHECK (activity_id IS NULL OR num_nonnulls(recent, counts, shared, from_roles, to_roles, level, source, record_key) = 8),
    CHECK (claim_id IS NULL OR num_nonnulls(source, record_key, document_id, locator, excerpt) = 5)
);
-- Avec le type : les quelques rattachements d'une école se trouvent sans lire ses 26 000 fonctions.
CREATE INDEX ON edge (from_id, kind);
CREATE INDEX ON edge (to_id, kind);
CREATE INDEX ON edge (episode_id) WHERE kind = 'travaille pour';

-- Ce qu'une fiche a fait, résumé par type d'activité et par rôle. Les fonctions se lisent dans episode.
CREATE TABLE role_held (
    card_kind text NOT NULL CHECK (card_kind IN ('personne', 'organisme')),
    card_id   uuid NOT NULL,
    kind      text NOT NULL,
    role      text NOT NULL,
    years     integer[] NOT NULL,               -- 0 : des activités sans date
    counts    integer[] NOT NULL,               -- combien d'activités, dans l'ordre de years
    proofs    uuid[] NOT NULL,                  -- la dernière activité de chaque année
    level     text NOT NULL CHECK (level IN ('établi', 'probable')),
    PRIMARY KEY (kind, role, card_id)
);

-- Une personne passée d'un secteur à l'autre, ou entre cabinet et lobbying, avec chaque fonction qu'elle a quittée avant.
CREATE TABLE passage (
    way        text NOT NULL CHECK (way IN ('public-prive', 'prive-public', 'cabinet-lobbying')),
    before_id  uuid NOT NULL,
    after_id   uuid NOT NULL,
    since      date NOT NULL,                   -- le début de la seconde, ou de la première quand l'ordre est inconnu
    left_on    date NOT NULL,                   -- la fin écrite de la première, sinon la dernière pièce qui la dit exercée
    months     integer,                         -- le délai ; vide quand l'ordre est inconnu
    office     text NOT NULL,                   -- le type de la fonction publique
    org_id     uuid,                            -- l'organisme privé, ou celui du représentant d'intérêts
    doubts     text NOT NULL,                   -- ce qui empêche de le dire établi ; vide : rien
    PRIMARY KEY (way, after_id, before_id)
);

CREATE TABLE search_entry (
    kind       text NOT NULL CHECK (kind IN ('personne', 'organisme')),
    entity_id  uuid NOT NULL,
    text       text NOT NULL,                   -- ce qui est affiché
    normalized text NOT NULL,                   -- ce qui est comparé, sans accents
    weight     real NOT NULL,                   -- 1 pour un nom, moins pour une fonction
    PRIMARY KEY (kind, entity_id, normalized)
);
-- Un nom se cherche à une faute près, une fonction par ses mots.
CREATE INDEX ON search_entry USING gin (normalized public.gin_trgm_ops) WHERE weight = 1;
CREATE INDEX ON search_entry USING gin (normalized public.gin_trgm_ops) WHERE weight < 1;
