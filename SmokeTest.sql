INSERT INTO vessels (
    imei, vessel_code, vessel_name, vessel_type,
    draft_empty_m, draft_full_m, hopper_capacity_m3,
    ain1_min_mv, ain1_max_mv, draft_at_min_mv_m, draft_at_max_mv_m
)
VALUES (
    '865124072509872', 'GALLE 2001', 'Galle 2001 Split Hopper', 'Split Hopper',
    1.000, 3.500, 2000.00,
    0, 20000, 0.000, 5.500
)
ON CONFLICT (imei) DO NOTHING;

INSERT INTO geofences (name, zone_type, boundary, is_active)
SELECT
    'Sample Dump Zone',
    'DUMP_ZONE',
    ST_GeomFromText('POLYGON((101.25 2.95, 101.30 2.95, 101.30 3.00, 101.25 3.00, 101.25 2.95))', 4326),
    TRUE
WHERE NOT EXISTS (
    SELECT 1 FROM geofences WHERE name = 'Sample Dump Zone'
);

INSERT INTO telemetry_logs (
    vessel_id, recorded_at, position, speed_kmh, heading_deg,
    ain1_mv, draft_meters, ext_voltage_mv, battery_pct, gsm_signal, gnss_fix, is_simulated
)
SELECT
    v.vessel_id,
    NOW(),
    ST_SetSRID(ST_MakePoint(101.27, 2.97), 4326),
    8.50,
    180,
    43,
    0.012,
    11993,
    4,
    4,
    1,
    FALSE
FROM vessels v
WHERE v.vessel_code = 'GALLE 2001';

SELECT
    v.vessel_code,
    v.imei,
    g.name AS geofence_name,
    g.zone_type,
    t.recorded_at,
    t.ain1_mv,
    t.draft_meters,
    ST_Y(t.position) AS latitude,
    ST_X(t.position) AS longitude
FROM telemetry_logs t
JOIN vessels v ON v.vessel_id = t.vessel_id
JOIN geofences g ON ST_Covers(g.boundary, t.position)
WHERE g.is_active = TRUE
ORDER BY t.recorded_at DESC
LIMIT 1;