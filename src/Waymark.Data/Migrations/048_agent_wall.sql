-- The wall: what agents report to the owner as worth their time, each question for the owner once however often it is asked, and the owner's words back.
-- It takes over from agent_points (045): a point belonged to one agent and one wording, a question belongs to the workspace.

-- What an agent, or Waymark itself, reported. A post outlives its run and its agent, whose name it keeps.
CREATE TABLE IF NOT EXISTS wall_posts (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    workspace     TEXT    NOT NULL DEFAULT '',
    agent_id      INTEGER REFERENCES agents (id) ON DELETE SET NULL,
    agent_name    TEXT    NOT NULL,
    task_id       INTEGER REFERENCES agent_tasks (id) ON DELETE SET NULL,
    kind          TEXT    NOT NULL CHECK (kind IN ('done', 'found', 'warning', 'system')),
    title         TEXT    NOT NULL CHECK (length(title) BETWEEN 1 AND 160),
    body          TEXT    NOT NULL DEFAULT '' CHECK (length(body) <= 2000),
    status        TEXT    NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'published', 'held', 'joined', 'unreviewed')),
    reason        TEXT,
    joined_to     INTEGER REFERENCES wall_posts (id) ON DELETE SET NULL,
    owner_verdict TEXT    CHECK (owner_verdict IN ('post', 'right')),
    repeat_key    TEXT,
    repeats       INTEGER NOT NULL DEFAULT 1,
    submitted_utc TEXT    NOT NULL,
    published_utc TEXT,
    activity_utc  TEXT    NOT NULL
) STRICT;

CREATE INDEX IF NOT EXISTS ix_wall_posts_status ON wall_posts (status, activity_utc DESC, id DESC);
CREATE INDEX IF NOT EXISTS ix_wall_posts_task ON wall_posts (task_id) WHERE task_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_wall_posts_agent ON wall_posts (agent_id) WHERE agent_id IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_wall_posts_repeat ON wall_posts (repeat_key) WHERE repeat_key IS NOT NULL;

-- A question for the owner. answer_task_id has no foreign key: it outlives the run that acted on the answer.
CREATE TABLE IF NOT EXISTS wall_questions (
    id               INTEGER PRIMARY KEY AUTOINCREMENT,
    workspace        TEXT    NOT NULL DEFAULT '',
    text             TEXT    NOT NULL CHECK (length(text) BETWEEN 1 AND 1000),
    text_key         TEXT    NOT NULL,
    status           TEXT    NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'answered', 'resolved', 'dismissed', 'muted')),
    blocking         INTEGER NOT NULL DEFAULT 0 CHECK (blocking IN (0, 1)),
    options          TEXT,
    times_asked      INTEGER NOT NULL DEFAULT 0,
    hidden_asks      INTEGER NOT NULL DEFAULT 0,
    answer           TEXT,
    answered_utc     TEXT,
    answer_task_id   INTEGER,
    answer_failed    TEXT,
    reasked          INTEGER NOT NULL DEFAULT 0 CHECK (reasked IN (0, 1)),
    snooze_until_utc TEXT,
    post_id          INTEGER REFERENCES wall_posts (id) ON DELETE SET NULL,
    created_utc      TEXT    NOT NULL,
    last_asked_utc   TEXT    NOT NULL,
    closed_utc       TEXT
) STRICT;

-- One live question for a wording in a workspace; one that is closed can be asked anew.
CREATE UNIQUE INDEX IF NOT EXISTS ux_wall_questions_live ON wall_questions (workspace, text_key) WHERE status IN ('open', 'answered', 'muted');
CREATE INDEX IF NOT EXISTS ix_wall_questions_status ON wall_questions (status, last_asked_utc DESC, id DESC);
CREATE INDEX IF NOT EXISTS ix_wall_questions_answer ON wall_questions (answer_task_id) WHERE answer_task_id IS NOT NULL;

-- Every time an agent asked. Without a verdict it waits for the agent that keeps the wall.
CREATE TABLE IF NOT EXISTS wall_asks (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    question_id INTEGER REFERENCES wall_questions (id) ON DELETE CASCADE,
    workspace   TEXT    NOT NULL DEFAULT '',
    agent_id    INTEGER REFERENCES agents (id) ON DELETE SET NULL,
    agent_name  TEXT    NOT NULL,
    task_id     INTEGER REFERENCES agent_tasks (id) ON DELETE SET NULL,
    text        TEXT    NOT NULL CHECK (length(text) BETWEEN 1 AND 1000),
    text_key    TEXT    NOT NULL,
    source      TEXT    NOT NULL CHECK (source IN ('tool', 'report', 'import')),
    blocking    INTEGER NOT NULL DEFAULT 0 CHECK (blocking IN (0, 1)),
    options     TEXT,
    verdict     TEXT    CHECK (verdict IN ('exact', 'named', 'new', 'same', 'restated', 'notquestion', 'fallback')),
    reason      TEXT,
    asked_utc   TEXT    NOT NULL,
    decided_utc TEXT
) STRICT;

