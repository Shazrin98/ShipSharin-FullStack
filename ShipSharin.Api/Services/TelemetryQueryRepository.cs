using Npgsql;
using NpgsqlTypes;

namespace ShipSharin.Api.Services;

public sealed record VesselStatusDto(
    long VesselId,
    string Imei,
    string VesselCode,
    string VesselName,
    string VesselType,
    decimal DraftEmptyM,
    decimal DraftFullM,
    decimal HopperCapacityM3,
    LatestTelemetryDto? LatestTelemetry
);

public sealed record LatestTelemetryDto(
    long LogId,
    DateTimeOffset RecordedAt,
    double Latitude,
    double Longitude,
    decimal? SpeedKmh,
    short? HeadingDeg,
    decimal? DraftMeters,
    int? Ain1Mv,
    int? ExtVoltageMv,
    short? BatteryPct,
    short? GsmSignal,
    long? TripId,
    bool IsSimulated
);

public sealed record RoutePointDto(
    long LogId,
    DateTimeOffset RecordedAt,
    double Latitude,
    double Longitude,
    decimal? SpeedKmh,
    short? HeadingDeg,
    decimal? DraftMeters,
    long? TripId,
    bool IsSimulated
);

public sealed record GeofenceDto(
    long GeofenceId,
    string Name,
    string ZoneType,
    string GeoJsonGeometry
);

public sealed record TripDto(
    long TripId,
    long VesselId,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    decimal? StartDraftM,
    decimal? EndDraftM,
    decimal? EstimatedDumpM3,
    bool IsSimulated,
    long? ParentTripId
);

public sealed record UpsertVesselRequest(
    string VesselCode,
    string VesselName,
    string VesselType,
    string? Imei,
    decimal DraftEmptyM,
    decimal DraftFullM,
    decimal HopperCapacityM3,
    bool IsActive = true
);

public sealed record AdminVesselDto(
    long VesselId,
    string VesselCode,
    string VesselName,
    string VesselType,
    string? Imei,
    decimal DraftEmptyM,
    decimal DraftFullM,
    decimal HopperCapacityM3,
    bool IsActive
);

public sealed record FleetVesselTripMonitorDto(
    long VesselId,
    string VesselCode,
    string VesselName,
    string VesselType,
    bool IsActive,
    TripDto? ActiveTrip,
    TripDto? LatestTrip,
    int TotalTripsInRange,
    decimal TotalDumpM3InRange
);

public sealed class TelemetryQueryRepository(string connectionString)
{
    public async Task<IReadOnlyList<AdminVesselDto>> GetAllVesselsForAdminAsync(CancellationToken ct)
    {
        const string sql = """
        SELECT vessel_id, vessel_code, vessel_name, vessel_type, imei,
               draft_empty_m, draft_full_m, hopper_capacity_m3, is_active
        FROM vessels
        ORDER BY vessel_id ASC;
        """;

        var list = new List<AdminVesselDto>();
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            list.Add(new AdminVesselDto(
                VesselId: reader.GetInt64(0),
                VesselCode: reader.GetString(1),
                VesselName: reader.GetString(2),
                VesselType: reader.IsDBNull(3) ? "Split Hopper" : reader.GetString(3),
                Imei: reader.IsDBNull(4) ? null : reader.GetString(4),
                DraftEmptyM: reader.GetDecimal(5),
                DraftFullM: reader.GetDecimal(6),
                HopperCapacityM3: reader.GetDecimal(7),
                IsActive: reader.IsDBNull(8) ? true : reader.GetBoolean(8)
            ));
        }

