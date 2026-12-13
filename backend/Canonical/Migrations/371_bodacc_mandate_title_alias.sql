-- Titles as declared to the HATVP that are eligible for BODACC mandate corroboration.
CREATE TABLE ingestion.bodacc_mandate_title_alias (
    normalized_title text PRIMARY KEY CHECK (normalized_title <> '' AND normalized_title = lower(btrim(normalized_title))),
    canonical_title text NOT NULL CHECK (btrim(canonical_title) <> '')
);

INSERT INTO ingestion.bodacc_mandate_title_alias (normalized_title, canonical_title) VALUES
    ('président du ca', 'Président du conseil d’administration'),
    ('président du conseil d''administration', 'Président du conseil d’administration'),
    ('président du conseil d’administration', 'Président du conseil d’administration'),
    ('présidente du ca', 'Présidente du conseil d’administration'),
    ('présidente du conseil d''administration', 'Présidente du conseil d’administration'),
    ('présidente du conseil d’administration', 'Présidente du conseil d’administration'),
    ('président du directoire', 'Président du directoire'),
    ('présidente du directoire', 'Présidente du directoire'),
    ('directeur général', 'Directeur général'),
    ('directrice générale', 'Directrice générale'),
    ('président', 'Président'),
    ('présidente', 'Présidente');

ANALYZE ingestion.bodacc_mandate_title_alias;
