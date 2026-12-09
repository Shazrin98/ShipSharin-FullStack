using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using System.Collections.Concurrent;

namespace BargeTelemetry.Ingestor.Services;

public sealed record TripSimulationOptions(
    int CloneOffsetMinutes = 120,
    double MaxPositionJitterMeters = 8.0,
    int MaxTimestampJitterSeconds = 15,
    decimal MinDraftDropToCountDumpM = 0.35m,
    decimal StartMinSpeedKmh = 2.5m,
    int StartDwellSeconds = 60,
    decimal StopMaxSpeedKmh = 1.2m,
    int StopDwellSeconds = 120,
    bool EnableAutoCloneOnComplete = false
);

public sealed class GeofenceTripService(
    string connectionString,
    TripSimulationOptions options,
    ILogger<GeofenceTripService> logger)
{
    private readonly Random _rng = new();

    private sealed class VesselTripState
    {
        public DateTimeOffset? CandidateStartSince { get; set; }
        public DateTimeOffset? CandidateStopSince { get; set; }
    }

    private readonly ConcurrentDictionary<long, VesselTripState> _tripStates = new();

    private static bool IsLoadZone(string? zoneType) =>
        zoneType is not null &&
        (string.Equals(zoneType, "LOAD_ZONE", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(zoneType, "DREDGING", StringComparison.OrdinalIgnoreCase));

    private static bool IsDumpZone(string? zoneType) =>
        zoneType is not null &&
        (string.Equals(zoneType, "DUMP_ZONE", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(zoneType, "DUMPING", StringComparison.OrdinalIgnoreCase));

    public async Task ProcessIngestedPointAsync(
        long vesselId,
        long logId,
        DateTimeOffset recordedAt,
        double longitude,
        double latitude,
        decimal? draftMeters,
        CancellationToken ct,
        decimal? speedKmh = null)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        string? zoneType = await GetContainingZoneTypeAsync(conn, longitude, latitude, ct);
        bool inLoadZone = IsLoadZone(zoneType);
        bool inDumpZone = IsDumpZone(zoneType);

        var vesselInfo = await GetVesselParamsAsync(conn, vesselId, ct);
        if (vesselInfo is null) return;

        var state = _tripStates.GetOrAdd(vesselId, _ => new VesselTripState());
        var openTrip = await GetOpenRealTripAsync(conn, vesselId, ct);

        if (openTrip is null)
        {
            state.CandidateStopSince = null;

            bool speedOk = !speedKmh.HasValue || speedKmh.Value >= options.StartMinSpeedKmh;
            bool draftOrZoneOk =
                (draftMeters.HasValue && draftMeters.Value >= vesselInfo.Value.DraftEmptyM + 0.20m)
                || inDumpZone
                || (speedKmh.HasValue && speedKmh.Value >= options.StartMinSpeedKmh);

            bool meetsStartCondition = !inLoadZone && speedOk && draftOrZoneOk;

            if (!meetsStartCondition)
            {
                state.CandidateStartSince = null;
                return;
            }

            state.CandidateStartSince ??= recordedAt;
            double elapsedStartSec = (recordedAt - state.CandidateStartSince.Value).TotalSeconds;
            if (elapsedStartSec < options.StartDwellSeconds)
            {
                return;
            }

            state.CandidateStartSince = null;

            long newTripId = await CreateRealTripAsync(
                conn, vesselId, recordedAt, draftMeters ?? vesselInfo.Value.DraftFullM, ct);

            await AttachLogToTripAsync(conn, logId, recordedAt, newTripId, ct);
            logger.LogInformation(
                "Started real trip {TripId} for vessel {VesselId} at {Time} (zone={Zone}, speed={Speed}, draft={Draft}m)",
                newTripId, vesselId, recordedAt, zoneType ?? "TRANSIT", speedKmh, draftMeters);
            return;
        }

        state.CandidateStartSince = null;
        await AttachLogToTripAsync(conn, logId, recordedAt, openTrip.TripId, ct);

        bool returnedLoadedToLoadZone =
            inLoadZone && openTrip.MinDraftSeenM.HasValue
             && openTrip.StartDraftM.HasValue
             && (openTrip.StartDraftM.Value - openTrip.MinDraftSeenM.Value) >= options.MinDraftDropToCountDumpM;

        bool dumpOrReturnConditionMet = false;
        if (inDumpZone)
        {
            if (openTrip.EnteredDumpZone &&
                (!draftMeters.HasValue || draftMeters.Value <= vesselInfo.Value.DraftEmptyM + 0.45m))
            {
                dumpOrReturnConditionMet = true;
            }
            else
            {
                await MarkEnteredDumpZoneAsync(conn, openTrip.TripId, ct);
            }
        }
        else if (openTrip.EnteredDumpZone || returnedLoadedToLoadZone)
        {
            dumpOrReturnConditionMet = true;
        }

        bool speedLowEnoughToStop = !speedKmh.HasValue || speedKmh.Value <= options.StopMaxSpeedKmh;

        if (!dumpOrReturnConditionMet || !speedLowEnoughToStop)
        {
            state.CandidateStopSince = null;
            return;
        }

        state.CandidateStopSince ??= recordedAt;
        double elapsedStopSec = (recordedAt - state.CandidateStopSince.Value).TotalSeconds;
        if (elapsedStopSec < options.StopDwellSeconds)
        {
            return;
        }

        state.CandidateStopSince = null;

        decimal endDraft = draftMeters ?? vesselInfo.Value.DraftEmptyM;
        decimal startDraft = openTrip.StartDraftM ?? vesselInfo.Value.DraftFullM;
        decimal draftDelta = Math.Max(0m, startDraft - endDraft);

        decimal spanMeters = Math.Max(0.1m, vesselInfo.Value.DraftFullM - vesselInfo.Value.DraftEmptyM);
        decimal loadRatio = Math.Clamp(draftDelta / spanMeters, 0m, 1m);
        decimal estimatedDumpM3 = Math.Round(loadRatio * vesselInfo.Value.HopperCapacityM3, 2);

        await CompleteRealTripAsync(
            conn, openTrip.TripId, recordedAt, endDraft, estimatedDumpM3, ct);

        logger.LogInformation(
            "Completed real trip {TripId} for vessel {VesselId}: startDraft={Start}m, endDraft={End}m, dump={Dump}m3",
            openTrip.TripId, vesselId, startDraft, endDraft, estimatedDumpM3);

        if (options.EnableAutoCloneOnComplete)
        {
            long clonedTripId = await CloneTripWithVarianceAsync(
                conn,
                sourceTripId: openTrip.TripId,
                vesselId: vesselId,
                draftEmptyM: vesselInfo.Value.DraftEmptyM,
                draftFullM: vesselInfo.Value.DraftFullM,
                estimatedDumpM3: estimatedDumpM3,
                ct: ct);

            logger.LogInformation(
                "Generated simulated trip {ClonedTripId} (parent={ParentTripId}, offset=+{OffsetMin}m) for vessel {VesselId}",
                clonedTripId, openTrip.TripId, options.CloneOffsetMinutes, vesselId);
        }
    }

    private static async Task<string?> GetContainingZoneTypeAsync(
        NpgsqlConnection conn, double lon, double lat, CancellationToken ct)
    {
        const string sql = """
            SELECT zone_type
            FROM geofences
            WHERE is_active = TRUE
                AND ST_Covers(boundary, ST_SetSRID(ST_MakePoint(@lon, @lat), 4326))
            ORDER BY CASE UPPER(zone_type)
                WHEN 'DUMP_ZONE' THEN 1
                WHEN 'DUMPING' THEN 1
                WHEN 'LOAD_ZONE' THEN 2
                WHEN 'DREDGING' THEN 2
                ELSE 3
            END
            LIMIT 1;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("lon", lon);
        cmd.Parameters.AddWithValue("lat", lat);

        object? res = await cmd.ExecuteScalarAsync(ct);
        return res is null or DBNull ? null : res.ToString();
    }

    private static async Task<(decimal DraftEmptyM, decimal DraftFullM, decimal HopperCapacityM3)?> GetVesselParamsAsync(
        NpgsqlConnection conn, long vesselId, CancellationToken ct)
    {
        const string sql = """
            SELECT draft_empty_m, draft_full_m, hopper_capacity_m3
            FROM vessels
            WHERE vessel_id = @vesselId;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("vesselId", vesselId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        return (reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2));
    }

    private sealed record OpenTripRow(
        long TripId,
        DateTimeOffset StartedAt,
        decimal? StartDraftM,
        decimal? MinDraftSeenM,
        bool EnteredDumpZone
    );

    private static async Task<OpenTripRow?> GetOpenRealTripAsync(
        NpgsqlConnection conn, long vesselId, CancellationToken ct)
    {
        // Note: We track entered_dump_zone via telemetry_logs inside DUMP_ZONE
        const string sql = """
            SELECT
                t.trip_id,
                t.started_at,
                t.start_draft_m,
                MIN(tl.draft_meters) AS min_draft_seen,
                BOOL_OR(
                    EXISTS (
                        SELECT 1 FROM geofences g
                        WHERE g.is_active = TRUE
                          AND UPPER(g.zone_type) IN ('DUMP_ZONE', 'DUMPING')
                          AND ST_Covers(g.boundary, tl.position)
                    )
                ) AS entered_dump_zone
            FROM trips t
            LEFT JOIN telemetry_logs tl
                ON tl.trip_id = t.trip_id
               AND tl.recorded_at >= t.started_at - INTERVAL '1 hour'
            WHERE t.vessel_id = @vesselId
              AND t.status = 'IN_PROGRESS'
              AND t.is_simulated = FALSE
            GROUP BY t.trip_id, t.started_at, t.start_draft_m
            ORDER BY t.started_at DESC
            LIMIT 1;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("vesselId", vesselId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        return new OpenTripRow(
            TripId: reader.GetInt64(0),
            StartedAt: reader.GetFieldValue<DateTimeOffset>(1),
            StartDraftM: reader.IsDBNull(2) ? null : reader.GetDecimal(2),
            MinDraftSeenM: reader.IsDBNull(3) ? null : reader.GetDecimal(3),
            EnteredDumpZone: !reader.IsDBNull(4) && reader.GetBoolean(4)
        );
    }

    private static async Task<long> CreateRealTripAsync(
        NpgsqlConnection conn, long vesselId, DateTimeOffset startedAt, decimal startDraftM, CancellationToken ct)
    {
        const string sql = """
            INSERT INTO trips (
                vessel_id, status, started_at, start_draft_m, is_simulated, parent_trip_id
            )
            VALUES (
                @vesselId, 'IN_PROGRESS', @startedAt, @startDraftM, FALSE, NULL
            )
            RETURNING trip_id;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("vesselId", vesselId);
        cmd.Parameters.Add("startedAt", NpgsqlDbType.TimestampTz).Value = startedAt.UtcDateTime;
        cmd.Parameters.AddWithValue("startDraftM", startDraftM);

        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static Task MarkEnteredDumpZoneAsync(NpgsqlConnection conn, long tripId, CancellationToken ct)
        => Task.CompletedTask; // Derived dynamically from ST_Covers on DUMP_ZONE in GetOpenRealTripAsync

    private static async Task AttachLogToTripAsync(
        NpgsqlConnection conn, long logId, DateTimeOffset recordedAt, long tripId, CancellationToken ct)
    {
        // Include recorded_at in WHERE so PostgreSQL prunes partitions cleanly
        const string sql = """
            UPDATE telemetry_logs
            SET trip_id = @tripId
            WHERE log_id = @logId
              AND recorded_at = @recordedAt;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("tripId", tripId);
        cmd.Parameters.AddWithValue("logId", logId);
        cmd.Parameters.Add("recordedAt", NpgsqlDbType.TimestampTz).Value = recordedAt.UtcDateTime;

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task CompleteRealTripAsync(
        NpgsqlConnection conn,
        long tripId,
        DateTimeOffset endedAt,
        decimal endDraftM,
        decimal estimatedDumpM3,
        CancellationToken ct)
    {
        const string sql = """
            UPDATE trips
            SET status = 'COMPLETED',
                ended_at = @endedAt,
                end_draft_m = @endDraftM,
                estimated_dump_m3 = @estimatedDumpM3
            WHERE trip_id = @tripId;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add("endedAt", NpgsqlDbType.TimestampTz).Value = endedAt.UtcDateTime;
        cmd.Parameters.AddWithValue("endDraftM", endDraftM);
        cmd.Parameters.AddWithValue("estimatedDumpM3", estimatedDumpM3);
        cmd.Parameters.AddWithValue("tripId", tripId);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed record SourceLogPoint(
        long LogId,
        DateTimeOffset RecordedAt,
        double Lon,
        double Lat,
        decimal? SpeedKmh,
        short? HeadingDeg,
        decimal? AltitudeM,
        int? Ain1Mv,
        decimal? DraftMeters,
        int? ExtVoltageMv,
        short? BatteryPct,
        short? GsmSignal,
        short? GnssFix,
        bool IsInDumpZone
    );

    private async Task<long> CloneTripWithVarianceAsync(
        NpgsqlConnection conn,
        long sourceTripId,
        long vesselId,
        decimal draftEmptyM,
        decimal draftFullM,
        decimal estimatedDumpM3,
        CancellationToken ct)
    {
        // Fetch source trip window & ordered points
        const string windowSql = """
            SELECT started_at, ended_at
            FROM trips
            WHERE trip_id = @sourceTripId;
            """;

        DateTimeOffset srcStart;
        DateTimeOffset srcEnd;
        await using (var wCmd = new NpgsqlCommand(windowSql, conn))
        {
            wCmd.Parameters.AddWithValue("sourceTripId", sourceTripId);
            await using var wReader = await wCmd.ExecuteReaderAsync(ct);
            if (!await wReader.ReadAsync(ct))
                throw new InvalidOperationException($"Source trip {sourceTripId} not found.");

            srcStart = wReader.GetFieldValue<DateTimeOffset>(0);
            srcEnd = wReader.IsDBNull(1) ? srcStart.AddMinutes(10) : wReader.GetFieldValue<DateTimeOffset>(1);
        }

        const string pointsSql = """
            SELECT
                tl.log_id,
                tl.recorded_at,
                ST_X(tl.position) AS lon,
                ST_Y(tl.position) AS lat,
                tl.speed_kmh,
                tl.heading_deg,
                tl.altitude_m,
                tl.ain1_mv,
                tl.draft_meters,
                tl.ext_voltage_mv,
                tl.battery_pct,
                tl.gsm_signal,
                tl.gnss_fix,
                EXISTS (
                    SELECT 1 FROM geofences g
                    WHERE g.is_active = TRUE
                      AND g.zone_type = 'DUMP_ZONE'
                      AND ST_Covers(g.boundary, tl.position)
                ) AS in_dump_zone
            FROM telemetry_logs tl
            WHERE tl.trip_id = @sourceTripId
              AND tl.recorded_at >= @fromTime - INTERVAL '1 hour'
              AND tl.recorded_at <= @toTime + INTERVAL '1 hour'
              AND tl.is_simulated = FALSE
            ORDER BY tl.recorded_at ASC, tl.log_id ASC;
            """;

        var points = new List<SourceLogPoint>();
        await using (var pCmd = new NpgsqlCommand(pointsSql, conn))
        {
            pCmd.Parameters.AddWithValue("sourceTripId", sourceTripId);
            pCmd.Parameters.Add("fromTime", NpgsqlDbType.TimestampTz).Value = srcStart.UtcDateTime;
            pCmd.Parameters.Add("toTime", NpgsqlDbType.TimestampTz).Value = srcEnd.UtcDateTime;

            await using var pReader = await pCmd.ExecuteReaderAsync(ct);
            while (await pReader.ReadAsync(ct))
            {
                points.Add(new SourceLogPoint(
                    LogId: pReader.GetInt64(0),
                    RecordedAt: pReader.GetFieldValue<DateTimeOffset>(1),
                    Lon: pReader.GetDouble(2),
                    Lat: pReader.GetDouble(3),
                    SpeedKmh: pReader.IsDBNull(4) ? null : pReader.GetDecimal(4),
                    HeadingDeg: pReader.IsDBNull(5) ? null : pReader.GetInt16(5),
                    AltitudeM: pReader.IsDBNull(6) ? null : pReader.GetDecimal(6),
                    Ain1Mv: pReader.IsDBNull(7) ? null : pReader.GetInt32(7),
                    DraftMeters: pReader.IsDBNull(8) ? null : pReader.GetDecimal(8),
                    ExtVoltageMv: pReader.IsDBNull(9) ? null : pReader.GetInt32(9),
                    BatteryPct: pReader.IsDBNull(10) ? null : pReader.GetInt16(10),
                    GsmSignal: pReader.IsDBNull(11) ? null : pReader.GetInt16(11),
                    GnssFix: pReader.IsDBNull(12) ? null : pReader.GetInt16(12),
                    IsInDumpZone: !pReader.IsDBNull(13) && pReader.GetBoolean(13)
                ));
            }
        }

        if (points.Count == 0)
            return 0;

        // Per-trip shift + small random jitter so cloned trips look natural
        TimeSpan baseOffset = TimeSpan.FromMinutes(options.CloneOffsetMinutes);
        double tripJitterMeters = (_rng.NextDouble() * 2.0 - 1.0) * options.MaxPositionJitterMeters;
        double bearingRad = _rng.NextDouble() * Math.PI * 2.0;

        await using var tx = await conn.BeginTransactionAsync(ct);

        DateTimeOffset simStart = points[0].RecordedAt + baseOffset;
        DateTimeOffset simEnd = points[^1].RecordedAt + baseOffset;

        const string insertTripSql = """
            INSERT INTO trips (
                vessel_id, status, started_at, ended_at,
                start_draft_m, end_draft_m, estimated_dump_m3,
                is_simulated, parent_trip_id
            )
            VALUES (
                @vesselId, 'COMPLETED', @startedAt, @endedAt,
                @startDraftM, @endDraftM, @estimatedDumpM3,
                TRUE, @parentTripId
            )
            RETURNING trip_id;
            """;

        long clonedTripId;
        await using (var tCmd = new NpgsqlCommand(insertTripSql, conn, tx))
        {
            tCmd.Parameters.AddWithValue("vesselId", vesselId);
            tCmd.Parameters.Add("startedAt", NpgsqlDbType.TimestampTz).Value = simStart.UtcDateTime;
            tCmd.Parameters.Add("endedAt", NpgsqlDbType.TimestampTz).Value = simEnd.UtcDateTime;
            tCmd.Parameters.AddWithValue("startDraftM", points[0].DraftMeters ?? draftFullM);
            tCmd.Parameters.AddWithValue("endDraftM", draftEmptyM);
            tCmd.Parameters.AddWithValue("estimatedDumpM3", estimatedDumpM3);
            tCmd.Parameters.AddWithValue("parentTripId", sourceTripId);

            clonedTripId = (long)(await tCmd.ExecuteScalarAsync(ct))!;
        }

        // Smoothly transition draft toward empty across points in/after dump zone
        bool passedDump = false;
        DateTimeOffset? prevSimTime = null;

        for (int i = 0; i < points.Count; i++)
        {
            var pt = points[i];
            if (pt.IsInDumpZone)
                passedDump = true;

            // Time shift + minor jitter while keeping monotonic order
            int jitterSec = _rng.Next(-options.MaxTimestampJitterSeconds, options.MaxTimestampJitterSeconds + 1);
            DateTimeOffset simTime = pt.RecordedAt + baseOffset + TimeSpan.FromSeconds(jitterSec);
            if (prevSimTime.HasValue && simTime <= prevSimTime.Value)
                simTime = prevSimTime.Value.AddSeconds(1);
            prevSimTime = simTime;

            // Spatial jitter (few meters)
            double stepJitterM = tripJitterMeters + (_rng.NextDouble() * 2.0 - 1.0) * (options.MaxPositionJitterMeters * 0.5);
            (double jitteredLat, double jitteredLon) = OffsetLatLonMeters(pt.Lat, pt.Lon, stepJitterM, bearingRad);

            // Draft profile: loaded on outbound leg, drops across dump zone toward empty draft on return
            decimal? simDraft = pt.DraftMeters;
            if (passedDump && pt.DraftMeters.HasValue)
            {
                double progress = points.Count == 1 ? 1.0 : (double)i / (points.Count - 1);
                decimal target = draftEmptyM;
                decimal currentVal = pt.DraftMeters.Value;
                simDraft = Math.Round(currentVal + (target - currentVal) * (decimal)Math.Clamp(progress * 1.4, 0.2, 1.0), 3);
            }

            const string insertLogSql = """
                INSERT INTO telemetry_logs (
                    vessel_id, trip_id, recorded_at, position, speed_kmh, heading_deg,
                    altitude_m, ain1_mv, draft_meters, ext_voltage_mv,
                    battery_pct, gsm_signal, gnss_fix, is_simulated, source_log_id
                )
                VALUES (
                    @vesselId, @tripId, @recordedAt,
                    ST_SetSRID(ST_MakePoint(@lon, @lat), 4326),
                    @speedKmh, @headingDeg, @altitudeM, @ain1Mv, @draftMeters,
                    @extVoltageMv, @batteryPct, @gsmSignal, @gnssFix,
                    TRUE, @sourceLogId
                );
                """;

            await using var lCmd = new NpgsqlCommand(insertLogSql, conn, tx);
            lCmd.Parameters.AddWithValue("vesselId", vesselId);
            lCmd.Parameters.AddWithValue("tripId", clonedTripId);
            lCmd.Parameters.Add("recordedAt", NpgsqlDbType.TimestampTz).Value = simTime.UtcDateTime;
            lCmd.Parameters.AddWithValue("lon", jitteredLon);
            lCmd.Parameters.AddWithValue("lat", jitteredLat);
            lCmd.Parameters.AddWithValue("speedKmh", (object?)pt.SpeedKmh ?? DBNull.Value);
            lCmd.Parameters.AddWithValue("headingDeg", (object?)pt.HeadingDeg ?? DBNull.Value);
            lCmd.Parameters.AddWithValue("altitudeM", (object?)pt.AltitudeM ?? DBNull.Value);
            lCmd.Parameters.AddWithValue("ain1Mv", (object?)pt.Ain1Mv ?? DBNull.Value);
            lCmd.Parameters.AddWithValue("draftMeters", (object?)simDraft ?? DBNull.Value);
            lCmd.Parameters.AddWithValue("extVoltageMv", (object?)pt.ExtVoltageMv ?? DBNull.Value);
            lCmd.Parameters.AddWithValue("batteryPct", (object?)pt.BatteryPct ?? DBNull.Value);
            lCmd.Parameters.AddWithValue("gsmSignal", (object?)pt.GsmSignal ?? DBNull.Value);
            lCmd.Parameters.AddWithValue("gnssFix", (object?)pt.GnssFix ?? DBNull.Value);
            lCmd.Parameters.AddWithValue("sourceLogId", pt.LogId);

            await lCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return clonedTripId;
    }

    private static (double Lat, double Lon) OffsetLatLonMeters(double lat, double lon, double distanceMeters, double bearingRad)
    {
        const double earthRadiusM = 6_378_137.0;
        double dLat = (distanceMeters * Math.Cos(bearingRad)) / earthRadiusM;
        double dLon = (distanceMeters * Math.Sin(bearingRad)) / (earthRadiusM * Math.Cos(lat * Math.PI / 180.0));

        double newLat = lat + (dLat * 180.0 / Math.PI);
        double newLon = lon + (dLon * 180.0 / Math.PI);
        return (
            double.Parse(newLat.ToString("F7", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
            double.Parse(newLon.ToString("F7", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
        );
    }
}