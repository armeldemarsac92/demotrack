CREATE TABLE knowledge.dated_appointment_rule_recheck (
    position_kind text PRIMARY KEY
);

-- A worker with the revised evaluator schedules the affected claims before
-- it consumes the request, in the same transaction as their new decisions.
INSERT INTO knowledge.dated_appointment_rule_recheck (position_kind)
VALUES ('ministerial_cabinet');
