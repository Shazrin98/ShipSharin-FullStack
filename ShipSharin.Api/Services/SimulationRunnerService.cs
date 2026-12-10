using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Npgsql;
using NpgsqlTypes;
using ShipSharin.Api.Hubs;

namespace ShipSharin.Api.Services;

public sealed record SimulationStartRequest(
    long VesselId,
    string VesselCode,
    string? Corridor = null,
    long? LoadGeofenceId = null,
    long? DumpGeofenceId = null,
    int TripCount = 1,
    int StepDelayMs = 1500,
    int IdleGapMs = 10000,
    DateTimeOffset? ScheduledStartAt = null,
    DateTimeOffset? ScheduledStopAt = null,
    bool CreateTripRecords = true
);

public sealed record SimulationStatusDto(
    long VesselId,
    string VesselCode,
    string Corridor,
    string State, // "Scheduled", "Running", "Idle", "Stopped", "Completed", "Error"
    bool IsRunning,
    int CurrentTrip,
    int TotalTrips,
    int CurrentStep,
    int TotalSteps,
    long? ActiveTripId = null,
    DateTimeOffset? ScheduledStartAt = null,
    DateTimeOffset? ScheduledStopAt = null,
    string? LastError = null,
    int QueueItemIndex = 1,
    int QueueItemTotal = 1
);

public sealed record SimWaypoint(
    double Latitude,
    double Longitude,
    decimal SpeedKmh,
    short HeadingDeg,
    decimal DraftMeters,
    string Stage
);

public sealed record StackedTripItemRequest(
    long? LoadGeofenceId,
    long? DumpGeofenceId,
    int TripCount = 1,
    int StepDelayMs = 1500,
    double IdleGapMinutes = 0,
    DateTimeOffset? ScheduledStartAt = null,
    DateTimeOffset? ScheduledStopAt = null
);

public sealed record StackedSimulationStartRequest(
    long VesselId,
    IReadOnlyList<StackedTripItemRequest> Items,
    bool AppendToExisting = false
);

