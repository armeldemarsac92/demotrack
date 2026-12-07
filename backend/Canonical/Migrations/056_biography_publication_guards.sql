-- The source supplies a publication identifier and a public permalink. Keep their fingerprints
-- through withdrawals to prevent the same official permalink from being attributed to another publication.
CREATE TABLE ingestion.bercy_publication_permalink (
    permalink_key text PRIMARY KEY CHECK (permalink_key ~ '^[0-9a-f]{64}$'),
    publication_key text NOT NULL CHECK (publication_key ~ '^[0-9a-f]{64}$')
);
