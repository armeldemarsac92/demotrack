CREATE TABLE IF NOT EXISTS knowledge.concept_decision_question (
    reuse_key text PRIMARY KEY CHECK (reuse_key ~ '^[0-9a-f]{64}$'),
    contract_version text NOT NULL CHECK (contract_version <> ''),
    prompt_version text NOT NULL CHECK (prompt_version <> ''),
    left_label text NOT NULL CHECK (left_label <> ''),
    left_scope text NOT NULL,
    right_label text NOT NULL CHECK (right_label <> ''),
    right_scope text NOT NULL,
    enqueued_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    result_attempt_id uuid REFERENCES knowledge.document_analysis_attempt (id),
    probability numeric CHECK (probability BETWEEN 0 AND 1),
    refused boolean NOT NULL DEFAULT false,
    CHECK (NOT refused OR probability IS NULL),
    CHECK ((result_attempt_id IS NOT NULL) = (probability IS NOT NULL OR refused))
);

-- An anonymous question is authorized directly by its attempt, without a document.
CREATE TABLE knowledge.analysis_question_authorization (
    attempt_id uuid PRIMARY KEY REFERENCES knowledge.document_analysis_attempt (id),
    destination text NOT NULL CHECK (destination ~ '^[0-9a-f]{64}$'),
    reference text NOT NULL CHECK (reference <> ''),
    recorded_at timestamptz NOT NULL DEFAULT statement_timestamp()
);

-- Historical databases can already have the V catalog. Preserve its codes.
CREATE TABLE IF NOT EXISTS ingestion.position_type (
    code text PRIMARY KEY CHECK (code ~ '[^[:space:]]'),
    label text NOT NULL CHECK (label ~ '[^[:space:]]'),
    normalized_label text UNIQUE,
    origin text NOT NULL CHECK (origin IN ('known', 'observed', 'openai'))
);

INSERT INTO ingestion.position_type (code, label, normalized_label, origin) VALUES
    ('administrative_assignment', 'Affectation administrative', 'affectation administrative', 'known'),
    ('ministerial_cabinet', 'Fonction en cabinet ministériel', 'fonction en cabinet ministeriel', 'known'),
    ('ministerial_office', 'Fonction ministérielle', 'fonction ministerielle', 'known'),
    ('parliamentary_collaboration', 'Collaboration parlementaire', 'collaboration parlementaire', 'known'),
    ('professional_affiliation', 'Affiliation professionnelle', 'affiliation professionnelle', 'known'),
    ('public_mandate', 'Mandat public', 'mandat public', 'known')
ON CONFLICT DO NOTHING;

-- The old triggers registered masked rows and retained the first spelling
-- even after its proof disappeared. Preserve the existing V catalogue.
DROP TRIGGER IF EXISTS register_position_types_after_insert ON ingestion.position_observation;
DROP TRIGGER IF EXISTS prune_proposed_position_types ON ingestion.position_observation;
ALTER TABLE ingestion.position_observation ADD COLUMN position_type_label text;

CREATE EXTENSION IF NOT EXISTS unaccent WITH SCHEMA public;
CREATE OR REPLACE FUNCTION ingestion.position_type_label_key(label text) RETURNS text
LANGUAGE sql STABLE STRICT PARALLEL SAFE AS $$
    SELECT NULLIF(btrim(regexp_replace(lower(public.unaccent('public.unaccent', label)), '[^[:alnum:]]+', ' ', 'g')), '');
$$;

-- Proposals are evidence of a type only while the supporting roles are public.
-- Older observations can still refer to an explicitly stored V label.
CREATE VIEW ingestion.available_position_type AS
WITH used AS (
    SELECT p.position_kind AS code, min(p.position_type_label COLLATE "C") AS proposal
    FROM ingestion.position_observation p JOIN ingestion.public_observation o ON o.id = p.observation_id
    WHERE o.visibility = 'public' AND p.position_kind ~ '[^[:space:]_]'
    GROUP BY p.position_kind
), types AS (
    SELECT code, label, origin FROM ingestion.position_type WHERE origin = 'known'
    UNION ALL
    SELECT u.code,
           CASE WHEN u.code ~ '^openai_[0-9a-f]{64}$' THEN coalesce(u.proposal, t.label)
                ELSE coalesce(t.label, replace(u.code, '_', ' ')) END,
           CASE WHEN u.code ~ '^openai_[0-9a-f]{64}$' THEN 'openai' ELSE 'observed' END
    FROM used u LEFT JOIN ingestion.position_type t ON t.code = u.code
    WHERE t.origin IS DISTINCT FROM 'known'
)
SELECT code, label, origin, ingestion.position_type_label_key(label) AS normalized_label
FROM types WHERE label IS NOT NULL;
