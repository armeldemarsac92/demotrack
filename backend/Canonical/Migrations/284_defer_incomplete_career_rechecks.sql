CREATE TABLE knowledge.lobbying_career_recheck (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    repair_graph boolean NOT NULL
);