CREATE INDEX IF NOT EXISTS ix_wall_asks_waiting ON wall_asks (asked_utc, id) WHERE verdict IS NULL;
CREATE INDEX IF NOT EXISTS ix_wall_asks_question ON wall_asks (question_id, asked_utc DESC) WHERE question_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_wall_asks_words ON wall_asks (workspace, text_key);
CREATE INDEX IF NOT EXISTS ix_wall_asks_task ON wall_asks (task_id) WHERE task_id IS NOT NULL;
-- A run counts once for a question, however often it says it.
CREATE UNIQUE INDEX IF NOT EXISTS ux_wall_asks_once ON wall_asks (question_id, task_id) WHERE question_id IS NOT NULL AND task_id IS NOT NULL;

-- The owner's comments on a post and the agent's replies. task_id has no foreign key: the reply outlives its run.
CREATE TABLE IF NOT EXISTS wall_comments (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    post_id     INTEGER NOT NULL REFERENCES wall_posts (id) ON DELETE CASCADE,
    author      TEXT    NOT NULL CHECK (author IN ('owner', 'agent')),
    text        TEXT    NOT NULL CHECK (length(text) BETWEEN 1 AND 20000),
    task_id     INTEGER,
    reply_to    INTEGER REFERENCES wall_comments (id) ON DELETE CASCADE,
    status      TEXT    NOT NULL DEFAULT 'sent' CHECK (status IN ('sent', 'replied', 'failed', 'reply')),
    error       TEXT,
    created_utc TEXT    NOT NULL
) STRICT;

CREATE INDEX IF NOT EXISTS ix_wall_comments_post ON wall_comments (post_id, id);
CREATE INDEX IF NOT EXISTS ix_wall_comments_task ON wall_comments (task_id) WHERE task_id IS NOT NULL;

-- What the owner is told about, in the order it happened, and how far they have seen it: one row, one owner.
CREATE TABLE IF NOT EXISTS wall_events (
    no          INTEGER PRIMARY KEY AUTOINCREMENT,
    kind        TEXT    NOT NULL CHECK (kind IN ('post', 'question', 'repeat', 'reply', 'replyfailed', 'cameback')),
    post_id     INTEGER REFERENCES wall_posts (id) ON DELETE CASCADE,
    question_id INTEGER REFERENCES wall_questions (id) ON DELETE CASCADE,
    comment_id  INTEGER REFERENCES wall_comments (id) ON DELETE CASCADE,
    at_utc      TEXT    NOT NULL
) STRICT;

CREATE INDEX IF NOT EXISTS ix_wall_events_post ON wall_events (post_id) WHERE post_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_wall_events_question ON wall_events (question_id) WHERE question_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_wall_events_comment ON wall_events (comment_id) WHERE comment_id IS NOT NULL;

CREATE TABLE IF NOT EXISTS wall_place (
    id     INTEGER PRIMARY KEY CHECK (id = 1),
    no     INTEGER NOT NULL,
    at_utc TEXT    NOT NULL
) STRICT;

-- The points that are open wait to be merged into the questions they are, the oldest first. One whose answer an agent acts on now is a question already.
INSERT INTO wall_asks (workspace, agent_id, agent_name, task_id, text, text_key, source, asked_utc)
SELECT p.workspace, p.agent_id, a.name, p.task_id, p.text, p.text_key, 'import', p.seen_utc
FROM agent_points p JOIN agents a ON a.id = p.agent_id
WHERE p.status = 'open' OR (p.status = 'answered' AND COALESCE(p.answer_task_id, 0) NOT IN (SELECT id FROM agent_tasks WHERE status IN ('queued', 'running')))
ORDER BY p.seen_utc, p.id;

INSERT OR IGNORE INTO wall_questions (workspace, text, text_key, status, times_asked, answer, answered_utc, answer_task_id, created_utc, last_asked_utc)
SELECT p.workspace, p.text, p.text_key, 'answered', 1, p.answer, p.seen_utc, p.answer_task_id, p.created_utc, p.seen_utc
FROM agent_points p
WHERE p.status = 'answered' AND p.answer_task_id IN (SELECT id FROM agent_tasks WHERE status IN ('queued', 'running'))
ORDER BY p.id;

