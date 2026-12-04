using Npgsql;
using NpgsqlTypes;

namespace BargeTelemetry.Ingestor.Services;

public sealed record VesselCalibration(
    long VesselId,
    string VesselCode,
    int Ain1MinMv,
    int Ain1MaxMv,
    decimal DraftAtMinMvM,
    decimal DraftAtMaxMvM
);

public sealed class TelemetryRepository(string connectionString)
{
    public async Task<VesselCalibration?> GetVesselByImeiAsync(string imei, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT vessel_id, vessel_code, ain1_min_mv, ain1_max_mv, draft_at_min_mv_m, draft_at_max_mv_m
            FROM vessels
            WHERE imei = @imei AND is_active = TRUE
            LIMIT 1;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("imei", imei);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new VesselCalibration(
            VesselId: reader.GetInt64(0),
            VesselCode: reader.GetString(1),
            Ain1MinMv: reader.GetInt32(2),
            Ain1MaxMv: reader.GetInt32(3),
            DraftAtMinMvM: reader.GetDecimal(4),
            DraftAtMaxMvM: reader.GetDecimal(5)
        );
    }

    public static decimal? ComputeDraftMeters(int? ain1Mv, VesselCalibration vessel)
    {
        if (ain1Mv is null)
            return null;

        if (vessel.Ain1MaxMv == vessel.Ain1MinMv)
            return vessel.DraftAtMinMvM;

        double ratio = (ain1Mv.Value - vessel.Ain1MinMv) / (double)(vessel.Ain1MaxMv - vessel.Ain1MinMv);
        double draft = (double)vessel.DraftAtMinMvM + ratio * (double)(vessel.DraftAtMaxMvM - vessel.DraftAtMinMvM);
        return Math.Round((decimal)draft, 3);
    }

    public async Task<(long LogId, DateTimeOffset RecordedAt)> InsertTelemetryRecordAsync(
        VesselCalibration vessel,
        TeltonikaAvlRecord record,
        int? ain1Mv,
        decimal? draftMeters,
        int? extVoltageMv,
        short? batteryPct,
        short? gsmSignal,
        CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            INSERT INTO telemetry_logs (
                vessel_id, recorded_at, position, speed_kmh, heading_deg,
                altitude_m, ain1_mv, draft_meters, ext_voltage_mv,
                battery_pct, gsm_signal, gnss_fix, is_simulated
            )
            VALUES (
                @vesselId,
                @recordedAt,
                ST_SetSRID(ST_MakePoint(@lon, @lat), 4326),
                @speedKmh,
                @headingDeg,
                @altitudeM,
                @ain1Mv,
                @draftMeters,
                @extVoltageMv,
                @batteryPct,
                @gsmSignal,
                @gnssFix,
                FALSE
            )
            RETURNING log_id, recorded_at;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("vesselId", vessel.VesselId);
        cmd.Parameters.Add("recordedAt", NpgsqlDbType.TimestampTz).Value = record.RecordedAt.UtcDateTime;
        cmd.Parameters.AddWithValue("lon", record.Longitude);
        cmd.Parameters.AddWithValue("lat", record.Latitude);
        cmd.Parameters.AddWithValue("speedKmh", (decimal)record.SpeedKmh);
        cmd.Parameters.AddWithValue("headingDeg", (short)record.AngleDeg);
        cmd.Parameters.AddWithValue("altitudeM", (decimal)record.AltitudeMeters);
        cmd.Parameters.AddWithValue("ain1Mv", (object?)ain1Mv ?? DBNull.Value);
        cmd.Parameters.AddWithValue("draftMeters", (object?)draftMeters ?? DBNull.Value);
        cmd.Parameters.AddWithValue("extVoltageMv", (object?)extVoltageMv ?? DBNull.Value);
        cmd.Parameters.AddWithValue("batteryPct", (object?)batteryPct ?? DBNull.Value);
        cmd.Parameters.AddWithValue("gsmSignal", (object?)gsmSignal ?? DBNull.Value);
        cmd.Parameters.AddWithValue("gnssFix", (short)(record.Satellites > 0 ? 1 : 0));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1));
    }
}