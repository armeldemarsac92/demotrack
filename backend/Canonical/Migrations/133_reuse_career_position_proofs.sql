CREATE VIEW read_model.career_position_sector_value AS
SELECT fact.observation_id, fact.source, fact.revision,
       CASE WHEN fact.documented_sector = 'unknown' AND verified.private_sector THEN 'private'
            ELSE fact.documented_sector END AS sector,
       fact.documented_sector = 'unknown' AND verified.private_sector IS TRUE AS uses_notices
FROM read_model.career_fact AS fact
LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
    AS verified ON true;

CREATE OR REPLACE VIEW read_model.career_position_sector AS
SELECT value.observation_id, value.sector
FROM read_model.career_position_sector_value AS value
WHERE read_model.career_edition_is_current(value.source, value.revision)
  AND read_model.career_position_is_public(value.observation_id);