INSERT INTO wall_asks (question_id, workspace, agent_id, agent_name, task_id, text, text_key, source, verdict, asked_utc, decided_utc)
SELECT q.id, p.workspace, p.agent_id, a.name, p.task_id, p.text, p.text_key, 'import', 'new', p.seen_utc, p.seen_utc
FROM wall_questions q JOIN agent_points p ON p.answer_task_id = q.answer_task_id JOIN agents a ON a.id = p.agent_id;

-- The trigger names agent_points, so it goes first.
DROP TRIGGER IF EXISTS trg_agent_tasks_ended;
DROP TABLE IF EXISTS agent_points;

-- Every way a task can end passes here (see 045). The run gets its number on the trail; an answered question closes, or comes back when its run did not
-- end well or asked again; the owner's comment gets its reply, or the reason there is none; and a report of a run that did not finish is not posted.
CREATE TRIGGER trg_agent_tasks_ended
AFTER UPDATE OF status ON agent_tasks
WHEN NEW.status IN ('succeeded', 'failed', 'cancelled') AND OLD.status IN ('queued', 'running')
BEGIN
    INSERT INTO agent_trail (task_id) VALUES (NEW.id);

    INSERT INTO wall_events (kind, question_id, at_utc)
    SELECT 'cameback', id, COALESCE(NEW.finished_utc, NEW.created_utc) FROM wall_questions
    WHERE answer_task_id = NEW.id AND status = 'answered' AND (NEW.status <> 'succeeded' OR reasked = 1);
    UPDATE wall_questions
    SET status = CASE WHEN NEW.status = 'succeeded' AND reasked = 0 THEN 'resolved' ELSE 'open' END,
        closed_utc = CASE WHEN NEW.status = 'succeeded' AND reasked = 0 THEN COALESCE(NEW.finished_utc, NEW.created_utc) END,
        answer_failed = CASE WHEN NEW.status <> 'succeeded' THEN COALESCE(substr(NEW.error, 1, 1000), 'Its run did not finish.') WHEN reasked = 1 THEN 'It asks again.' END,
        reasked = 0
    WHERE answer_task_id = NEW.id AND status = 'answered';

    INSERT INTO wall_comments (post_id, author, text, task_id, reply_to, status, created_utc)
    SELECT post_id, 'agent', COALESCE(NULLIF(substr(trim(COALESCE(NEW.summary, '')), 1, 20000), ''), 'It finished without words.'), NEW.id, id, 'reply', COALESCE(NEW.finished_utc, NEW.created_utc)
    FROM wall_comments WHERE task_id = NEW.id AND author = 'owner' AND status = 'sent' AND NEW.status = 'succeeded';
    INSERT INTO wall_events (kind, post_id, comment_id, at_utc)
    SELECT CASE WHEN NEW.status = 'succeeded' THEN 'reply' ELSE 'replyfailed' END, post_id, id, COALESCE(NEW.finished_utc, NEW.created_utc)
    FROM wall_comments WHERE task_id = NEW.id AND author = 'owner' AND status = 'sent';
    UPDATE wall_posts SET activity_utc = COALESCE(NEW.finished_utc, NEW.created_utc)
    WHERE id IN (SELECT post_id FROM wall_comments WHERE task_id = NEW.id AND author = 'owner' AND status = 'sent');
    UPDATE wall_comments
    SET status = CASE WHEN NEW.status = 'succeeded' THEN 'replied' ELSE 'failed' END,
        error = CASE WHEN NEW.status <> 'succeeded' THEN COALESCE(substr(NEW.error, 1, 1000), 'Its run did not finish.') END
    WHERE task_id = NEW.id AND author = 'owner' AND status = 'sent';

    UPDATE wall_posts SET status = 'held', reason = 'Its run did not finish.'
    WHERE task_id = NEW.id AND status = 'pending' AND NEW.status <> 'succeeded';
END;

-- Work that goes away before it ended (its agent was deleted) never passes the trigger above.
CREATE TRIGGER trg_agent_tasks_gone
BEFORE DELETE ON agent_tasks
WHEN OLD.status IN ('queued', 'running')
BEGIN
    UPDATE wall_questions SET status = 'open', reasked = 0, answer_failed = 'The agent that worked on it is gone.' WHERE answer_task_id = OLD.id AND status = 'answered';
    UPDATE wall_comments SET status = 'failed', error = 'The agent is gone.' WHERE task_id = OLD.id AND author = 'owner' AND status = 'sent';
    UPDATE wall_posts SET status = 'held', reason = 'Its run did not finish.' WHERE task_id = OLD.id AND status = 'pending';
END;

-- What a deleted agent asked and nobody has looked at yet goes with it. Its questions and posts stay, under its name.
CREATE TRIGGER trg_agents_wall
BEFORE DELETE ON agents
BEGIN
    DELETE FROM wall_asks WHERE agent_id = OLD.id AND verdict IS NULL;
END;
