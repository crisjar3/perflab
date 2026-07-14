-- Single source of truth for the schema + seed. Used by BOTH docker-compose (mounted into
-- /docker-entrypoint-initdb.d/) and the Testcontainers fixtures. All generation runs in-DB via
-- generate_series (no app round-trips) and is idempotent (guarded on an empty events table).
--
-- Star-ish schema: a wide 40M-row `events` FACT table with four one-to-many foreign keys into
-- dimension tables (users, event_types, campaigns, devices) and a many-to-many with `tags` through
-- the `event_tags` join. The baseline Includes the whole graph; the tuned paths project only the
-- columns the DTO shows.
--
-- Row count note: the C# fixtures may rewrite the events `generate_series(1, 40000000)` bound to a
-- smaller number for fast smoke runs (env var PERFLAB_SEED_ROWS). event_tags derives from events, so
-- it scales automatically. docker-compose uses the full 40M as written.

-- Compose waits for this marker instead of pg_isready. The PostgreSQL entrypoint starts a temporary
-- server while initialization scripts run, so pg_isready alone can report healthy before seeding is
-- complete and let the API start against a partial schema.
CREATE TABLE IF NOT EXISTS perflab_seed_state (
    schema_version int PRIMARY KEY,
    completed_at   timestamptz NOT NULL
);

-- ---------- dimension tables (the "one" side) ----------
CREATE TABLE IF NOT EXISTS users (
    id          bigint  PRIMARY KEY,
    name        text    NOT NULL,
    email       text    NOT NULL,
    signup_date timestamptz NOT NULL
);
CREATE TABLE IF NOT EXISTS event_types (
    id          smallint PRIMARY KEY,
    code        text     NOT NULL,
    description text     NOT NULL
);
CREATE TABLE IF NOT EXISTS campaigns (
    id      int  PRIMARY KEY,
    name    text NOT NULL,
    channel text NOT NULL,
    budget  numeric(14,2) NOT NULL
);
CREATE TABLE IF NOT EXISTS devices (
    id          int  PRIMARY KEY,
    os          text NOT NULL,
    browser     text NOT NULL,
    form_factor text NOT NULL
);
CREATE TABLE IF NOT EXISTS tags (
    id   int  PRIMARY KEY,
    name text NOT NULL
);

-- ---------- fact table ----------
CREATE TABLE IF NOT EXISTS events (
    id            bigint        GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    -- hot scalar columns (covered by the index below)
    user_id       bigint        NOT NULL,
    event_type_id smallint      NOT NULL,
    campaign_id   int           NOT NULL,
    device_id     int           NOT NULL,
    amount        numeric(12,2) NOT NULL,
    region        text          NOT NULL,
    created_at    timestamptz   NOT NULL,
    -- cold columns (never projected by the query, NOT in the covering index)
    session_id    uuid          NOT NULL,
    ip_address    text          NOT NULL,
    user_agent    text          NOT NULL,
    referrer      text          NOT NULL,
    payload       jsonb         NOT NULL
);

