ALTER TABLE ingestion.declaration_observation DROP CONSTRAINT declaration_observation_filed_precision_check;
ALTER TABLE ingestion.declaration_observation ADD CHECK (filed_precision IN ('second', 'day', 'month', 'year'));

ALTER TABLE ingestion.position_observation
    DROP CONSTRAINT position_observation_effective_from_precision_check,
    DROP CONSTRAINT position_observation_effective_to_precision_check,
    ADD CHECK (effective_from_precision IN ('second', 'day', 'month', 'year')),
    ADD CHECK (effective_to_precision IN ('second', 'day', 'month', 'year'));