public sealed class SimulationRunnerService(
    IHubContext<TelemetryHub> hubContext,
    GeofenceTransitionTracker transitionTracker,
    TelemetryQueryRepository repo,
    IConfiguration configuration,
    ILogger<SimulationRunnerService> logger)
{
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _activeRuns = new();
    private readonly ConcurrentDictionary<long, SimulationStatusDto> _statuses = new();
    private readonly ConcurrentDictionary<long, ConcurrentQueue<StackedTripItemRequest>> _queues = new();

    public IReadOnlyList<SimulationStatusDto> GetAllStatuses() =>
    _statuses.Values
        .OrderBy(s => s.VesselCode, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private string GetConnectionString() =>
        configuration.GetConnectionString("Postgres")
        ?? configuration.GetConnectionString("BargeTelemetry")
        ?? configuration.GetConnectionString("DefaultConnection")
        ?? Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
        ?? Environment.GetEnvironmentVariable("ConnectionStrings__BargeTelemetry")
        ?? throw new InvalidOperationException("PostgreSQL connection string not configured.");

    private static bool IsLoadZone(string? zoneType) =>
        zoneType is not null &&
        (string.Equals(zoneType, "LOAD_ZONE", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(zoneType, "DREDGING", StringComparison.OrdinalIgnoreCase));

    private static bool IsDumpZone(string? zoneType) =>
        zoneType is not null &&
        (string.Equals(zoneType, "DUMP_ZONE", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(zoneType, "DUMPING", StringComparison.OrdinalIgnoreCase));

    private async Task<long?> StartSimulatedTripRowAsync(
        long vesselId, DateTimeOffset startedAt, decimal startDraftM, CancellationToken ct)
    {
        const string sql = """
            INSERT INTO trips (vessel_id, status, started_at, start_draft_m, is_simulated, parent_trip_id)
            VALUES (@vesselId, 'IN_PROGRESS', @startedAt, @startDraftM, TRUE, NULL)
            RETURNING trip_id;
            """;

        await using var conn = new NpgsqlConnection(GetConnectionString());
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("vesselId", vesselId);
        cmd.Parameters.Add("startedAt", NpgsqlDbType.TimestampTz).Value = startedAt.UtcDateTime;
        cmd.Parameters.AddWithValue("startDraftM", startDraftM);

        object? res = await cmd.ExecuteScalarAsync(CancellationToken.None);
        return res is long id ? id : res is null or DBNull ? null : Convert.ToInt64(res);
    }

    private async Task CompleteSimulatedTripRowAsync(
        long tripId, DateTimeOffset endedAt, decimal endDraftM, decimal estimatedDumpM3)
    {
        const string sql = """
            UPDATE trips
            SET status = 'COMPLETED',
                ended_at = @endedAt,
                end_draft_m = @endDraftM,
                estimated_dump_m3 = @estimatedDumpM3
            WHERE trip_id = @tripId
              AND status = 'IN_PROGRESS';
            """;

        await using var conn = new NpgsqlConnection(GetConnectionString());
        await conn.OpenAsync(CancellationToken.None);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add("endedAt", NpgsqlDbType.TimestampTz).Value = endedAt.UtcDateTime;
        cmd.Parameters.AddWithValue("endDraftM", endDraftM);
        cmd.Parameters.AddWithValue("estimatedDumpM3", estimatedDumpM3);
        cmd.Parameters.AddWithValue("tripId", tripId);

        await cmd.ExecuteNonQueryAsync(CancellationToken.None);
    }

    public SimulationStatusDto? GetStatus(long vesselId) =>
        _statuses.TryGetValue(vesselId, out var status) ? status : null;

    public bool Stop(long vesselId)
    {
        if (_queues.TryRemove(vesselId, out var q))
        {
            while (q.TryDequeue(out _)) { }
        }

        if (_activeRuns.TryRemove(vesselId, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
            if (_statuses.TryGetValue(vesselId, out var current))
            {
                _statuses[vesselId] = current with { State = "Stopped", IsRunning = false, ActiveTripId = null };
            }
            return true;
        }
        return false;
    }

    public SimulationStatusDto Start(SimulationStartRequest request)
    {
        return TryStartAsync(request, CancellationToken.None).GetAwaiter().GetResult().Status
            ?? new SimulationStatusDto(
                VesselId: request.VesselId,
                VesselCode: request.VesselCode,
                Corridor: (request.Corridor ?? string.Empty).Trim().ToUpperInvariant(),
                State: "Error",
                IsRunning: false,
                CurrentTrip: 0,
                TotalTrips: Math.Clamp(request.TripCount, 1, 20),
                CurrentStep: 0,
                TotalSteps: 0,
                ActiveTripId: null,
                ScheduledStartAt: request.ScheduledStartAt,
                ScheduledStopAt: request.ScheduledStopAt,
                LastError: "Failed to start simulation.");
    }

    private async Task RunLoopAsync(
        long vesselId,
        string vesselCode,
        string corridor,
        int tripCount,
        int delayMs,
        int idleGapMs,
        DateTimeOffset? scheduledStartAt,
        DateTimeOffset? scheduledStopAt,
        bool createTripRecords,
        IReadOnlyList<SimWaypoint> waypoints,
        IReadOnlyList<ActiveGeofenceZone> activeZones,
        CancellationToken ct,
        int queueItemIndex = 1,
        int queueItemTotal = 1,
        bool keepActiveAfterLoop = false)
    {
        long? activeTripId = null;
        decimal currentStartDraft = 3.5m;
        decimal lastDraft = 1.0m;
        int currentTripNum = 0;
        int currentStepNum = 0;

        try
        {
            if (scheduledStartAt.HasValue && scheduledStartAt.Value > DateTimeOffset.UtcNow)
            {
                _statuses[vesselId] = new SimulationStatusDto(
                    vesselId, vesselCode, corridor,
                    State: "Scheduled", IsRunning: true,
                    CurrentTrip: 0, TotalTrips: tripCount,
                    CurrentStep: 0, TotalSteps: waypoints.Count,
                    ActiveTripId: null,
                    ScheduledStartAt: scheduledStartAt,
                    ScheduledStopAt: scheduledStopAt);

                while (DateTimeOffset.UtcNow < scheduledStartAt.Value)
                {
                    ct.ThrowIfCancellationRequested();
                    var remaining = scheduledStartAt.Value - DateTimeOffset.UtcNow;
                    var slice = remaining > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : remaining;
                    if (slice > TimeSpan.Zero)
                    {
                        await Task.Delay(slice, ct);
                    }
                }
            }

            for (int trip = 1; trip <= tripCount; trip++)
            {
                ct.ThrowIfCancellationRequested();
                if (scheduledStopAt.HasValue && DateTimeOffset.UtcNow >= scheduledStopAt.Value)
                    break;

                currentTripNum = trip;
                activeTripId = null;

                for (int step = 0; step < waypoints.Count; step++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (scheduledStopAt.HasValue && DateTimeOffset.UtcNow >= scheduledStopAt.Value)
                        break;

                    currentStepNum = step + 1;
                    var wp = waypoints[step];
                    var now = DateTimeOffset.UtcNow;
                    lastDraft = wp.DraftMeters;

                    if (createTripRecords && activeTripId is null && wp.Stage is not "APPROACH_LOAD" and not "APPROACH_DREDGE")
                    {
                        currentStartDraft = wp.DraftMeters > 1.5m ? wp.DraftMeters : 3.5m;
                        activeTripId = await StartSimulatedTripRowAsync(vesselId, now, currentStartDraft, ct);
                    }

                    _statuses[vesselId] = new SimulationStatusDto(
                        vesselId, vesselCode, corridor,
                        State: "Running", IsRunning: true,
                        CurrentTrip: trip, TotalTrips: tripCount,
                        CurrentStep: step + 1, TotalSteps: waypoints.Count,
                        ActiveTripId: activeTripId,
                        ScheduledStartAt: scheduledStartAt,
                        ScheduledStopAt: scheduledStopAt);

                    var pushPayload = new TelemetryPushDto(
                        vesselId, vesselCode, now,
                        wp.Latitude, wp.Longitude, wp.SpeedKmh, wp.HeadingDeg, wp.DraftMeters,
                        Ain1Mv: wp.DraftMeters > 2.0m ? 3500 : 1200,
                        ExtVoltageMv: 12200, BatteryPct: 100, GsmSignal: 5,
                        TripId: activeTripId, IsSimulated: true);

                    await hubContext.Clients.Group("all_vessels").SendAsync("TelemetryUpdated", pushPayload, ct);
                    await hubContext.Clients.Group($"vessel_{vesselId}").SendAsync("TelemetryUpdated", pushPayload, ct);

                    await transitionTracker.ProcessPointAsync(
                        vesselId, vesselCode, now, isSimulated: true,
                        wp.Latitude, wp.Longitude, activeZones, ct);

                    if (createTripRecords && activeTripId.HasValue && wp.Stage == "DUMPING")
                    {
                        decimal dumpM3 = Math.Round(Math.Max(0m, currentStartDraft - wp.DraftMeters) * 450m, 2);
                        await CompleteSimulatedTripRowAsync(activeTripId.Value, now, wp.DraftMeters, dumpM3);
                        activeTripId = null;
                    }

                    await Task.Delay(delayMs, ct);
                }

                if (createTripRecords && activeTripId.HasValue)
                {
                    decimal dumpM3 = Math.Round(Math.Max(0m, currentStartDraft - lastDraft) * 450m, 2);
                    await CompleteSimulatedTripRowAsync(activeTripId.Value, DateTimeOffset.UtcNow, lastDraft, dumpM3);
                    activeTripId = null;
                }

                if (trip < tripCount && idleGapMs > 0)
                {
                    if (scheduledStopAt.HasValue && DateTimeOffset.UtcNow >= scheduledStopAt.Value)
                        break;

                    _statuses[vesselId] = new SimulationStatusDto(
                        vesselId, vesselCode, corridor,
                        State: "Idle", IsRunning: true,
                        CurrentTrip: trip, TotalTrips: tripCount,
                        CurrentStep: currentStepNum, TotalSteps: waypoints.Count,
                        ActiveTripId: null,
                        ScheduledStartAt: scheduledStartAt,
                        ScheduledStopAt: scheduledStopAt);

                    await Task.Delay(idleGapMs, ct);
                }
            }

            _statuses[vesselId] = new SimulationStatusDto(
                vesselId, vesselCode, corridor,
                State: keepActiveAfterLoop ? "Idle" : "Completed",
                IsRunning: keepActiveAfterLoop,
                CurrentTrip: currentTripNum, TotalTrips: tripCount,
                CurrentStep: currentStepNum, TotalSteps: waypoints.Count,
                ActiveTripId: null,
                ScheduledStartAt: scheduledStartAt,
                ScheduledStopAt: scheduledStopAt,
                QueueItemIndex: queueItemIndex,
                QueueItemTotal: queueItemTotal);
        }
        catch (OperationCanceledException)
        {
            if (createTripRecords && activeTripId.HasValue)
            {
                decimal dumpM3 = Math.Round(Math.Max(0m, currentStartDraft - lastDraft) * 450m, 2);
                await CompleteSimulatedTripRowAsync(activeTripId.Value, DateTimeOffset.UtcNow, lastDraft, dumpM3);
            }

            if (_statuses.TryGetValue(vesselId, out var current))
            {
                _statuses[vesselId] = current with { State = "Stopped", IsRunning = false, ActiveTripId = null };
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Simulation failed for vessel {VesselId}", vesselId);
            if (createTripRecords && activeTripId.HasValue)
            {
                decimal dumpM3 = Math.Round(Math.Max(0m, currentStartDraft - lastDraft) * 450m, 2);
                await CompleteSimulatedTripRowAsync(activeTripId.Value, DateTimeOffset.UtcNow, lastDraft, dumpM3);
            }

            if (_statuses.TryGetValue(vesselId, out var current))
            {
                _statuses[vesselId] = current with { State = "Error", IsRunning = false, ActiveTripId = null, LastError = ex.Message };
            }
        }
        finally
        {
            if (!keepActiveAfterLoop)
            {
                _activeRuns.TryRemove(vesselId, out _);
            }
        }
    }

    public async Task<(bool Ok, string? Error, SimulationStatusDto? Status)> TryStartAsync(
        SimulationStartRequest request,
        CancellationToken ct)
    {
        var zones = await repo.GetActiveGeofencesAsync(ct);
        var activeZones = zones
            .Select(z => new ActiveGeofenceZone(z.GeofenceId, z.Name, z.ZoneType, z.GeoJsonGeometry))
            .ToList();

        ActiveGeofenceZone? loadZone = null;
        ActiveGeofenceZone? dumpZone = null;

        if (request.LoadGeofenceId.HasValue || request.DumpGeofenceId.HasValue)
        {
            if (!request.LoadGeofenceId.HasValue || !request.DumpGeofenceId.HasValue)
            {
                return (false, "Both LoadGeofenceId and DumpGeofenceId are required when selecting by zone ID.", null);
            }

            loadZone = activeZones.FirstOrDefault(z =>
                z.GeofenceId == request.LoadGeofenceId.Value &&
                IsLoadZone(z.ZoneType));

            dumpZone = activeZones.FirstOrDefault(z =>
                z.GeofenceId == request.DumpGeofenceId.Value &&
                IsDumpZone(z.ZoneType));

            if (loadZone is null || dumpZone is null)
            {
                return (false, "Selected Dredging (LOAD_ZONE/DREDGING) or Dumping (DUMP_ZONE/DUMPING) geofence is not active or does not match its zone type.", null);
            }
        }
        else
        {
            string filter = (request.Corridor ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(filter))
            {
                return (false, "Select a Dredging Zone and Dumping Zone, or provide a Corridor name.", null);
            }

            loadZone = activeZones.FirstOrDefault(z =>
                IsLoadZone(z.ZoneType) &&
                z.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

            dumpZone = activeZones.FirstOrDefault(z =>
                IsDumpZone(z.ZoneType) &&
                z.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

            if (loadZone is null || dumpZone is null)
            {
                return (false, $"No active dredging and dumping zone pair found matching '{filter}'.", null);
            }
        }

        var waypoints = BuildWaypointsFromZonePair(loadZone, dumpZone);
        if (waypoints is null)
        {
            return (false, "Could not extract polygon coordinates from the selected geofences.", null);
        }

        string label = !string.IsNullOrWhiteSpace(request.Corridor)
            ? request.Corridor.Trim().ToUpperInvariant()
            : $"{loadZone.Name} -> {dumpZone.Name}";

        int tripCount = Math.Clamp(request.TripCount, 1, 20);
        int delayMs = Math.Clamp(request.StepDelayMs, 300, 15000);
        int idleGapMs = Math.Clamp(request.IdleGapMs, 0, 3600000);

        bool isScheduledFuture = request.ScheduledStartAt.HasValue && request.ScheduledStartAt.Value > DateTimeOffset.UtcNow;
        string initialState = isScheduledFuture ? "Scheduled" : "Running";

        Stop(request.VesselId);

        var cts = new CancellationTokenSource();
        _activeRuns[request.VesselId] = cts;

        var initialStatus = new SimulationStatusDto(
            VesselId: request.VesselId,
            VesselCode: request.VesselCode,
            Corridor: label,
            State: initialState,
            IsRunning: true,
            CurrentTrip: 0,
            TotalTrips: tripCount,
            CurrentStep: 0,
            TotalSteps: waypoints.Count,
            ActiveTripId: null,
            ScheduledStartAt: request.ScheduledStartAt,
            ScheduledStopAt: request.ScheduledStopAt);

        _statuses[request.VesselId] = initialStatus;

        _ = Task.Run(
            () => RunLoopAsync(
                request.VesselId,
                request.VesselCode,
                label,
                tripCount,
                delayMs,
                idleGapMs,
                request.ScheduledStartAt,
                request.ScheduledStopAt,
                request.CreateTripRecords,
                waypoints,
                activeZones,
                cts.Token),
            cts.Token);

        return (true, null, initialStatus);
    }

    public async Task<(bool Ok, string? Error, SimulationStatusDto? Status)> TryStartStackAsync(
        StackedSimulationStartRequest request,
        CancellationToken ct)
    {
        if (request.Items is null || request.Items.Count == 0)
            return (false, "At least one stacked trip item is required.", null);

        var allVessels = await repo.GetAllVesselsForAdminAsync(ct);
        var vessel = allVessels.FirstOrDefault(v => v.VesselId == request.VesselId && v.IsActive);
        if (vessel is null)
            return (false, $"Active vessel {request.VesselId} not found.", null);

        var zones = await repo.GetActiveGeofencesAsync(ct);
        var activeZones = zones
            .Select(z => new ActiveGeofenceZone(z.GeofenceId, z.Name, z.ZoneType, z.GeoJsonGeometry))
            .ToList();

        foreach (var item in request.Items)
        {
            if (item.TripCount is < 1 or > 20)
                return (false, "Each stacked item TripCount must be between 1 and 20.", null);

            if (item.StepDelayMs is < 300 or > 15000)
                return (false, "Each stacked item StepDelayMs must be between 300 and 15000.", null);

            if (!item.LoadGeofenceId.HasValue || !item.DumpGeofenceId.HasValue)
                return (false, "Each stacked item requires both LoadGeofenceId and DumpGeofenceId.", null);

            bool validLoad = activeZones.Any(z => z.GeofenceId == item.LoadGeofenceId.Value && IsLoadZone(z.ZoneType));
            bool validDump = activeZones.Any(z => z.GeofenceId == item.DumpGeofenceId.Value && IsDumpZone(z.ZoneType));
            if (!validLoad || !validDump)
                return (false, "One or more selected Dredging/Dumping geofences are invalid or inactive.", null);
        }

        if (!request.AppendToExisting)
        {
            Stop(request.VesselId);
        }

        var queue = _queues.GetOrAdd(request.VesselId, _ => new ConcurrentQueue<StackedTripItemRequest>());
        foreach (var item in request.Items)
        {
            queue.Enqueue(item);
        }

        if (request.AppendToExisting && _activeRuns.ContainsKey(request.VesselId))
        {
            var current = _statuses.GetValueOrDefault(request.VesselId);
            return (true, null, current);
        }

        var cts = new CancellationTokenSource();
        _activeRuns[request.VesselId] = cts;

        var first = request.Items[0];
        var initialStatus = new SimulationStatusDto(
            VesselId: request.VesselId,
            VesselCode: vessel.VesselCode,
            Corridor: $"Stack ({request.Items.Count} items)",
            State: first.ScheduledStartAt.HasValue && first.ScheduledStartAt.Value > DateTimeOffset.UtcNow ? "Scheduled" : "Running",
            IsRunning: true,
            CurrentTrip: 0,
            TotalTrips: first.TripCount,
            CurrentStep: 0,
            TotalSteps: 6,
            ActiveTripId: null,
            ScheduledStartAt: first.ScheduledStartAt,
            ScheduledStopAt: first.ScheduledStopAt,
            QueueItemIndex: 1,
            QueueItemTotal: request.Items.Count);

        _statuses[request.VesselId] = initialStatus;

        _ = Task.Run(
            () => RunStackLoopAsync(request.VesselId, vessel.VesselCode, cts.Token),
            cts.Token);

        return (true, null, initialStatus);
    }

    private async Task RunStackLoopAsync(long vesselId, string vesselCode, CancellationToken ct)
    {
        int itemIndex = 0;
        try
        {
            while (!ct.IsCancellationRequested &&
                   _queues.TryGetValue(vesselId, out var queue) &&
                   queue.TryDequeue(out var item))
            {
                itemIndex++;
                int totalInBatch = itemIndex + queue.Count;

                var zones = await repo.GetActiveGeofencesAsync(ct);
                var activeZones = zones
                    .Select(z => new ActiveGeofenceZone(z.GeofenceId, z.Name, z.ZoneType, z.GeoJsonGeometry))
                    .ToList();

                var loadZone = activeZones.FirstOrDefault(z => z.GeofenceId == item.LoadGeofenceId && IsLoadZone(z.ZoneType));
                var dumpZone = activeZones.FirstOrDefault(z => z.GeofenceId == item.DumpGeofenceId && IsDumpZone(z.ZoneType));
                if (loadZone is null || dumpZone is null)
                    continue;

                var waypoints = BuildWaypointsFromZonePair(loadZone, dumpZone);
                if (waypoints is null)
                    continue;

                string label = $"{loadZone.Name} -> {dumpZone.Name}";
                int idleGapMs = (int)Math.Clamp(Math.Round(item.IdleGapMinutes * 60_000), 0, 3_600_000);

                await RunLoopAsync(
                    vesselId,
                    vesselCode,
                    label,
                    Math.Clamp(item.TripCount, 1, 20),
                    Math.Clamp(item.StepDelayMs, 300, 15000),
                    idleGapMs,
                    item.ScheduledStartAt,
                    item.ScheduledStopAt,
                    createTripRecords: true,
                    waypoints,
                    activeZones,
                    ct,
                    queueItemIndex: itemIndex,
                    queueItemTotal: totalInBatch,
                    keepActiveAfterLoop: !queue.IsEmpty);

                if (!ct.IsCancellationRequested && !queue.IsEmpty && idleGapMs > 0)
                {
                    if (_statuses.TryGetValue(vesselId, out var current))
                    {
                        _statuses[vesselId] = current with { State = "Idle", IsRunning = true, ActiveTripId = null };
                    }
                    await Task.Delay(idleGapMs, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (_statuses.TryGetValue(vesselId, out var current))
            {
                _statuses[vesselId] = current with { State = "Stopped", IsRunning = false, ActiveTripId = null };
            }
        }
        finally
        {
            _activeRuns.TryRemove(vesselId, out _);
            _queues.TryRemove(vesselId, out _);
        }
    }

    private static IReadOnlyList<SimWaypoint>? BuildWaypointsFromZonePair(
        ActiveGeofenceZone loadZone,
        ActiveGeofenceZone dumpZone)
    {
        if (!TryGetPolygonInteriorPoint(loadZone.GeoJsonGeometry, out double loadLat, out double loadLon) ||
            !TryGetPolygonInteriorPoint(dumpZone.GeoJsonGeometry, out double dumpLat, out double dumpLon))
        {
            return null;
        }

        double midLat = (loadLat + dumpLat) / 2.0;
        double midLon = (loadLon + dumpLon) / 2.0;

        return new SimWaypoint[]
        {
            new(loadLat - 0.0020, loadLon - 0.0020, 8.0m, 45, 1.2m, "APPROACH_LOAD"),
            new(loadLat, loadLon, 3.5m, 65, 3.5m, "LOADING_DREDGING"),
            new(midLat, midLon, 14.0m, 135, 3.5m, "TRANSIT_TO_DUMP"),
            new(dumpLat, dumpLon, 4.0m, 180, 3.5m, "ENTER_DUMP"),
            new(dumpLat, dumpLon, 2.5m, 180, 1.0m, "DUMPING"),
            new(dumpLat + 0.0050, dumpLon, 13.0m, 0, 1.0m, "EXIT_DUMP_RETURN")
        };
    }

    private static IReadOnlyList<SimWaypoint>? BuildWaypointsFromZones(
        string corridor,
        IReadOnlyList<ActiveGeofenceZone> activeZones)
    {
        string filter = corridor.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(filter))
            return null;

        var loadZone = activeZones.FirstOrDefault(z =>
            IsLoadZone(z.ZoneType) &&
            z.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

        var dumpZone = activeZones.FirstOrDefault(z =>
            IsDumpZone(z.ZoneType) &&
            z.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

        if (loadZone is null || dumpZone is null)
            return null;

        return BuildWaypointsFromZonePair(loadZone, dumpZone);
    }

    private static bool TryGetPolygonInteriorPoint(string geoJson, out double lat, out double lon)
    {
        lat = 0;
        lon = 0;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(geoJson);
            var root = doc.RootElement;
            string? type = root.GetProperty("type").GetString();

            System.Text.Json.JsonElement ring;
            if (string.Equals(type, "Polygon", StringComparison.OrdinalIgnoreCase))
            {
                ring = root.GetProperty("coordinates")[0];
            }
            else if (string.Equals(type, "MultiPolygon", StringComparison.OrdinalIgnoreCase))
            {
                ring = root.GetProperty("coordinates")[0][0];
            }
            else
            {
                return false;
            }

            double sumLon = 0;
            double sumLat = 0;
            int count = 0;

            foreach (var pt in ring.EnumerateArray())
            {
                sumLon += pt[0].GetDouble();
                sumLat += pt[1].GetDouble();
                count++;
            }

            if (count == 0)
                return false;

            lon = sumLon / count;
            lat = sumLat / count;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyList<SimWaypoint> BuildCorridorWaypoints(string corridor)
    {
        if (corridor == "MERSING")
        {
            // DREDGING MERSING (around 2.435–2.462 N, 103.838–103.863 E)
            // DUMPING MERSING (2.43333333–2.45000000 N, 104.14166667–104.15833333 E)
            return new SimWaypoint[]
            {
                new(2.43350000, 103.83700000, 8.0m, 45, 1.2m, "APPROACH_DREDGE"),
                new(2.43550000, 103.83950000, 3.5m, 40, 3.5m, "DREDGING"),
                new(2.44100000, 103.98000000, 14.0m, 90, 3.5m, "TRANSIT_TO_DUMP"),
                new(2.44166667, 104.15000000, 4.0m, 90, 3.5m, "ENTER_DUMP"),
                new(2.44166667, 104.15000000, 2.5m, 90, 1.0m, "DUMPING"),
                new(2.45200000, 104.15000000, 13.0m, 270, 1.0m, "EXIT_DUMP_RETURN")
            };
        }

        // Default: KPERLIS
        // DREDGING KPERLIS (around 6.379–6.402 N, 100.056–100.132 E)
        // DUMPING KPERLIS (6.30833333–6.32500000 N, 100.01666667–100.03333333 E)
        return new SimWaypoint[]
        {
            new(6.37750000, 100.05500000, 8.0m, 45, 1.2m, "APPROACH_DREDGE"),
            new(6.39500000, 100.08500000, 3.5m, 65, 3.5m, "DREDGING"),
            new(6.35500000, 100.05500000, 14.0m, 200, 3.5m, "TRANSIT_TO_DUMP"),
            new(6.31666667, 100.02500000, 4.0m, 180, 3.5m, "ENTER_DUMP"),
            new(6.31666667, 100.02500000, 2.5m, 180, 1.0m, "DUMPING"),
            new(6.34000000, 100.02500000, 13.0m, 0, 1.0m, "EXIT_DUMP_RETURN")
        };
    }
}