-- ---------- many-to-many join ----------
CREATE TABLE IF NOT EXISTS event_tags (
    event_id bigint NOT NULL,
    tag_id   int    NOT NULL,
    PRIMARY KEY (event_id, tag_id)
);

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM events LIMIT 1) THEN
        -- dimensions first (small)
        INSERT INTO users (id, name, email, signup_date)
        SELECT g, 'user_' || g, 'user' || g || '@example.com',
               now() - (random() * 1500)::int * interval '1 day'
        FROM generate_series(1, 100000) g;

        INSERT INTO event_types (id, code, description)
        SELECT g, 'TYPE_' || g, 'Event type ' || g
        FROM generate_series(1, 10) g;

        INSERT INTO campaigns (id, name, channel, budget)
        SELECT g, 'Campaign ' || g,
               (ARRAY['search', 'social', 'email', 'display', 'affiliate'])[1 + floor(random() * 5)::int],
               (random() * 100000)::numeric(14, 2)
        FROM generate_series(1, 500) g;

        INSERT INTO devices (id, os, browser, form_factor)
        SELECT g,
               (ARRAY['Windows', 'macOS', 'iOS', 'Android', 'Linux'])[1 + floor(random() * 5)::int],
               (ARRAY['Chrome', 'Safari', 'Firefox', 'Edge'])[1 + floor(random() * 4)::int],
               (ARRAY['mobile', 'desktop', 'tablet'])[1 + floor(random() * 3)::int]
        FROM generate_series(1, 50) g;

        INSERT INTO tags (id, name)
        SELECT g, 'tag-' || g FROM generate_series(1, 40) g;

        -- fact table: 40M events referencing random dimension rows
        INSERT INTO events (user_id, event_type_id, campaign_id, device_id, amount, region, created_at,
                            session_id, ip_address, user_agent, referrer, payload)
        SELECT
            1 + floor(random() * 100000)::bigint,
            1 + floor(random() * 10)::smallint,
            1 + floor(random() * 500)::int,
            1 + floor(random() * 50)::int,
            (random() * 1000)::numeric(12, 2),
            (ARRAY['us-east', 'us-west', 'eu', 'apac', 'latam'])[1 + floor(random() * 5)::int],
            now() - (random() * 365 * 24 * 3600)::int * interval '1 second',
            gen_random_uuid(),
            '10.' || (random() * 255)::int || '.' || (random() * 255)::int || '.' || (random() * 255)::int,
            (ARRAY[
                'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36',
                'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.1 Safari/605.1.15',
                'Mozilla/5.0 (iPhone; CPU iPhone OS 17_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148',
                'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Mobile Safari/537.36',
                'Mozilla/5.0 (X11; Linux x86_64; rv:121.0) Gecko/20100101 Firefox/121.0'
            ])[1 + floor(random() * 5)::int],
            (ARRAY['https://www.google.com/search?q=events', 'https://news.ycombinator.com/',
                   'https://twitter.com/home', 'https://duckduckgo.com/', 'direct'])[1 + floor(random() * 5)::int],
            jsonb_build_object('ab', (ARRAY['a', 'b', 'control'])[1 + floor(random() * 3)::int],
                               'score', (random() * 1000)::int, 'flag', random() > 0.5)
        FROM generate_series(1, 40000000);

        -- many-to-many: ~2 tags per event (ON CONFLICT drops the occasional random collision)
        INSERT INTO event_tags (event_id, tag_id)
        SELECT e.id, 1 + floor(random() * 40)::int
        FROM events e, generate_series(1, 2) g
        ON CONFLICT DO NOTHING;

        -- Foreign keys — the actual relations. Added after the bulk load so the insert isn't slowed
        -- by per-row checks; validation is a one-time scan. Inside the guard so re-runs don't error.
        ALTER TABLE events     ADD CONSTRAINT fk_events_user     FOREIGN KEY (user_id)       REFERENCES users(id);
        ALTER TABLE events     ADD CONSTRAINT fk_events_type     FOREIGN KEY (event_type_id) REFERENCES event_types(id);
        ALTER TABLE events     ADD CONSTRAINT fk_events_campaign FOREIGN KEY (campaign_id)   REFERENCES campaigns(id);
        ALTER TABLE events     ADD CONSTRAINT fk_events_device   FOREIGN KEY (device_id)     REFERENCES devices(id);
        ALTER TABLE event_tags ADD CONSTRAINT fk_et_event        FOREIGN KEY (event_id)      REFERENCES events(id);
        ALTER TABLE event_tags ADD CONSTRAINT fk_et_tag          FOREIGN KEY (tag_id)        REFERENCES tags(id);
    END IF;
END $$;

-- Covering index for the filter + sort + keyset tie-break. Holds every HOT column so the tuned
-- read is index-only; the cold columns are absent on purpose, so the baseline's full-row load
-- falls to the heap.
CREATE INDEX IF NOT EXISTS ix_events_region_type_created
    ON events (region, event_type_id, created_at DESC, id DESC)
    INCLUDE (user_id, campaign_id, device_id, amount);

ANALYZE events;

INSERT INTO perflab_seed_state (schema_version, completed_at)
VALUES (2, clock_timestamp())
ON CONFLICT (schema_version) DO UPDATE
SET completed_at = EXCLUDED.completed_at;