        return list;
    }

    public async Task<IReadOnlyList<FleetVesselTripMonitorDto>> GetFleetMonitorAsync(
        DateTimeOffset? from,
        DateTimeOffset? to,
        bool includeSimulated,
        bool? simulatedOnly,
        CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        var tripConditions = new List<string> { "t.vessel_id = v.vessel_id" };
        if (!includeSimulated)
            tripConditions.Add("t.is_simulated = FALSE");
        else if (simulatedOnly == true)
            tripConditions.Add("t.is_simulated = TRUE");
        if (from.HasValue)
            tripConditions.Add("t.started_at >= @fromUtc");
        if (to.HasValue)
            tripConditions.Add("t.started_at <= @toUtc");

        string scopedTripWhere = string.Join(" AND ", tripConditions);

        string sql = $"""
            SELECT
                v.vessel_id,
                v.vessel_code,
                v.vessel_name,
                v.vessel_type,
                v.is_active,
                act.trip_id, act.status, act.started_at, act.ended_at, act.start_draft_m, act.end_draft_m, act.estimated_dump_m3, act.is_simulated, act.parent_trip_id,
                lat.trip_id, lat.status, lat.started_at, lat.ended_at, lat.start_draft_m, lat.end_draft_m, lat.estimated_dump_m3, lat.is_simulated, lat.parent_trip_id,
                COALESCE(agg.total_trips, 0) AS total_trips,
                COALESCE(agg.total_dump_m3, 0) AS total_dump_m3
            FROM vessels v
            LEFT JOIN LATERAL (
                SELECT t.*
                FROM trips t
                WHERE {scopedTripWhere}
                  AND t.status = 'IN_PROGRESS'
                ORDER BY t.started_at DESC, t.trip_id DESC
                LIMIT 1
            ) act ON TRUE
            LEFT JOIN LATERAL (
                SELECT t.*
                FROM trips t
                WHERE {scopedTripWhere}
                ORDER BY t.started_at DESC, t.trip_id DESC
                LIMIT 1
            ) lat ON TRUE
            LEFT JOIN LATERAL (
                SELECT
                    COUNT(*)::int AS total_trips,
                    COALESCE(SUM(t.estimated_dump_m3), 0) AS total_dump_m3
                FROM trips t
                WHERE {scopedTripWhere}
            ) agg ON TRUE
            WHERE v.is_active = TRUE
            ORDER BY v.vessel_code ASC;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        if (from.HasValue)
            cmd.Parameters.Add("fromUtc", NpgsqlDbType.TimestampTz).Value = from.Value.UtcDateTime;
        if (to.HasValue)
            cmd.Parameters.Add("toUtc", NpgsqlDbType.TimestampTz).Value = to.Value.UtcDateTime;

        static TripDto? ReadTrip(NpgsqlDataReader r, int startCol, long vesselId)
        {
            if (r.IsDBNull(startCol)) return null;
            return new TripDto(
                TripId: r.GetInt64(startCol),
                VesselId: vesselId,
                Status: r.GetString(startCol + 1),
                StartedAt: r.GetFieldValue<DateTimeOffset>(startCol + 2),
                EndedAt: r.IsDBNull(startCol + 3) ? null : r.GetFieldValue<DateTimeOffset>(startCol + 3),
                StartDraftM: r.IsDBNull(startCol + 4) ? null : r.GetDecimal(startCol + 4),
                EndDraftM: r.IsDBNull(startCol + 5) ? null : r.GetDecimal(startCol + 5),
                EstimatedDumpM3: r.IsDBNull(startCol + 6) ? null : r.GetDecimal(startCol + 6),
                IsSimulated: r.GetBoolean(startCol + 7),
                ParentTripId: r.IsDBNull(startCol + 8) ? null : r.GetInt64(startCol + 8)
            );
        }

        var rows = new List<FleetVesselTripMonitorDto>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            long vId = reader.GetInt64(0);
            rows.Add(new FleetVesselTripMonitorDto(
                VesselId: vId,
                VesselCode: reader.GetString(1),
                VesselName: reader.GetString(2),
                VesselType: reader.GetString(3),
                IsActive: reader.GetBoolean(4),
                ActiveTrip: ReadTrip(reader, 5, vId),
                LatestTrip: ReadTrip(reader, 14, vId),
                TotalTripsInRange: reader.GetInt32(23),
                TotalDumpM3InRange: reader.GetDecimal(24)
            ));
        }

        return rows;
    }

    public async Task<long> CreateVesselAsync(UpsertVesselRequest req, CancellationToken ct)
    {
        const string sql = """
        INSERT INTO vessels (
            vessel_code, vessel_name, vessel_type, imei,
            draft_empty_m, draft_full_m, hopper_capacity_m3, is_active
        )
        VALUES (
            @code, @name, @type, @imei,
            @emptyM, @fullM, @capM3, @isActive
        )
        RETURNING vessel_id;
        """;

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
    
        cmd.Parameters.AddWithValue("code", req.VesselCode.Trim());
        cmd.Parameters.AddWithValue("name", req.VesselName.Trim());
        cmd.Parameters.AddWithValue("type", string.IsNullOrWhiteSpace(req.VesselType) ? "Split Hopper" : req.VesselType.Trim());
        cmd.Parameters.AddWithValue("imei", req.Imei!.Trim());
        cmd.Parameters.AddWithValue("emptyM", req.DraftEmptyM);
        cmd.Parameters.AddWithValue("fullM", req.DraftFullM);
        cmd.Parameters.AddWithValue("capM3", req.HopperCapacityM3);
        cmd.Parameters.AddWithValue("isActive", req.IsActive);

        var id = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(id);
    }

    public async Task<bool> UpdateVesselAsync(long vesselId, UpsertVesselRequest req, CancellationToken ct)
    {
        const string sql = """
        UPDATE vessels
        SET vessel_code = @code,
            vessel_name = @name,
            vessel_type = @type,
            imei = @imei,
            draft_empty_m = @emptyM,
            draft_full_m = @fullM,
            hopper_capacity_m3 = @capM3,
            is_active = @isActive
        WHERE vessel_id = @id;
        """;

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);

        cmd.Parameters.AddWithValue("id", vesselId);
        cmd.Parameters.AddWithValue("code", req.VesselCode.Trim());
        cmd.Parameters.AddWithValue("name", req.VesselName.Trim());
        cmd.Parameters.AddWithValue("type", string.IsNullOrWhiteSpace(req.VesselType) ? "Split Hopper" : req.VesselType.Trim());
        cmd.Parameters.AddWithValue("imei", req.Imei!.Trim());
        cmd.Parameters.AddWithValue("emptyM", req.DraftEmptyM);
        cmd.Parameters.AddWithValue("fullM", req.DraftFullM);
        cmd.Parameters.AddWithValue("capM3", req.HopperCapacityM3);
        cmd.Parameters.AddWithValue("isActive", req.IsActive);

        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> DeactivateVesselAsync(long vesselId, CancellationToken ct)
    {
        const string sql = """
        UPDATE vessels
        SET is_active = FALSE
        WHERE vessel_id = @id;
        """;

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", vesselId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<IReadOnlyList<VesselStatusDto>> GetVesselsWithLatestAsync(
        bool includeSimulated, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        string simFilter = includeSimulated ? "" : "AND tl.is_simulated = FALSE";

        string sql = $"""
            SELECT
                v.vessel_id,
                v.imei,
                v.vessel_code,
                v.vessel_name,
                v.vessel_type,
                v.draft_empty_m,
                v.draft_full_m,
                v.hopper_capacity_m3,
                lat_tl.log_id,
                lat_tl.recorded_at,
                ST_Y(lat_tl.position) AS lat,
                ST_X(lat_tl.position) AS lon,
                lat_tl.speed_kmh,
                lat_tl.heading_deg,
                lat_tl.draft_meters,
                lat_tl.ain1_mv,
                lat_tl.ext_voltage_mv,
                lat_tl.battery_pct,
                lat_tl.gsm_signal,
                lat_tl.trip_id,
                lat_tl.is_simulated
            FROM vessels v
            LEFT JOIN LATERAL (
                SELECT
                    tl.log_id,
                    tl.recorded_at,
                    tl.position,
                    tl.speed_kmh,
                    tl.heading_deg,
                    tl.draft_meters,
                    tl.ain1_mv,
                    tl.ext_voltage_mv,
                    tl.battery_pct,
                    tl.gsm_signal,
                    tl.trip_id,
                    tl.is_simulated
                FROM telemetry_logs tl
                WHERE tl.vessel_id = v.vessel_id
                  {simFilter}
                ORDER BY tl.recorded_at DESC, tl.log_id DESC
                LIMIT 1
            ) lat_tl ON TRUE
            WHERE v.is_active = TRUE
            ORDER BY v.vessel_code ASC;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var results = new List<VesselStatusDto>();
        while (await reader.ReadAsync(ct))
        {
            LatestTelemetryDto? latest = reader.IsDBNull(8)
                ? null
                : new LatestTelemetryDto(
                    LogId: reader.GetInt64(8),
                    RecordedAt: reader.GetFieldValue<DateTimeOffset>(9),
                    Latitude: reader.GetDouble(10),
                    Longitude: reader.GetDouble(11),
                    SpeedKmh: reader.IsDBNull(12) ? null : reader.GetDecimal(12),
                    HeadingDeg: reader.IsDBNull(13) ? null : reader.GetInt16(13),
                    DraftMeters: reader.IsDBNull(14) ? null : reader.GetDecimal(14),
                    Ain1Mv: reader.IsDBNull(15) ? null : reader.GetInt32(15),
                    ExtVoltageMv: reader.IsDBNull(16) ? null : reader.GetInt32(16),
                    BatteryPct: reader.IsDBNull(17) ? null : reader.GetInt16(17),
                    GsmSignal: reader.IsDBNull(18) ? null : reader.GetInt16(18),
                    TripId: reader.IsDBNull(19) ? null : reader.GetInt64(19),
                    IsSimulated: reader.GetBoolean(20)
                );

            results.Add(new VesselStatusDto(
                VesselId: reader.GetInt64(0),
                Imei: reader.GetString(1),
                VesselCode: reader.GetString(2),
                VesselName: reader.GetString(3),
                VesselType: reader.GetString(4),
                DraftEmptyM: reader.GetDecimal(5),
                DraftFullM: reader.GetDecimal(6),
                HopperCapacityM3: reader.GetDecimal(7),
                LatestTelemetry: latest
            ));
        }

        return results;
    }

    public async Task<(long GeofenceId, string Name, string ZoneType, bool IsActive)> CreateGeofenceAsync(
    string name,
    string zoneType,
    string polygonWkt,
    CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
        INSERT INTO geofences (name, zone_type, is_active, boundary)
        VALUES (@name, @zoneType, TRUE, ST_GeomFromText(@wkt, 4326))
        RETURNING geofence_id, name, zone_type, is_active;
        """;
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("zoneType", zoneType);
        cmd.Parameters.AddWithValue("wkt", polygonWkt);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);

        return (
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetBoolean(3)
        );
    }

    public async Task<IReadOnlyList<RoutePointDto>> GetRouteAsync(
        long vesselId,
        DateTimeOffset from,
        DateTimeOffset to,
        bool includeSimulated,
        CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        string simFilter = includeSimulated ? "" : "AND is_simulated = FALSE";

        string sql = $"""
            SELECT
                log_id,
                recorded_at,
                ST_Y(position) AS lat,
                ST_X(position) AS lon,
                speed_kmh,
                heading_deg,
                draft_meters,
                trip_id,
                is_simulated
            FROM telemetry_logs
            WHERE vessel_id = @vesselId
              AND recorded_at >= @fromUtc
              AND recorded_at <= @toUtc
              {simFilter}
            ORDER BY recorded_at ASC, log_id ASC;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("vesselId", vesselId);
        cmd.Parameters.Add("fromUtc", NpgsqlDbType.TimestampTz).Value = from.UtcDateTime;
        cmd.Parameters.Add("toUtc", NpgsqlDbType.TimestampTz).Value = to.UtcDateTime;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var points = new List<RoutePointDto>();

        while (await reader.ReadAsync(ct))
        {
            points.Add(new RoutePointDto(
                LogId: reader.GetInt64(0),
                RecordedAt: reader.GetFieldValue<DateTimeOffset>(1),
                Latitude: reader.GetDouble(2),
                Longitude: reader.GetDouble(3),
                SpeedKmh: reader.IsDBNull(4) ? null : reader.GetDecimal(4),
                HeadingDeg: reader.IsDBNull(5) ? null : reader.GetInt16(5),
                DraftMeters: reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                TripId: reader.IsDBNull(7) ? null : reader.GetInt64(7),
                IsSimulated: reader.GetBoolean(8)
            ));
        }

        return points;
    }

    public async Task<bool> UpdateGeofenceAsync(
        long geofenceId,
        string name,
        string zoneType,
        string polygonWkt,
        bool isActive,
        CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE geofences
            SET name = @name,
                zone_type = @zoneType,
                is_active = @isActive,
                boundary = ST_GeomFromText(@wkt, 4326)
            WHERE geofence_id = @geofenceId;
            """;
        cmd.Parameters.AddWithValue("geofenceId", geofenceId);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("zoneType", zoneType);
        cmd.Parameters.AddWithValue("isActive", isActive);
        cmd.Parameters.AddWithValue("wkt", polygonWkt);

        int rows = await cmd.ExecuteNonQueryAsync(ct);
        return rows > 0;
    }

    public async Task<bool> DeleteGeofenceAsync(long geofenceId, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM geofences
            WHERE geofence_id = @geofenceId;
            """;
        cmd.Parameters.AddWithValue("geofenceId", geofenceId);

        int rows = await cmd.ExecuteNonQueryAsync(ct);
        return rows > 0;
    }

    public async Task<IReadOnlyList<GeofenceDto>> GetActiveGeofencesAsync(CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT
                geofence_id,
                name,
                zone_type,
                ST_AsGeoJSON(boundary) AS geojson
            FROM geofences
            WHERE is_active = TRUE
            ORDER BY geofence_id ASC;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var zones = new List<GeofenceDto>();
        while (await reader.ReadAsync(ct))
        {
            zones.Add(new GeofenceDto(
                GeofenceId: reader.GetInt64(0),
                Name: reader.GetString(1),
                ZoneType: reader.GetString(2),
                GeoJsonGeometry: reader.GetString(3)
            ));
        }

        return zones;
    }

    public async Task<IReadOnlyList<TripDto>> GetTripsAsync(
        long? vesselId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        bool includeSimulated,
        CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        var conditions = new List<string>();
        if (!includeSimulated)
            conditions.Add("is_simulated = FALSE");
        if (vesselId.HasValue)
            conditions.Add("vessel_id = @vesselId");
        if (from.HasValue)
            conditions.Add("started_at >= @fromUtc");
        if (to.HasValue)
            conditions.Add("started_at <= @toUtc");

        string whereClause = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";

        string sql = $"""
            SELECT
                trip_id,
                vessel_id,
                status,
                started_at,
                ended_at,
                start_draft_m,
                end_draft_m,
                estimated_dump_m3,
                is_simulated,
                parent_trip_id
            FROM trips
            {whereClause}
            ORDER BY started_at DESC, trip_id DESC;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        if (vesselId.HasValue)
            cmd.Parameters.AddWithValue("vesselId", vesselId.Value);
        if (from.HasValue)
            cmd.Parameters.Add("fromUtc", NpgsqlDbType.TimestampTz).Value = from.Value.UtcDateTime;
        if (to.HasValue)
            cmd.Parameters.Add("toUtc", NpgsqlDbType.TimestampTz).Value = to.Value.UtcDateTime;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var trips = new List<TripDto>();

        while (await reader.ReadAsync(ct))
        {
            trips.Add(new TripDto(
                TripId: reader.GetInt64(0),
                VesselId: reader.GetInt64(1),
                Status: reader.GetString(2),
                StartedAt: reader.GetFieldValue<DateTimeOffset>(3),
                EndedAt: reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                StartDraftM: reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                EndDraftM: reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                EstimatedDumpM3: reader.IsDBNull(7) ? null : reader.GetDecimal(7),
                IsSimulated: reader.GetBoolean(8),
                ParentTripId: reader.IsDBNull(9) ? null : reader.GetInt64(9)
            ));
        }

        return trips;
    }
}