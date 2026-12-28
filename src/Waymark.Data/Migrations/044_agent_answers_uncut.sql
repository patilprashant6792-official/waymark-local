-- An agent's answer has no length limit any more: every reply may be as long as its model can write. A set number of output tokens cut answers
-- off after all their reading was done, because a model's reasoning counts as output too.
ALTER TABLE agents DROP COLUMN max_output_tokens;
