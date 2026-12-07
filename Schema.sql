-- ============================================================================
-- 1. VESSELS & GEOFENCES
-- ============================================================================

CREATE TABLE vessels (
    vessel_id           BIGSERIAL PRIMARY KEY,
    imei                VARCHAR(20) NOT NULL UNIQUE,
    vessel_code         VARCHAR(30) NOT NULL UNIQUE,
    vessel_name         VARCHAR(100) NOT NULL,
    vessel_type         VARCHAR(50) NOT NULL DEFAULT 'Split Hopper',
    draft_empty_m       NUMERIC(6, 3) NOT NULL DEFAULT 1.000,
    draft_full_m        NUMERIC(6, 3) NOT NULL DEFAULT 3.500,
    hopper_capacity_m3  NUMERIC(10, 2) NOT NULL DEFAULT 2000.00,

    -- Flexible AIN1 (mV) -> Draft (meters) linear calibration (tunable post-test)
    ain1_min_mv         INTEGER NOT NULL DEFAULT 0,           -- e.g. 0 mV at min depth
    ain1_max_mv         INTEGER NOT NULL DEFAULT 20000,       -- e.g. 20000 mV (20V) at max calibrated depth
    draft_at_min_mv_m   NUMERIC(6, 3) NOT NULL DEFAULT 0.000, -- e.g. 0.000 m at ain1_min_mv
    draft_at_max_mv_m   NUMERIC(6, 3) NOT NULL DEFAULT 5.500, -- e.g. 5.500 m at ain1_max_mv

    is_active           BOOLEAN NOT NULL DEFAULT TRUE,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE geofences (
    geofence_id         BIGSERIAL PRIMARY KEY,
    name                VARCHAR(100) NOT NULL,
    zone_type           VARCHAR(30) NOT NULL,                 -- 'LOAD_ZONE', 'DUMP_ZONE', 'WORK_AREA'
    boundary            GEOMETRY(Geometry, 4326) NOT NULL,
    is_active           BOOLEAN NOT NULL DEFAULT TRUE,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

ALTER TABLE geofences
    ADD CONSTRAINT chk_geofences_boundary_valid
    CHECK (NOT ST_IsEmpty(boundary) AND ST_IsValid(boundary));

CREATE INDEX idx_geofences_boundary_gist
    ON geofences USING GIST (boundary);


-- ============================================================================
-- 2. TRIPS (REAL + SERVER-CLONED / SIMULATED TRIPS)
-- ============================================================================

CREATE TABLE trips (
    trip_id             BIGSERIAL PRIMARY KEY,
    vessel_id           BIGINT NOT NULL REFERENCES vessels(vessel_id),
    status              VARCHAR(20) NOT NULL DEFAULT 'IN_PROGRESS', -- 'IN_PROGRESS', 'COMPLETED'
    started_at          TIMESTAMPTZ NOT NULL,
    ended_at            TIMESTAMPTZ,
    start_draft_m       NUMERIC(6, 3),
    end_draft_m         NUMERIC(6, 3),
    estimated_dump_m3   NUMERIC(10, 2),
    is_simulated        BOOLEAN NOT NULL DEFAULT FALSE,
    parent_trip_id      BIGINT REFERENCES trips(trip_id),
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX idx_trips_vessel_started
    ON trips (vessel_id, started_at DESC);

CREATE INDEX idx_trips_parent_trip
    ON trips (parent_trip_id)
    WHERE parent_trip_id IS NOT NULL;


-- ============================================================================
-- 3. TELEMETRY LOGS (PARTITIONED BY MONTH ON recorded_at)
-- ============================================================================

CREATE TABLE telemetry_logs (
    log_id              BIGSERIAL,
    vessel_id           BIGINT NOT NULL REFERENCES vessels(vessel_id),
    trip_id             BIGINT REFERENCES trips(trip_id),
    recorded_at         TIMESTAMPTZ NOT NULL,
    received_at         TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    position            GEOMETRY(Point, 4326) NOT NULL,
    speed_kmh           NUMERIC(6, 2),
    heading_deg         SMALLINT,
    altitude_m          NUMERIC(7, 2),
    ain1_mv             INTEGER,
    draft_meters        NUMERIC(6, 3),
    ext_voltage_mv      INTEGER,
    battery_pct         SMALLINT,
    gsm_signal          SMALLINT,
    gnss_fix            SMALLINT,
    is_simulated        BOOLEAN NOT NULL DEFAULT FALSE,
    source_log_id       BIGINT,
    PRIMARY KEY (log_id, recorded_at)
) PARTITION BY RANGE (recorded_at);

CREATE TABLE telemetry_logs_2026_11 PARTITION OF telemetry_logs
    FOR VALUES FROM ('2026-11-01 00:00:00+00') TO ('2026-12-01 00:00:00+00');

CREATE TABLE telemetry_logs_2026_12 PARTITION OF telemetry_logs
    FOR VALUES FROM ('2026-12-01 00:00:00+00') TO ('2027-01-01 00:00:00+00');

CREATE TABLE telemetry_logs_2027_01 PARTITION OF telemetry_logs
    FOR VALUES FROM ('2027-01-01 00:00:00+00') TO ('2027-02-01 00:00:00+00');

CREATE INDEX idx_telemetry_vessel_time
    ON telemetry_logs (vessel_id, recorded_at DESC);

CREATE INDEX idx_telemetry_position_gist
    ON telemetry_logs USING GIST (position);

CREATE INDEX idx_telemetry_trip
    ON telemetry_logs (trip_id, recorded_at)
    WHERE trip_id IS NOT NULL;

CREATE TABLE IF NOT EXISTS users (
    user_id        BIGSERIAL PRIMARY KEY,
    username       TEXT NOT NULL UNIQUE,
    password_hash  TEXT NOT NULL,
    role           TEXT NOT NULL CHECK (role IN ('Standard', 'Admin')),
    is_active      BOOLEAN NOT NULL DEFAULT TRUE,
    created_at     TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
