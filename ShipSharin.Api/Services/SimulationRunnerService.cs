using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using ShipSharin.Api.Hubs;

namespace ShipSharin.Api.Services;

public sealed record SimulationStartRequest(
    long VesselId,
    string VesselCode,
    string? Corridor = null,
    long? LoadGeofenceId = null,
    long? DumpGeofenceId = null,
    int TripCount = 3,
    int StepDelayMs = 1500
);

public sealed record SimulationStatusDto(
    long VesselId,
    string VesselCode,
    string Corridor,
    bool IsRunning,
    int CurrentTrip,
    int TotalTrips,
    int CurrentStep,
    int TotalSteps,
    string? LastError = null
);

public sealed record SimWaypoint(
    double Latitude,
    double Longitude,
    decimal SpeedKmh,
    short HeadingDeg,
    decimal DraftMeters,
    string Stage
);

public sealed class SimulationRunnerService(
    IHubContext<TelemetryHub> hubContext,
    GeofenceTransitionTracker transitionTracker,
    TelemetryQueryRepository repo,
    ILogger<SimulationRunnerService> logger)
{
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _activeRuns = new();
    private readonly ConcurrentDictionary<long, SimulationStatusDto> _statuses = new();

    public SimulationStatusDto? GetStatus(long vesselId) =>
        _statuses.TryGetValue(vesselId, out var status) ? status : null;

    public bool Stop(long vesselId)
    {
        if (_activeRuns.TryRemove(vesselId, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
            if (_statuses.TryGetValue(vesselId, out var current))
            {
                _statuses[vesselId] = current with { IsRunning = false };
            }
            return true;
        }
        return false;
    }

    public SimulationStatusDto Start(SimulationStartRequest request)
    {
        return TryStartAsync(request, CancellationToken.None).GetAwaiter().GetResult().Status
            ?? new SimulationStatusDto(
                request.VesselId,
                request.VesselCode,
                (request.Corridor ?? string.Empty).Trim().ToUpperInvariant(),
                IsRunning: false,
                CurrentTrip: 0,
                TotalTrips: Math.Clamp(request.TripCount, 1, 20),
                CurrentStep: 0,
                TotalSteps: 0,
                LastError: "Failed to start simulation.");
    }

    private async Task RunLoopAsync(
        long vesselId,
        string vesselCode,
        string corridor,
        int tripCount,
        int delayMs,
        IReadOnlyList<SimWaypoint> waypoints,
        IReadOnlyList<ActiveGeofenceZone> activeZones,
        CancellationToken ct)
    {
        try
        {
            var effectiveWaypoints = BuildWaypointsFromZones(corridor, activeZones) ?? waypoints;

            for (int trip = 1; trip <= tripCount; trip++)
            {
                ct.ThrowIfCancellationRequested();

                for (int step = 0; step < effectiveWaypoints.Count; step++)
                {
                    ct.ThrowIfCancellationRequested();

                    var wp = effectiveWaypoints[step];
                    var now = DateTimeOffset.UtcNow;

                    _statuses[vesselId] = new SimulationStatusDto(
                        vesselId,
                        vesselCode,
                        corridor,
                        IsRunning: true,
                        CurrentTrip: trip,
                        TotalTrips: tripCount,
                        CurrentStep: step + 1,
                        TotalSteps: effectiveWaypoints.Count);

                    var pushPayload = new TelemetryPushDto(
                        vesselId,
                        vesselCode,
                        now,
                        wp.Latitude,
                        wp.Longitude,
                        wp.SpeedKmh,
                        wp.HeadingDeg,
                        wp.DraftMeters,
                        Ain1Mv: wp.DraftMeters > 2.0m ? 3500 : 1200,
                        ExtVoltageMv: 12200,
                        BatteryPct: 100,
                        GsmSignal: 5,
                        TripId: null,
                        IsSimulated: true);

                    await hubContext.Clients.Group("all_vessels").SendAsync("TelemetryUpdated", pushPayload, ct);
                    await hubContext.Clients.Group($"vessel_{vesselId}").SendAsync("TelemetryUpdated", pushPayload, ct);

                    await transitionTracker.ProcessPointAsync(
                        vesselId,
                        vesselCode,
                        now,
                        isSimulated: true,
                        wp.Latitude,
                        wp.Longitude,
                        activeZones,
                        ct);

                    await Task.Delay(delayMs, ct);
                }
            }

            _statuses[vesselId] = new SimulationStatusDto(
                vesselId,
                vesselCode,
                corridor,
                IsRunning: false,
                CurrentTrip: tripCount,
                TotalTrips: tripCount,
                CurrentStep: effectiveWaypoints.Count,
                TotalSteps: effectiveWaypoints.Count);
        }
        catch (OperationCanceledException)
        {
            if (_statuses.TryGetValue(vesselId, out var current))
            {
                _statuses[vesselId] = new SimulationStatusDto(
                    current.VesselId,
                    current.VesselCode,
                    current.Corridor,
                    IsRunning: false,
                    current.CurrentTrip,
                    current.TotalTrips,
                    current.CurrentStep,
                    current.TotalSteps,
                    current.LastError);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Simulation failed for vessel {VesselId}", vesselId);
            if (_statuses.TryGetValue(vesselId, out var current))
            {
                _statuses[vesselId] = new SimulationStatusDto(
                    current.VesselId,
                    current.VesselCode,
                    current.Corridor,
                    IsRunning: false,
                    current.CurrentTrip,
                    current.TotalTrips,
                    current.CurrentStep,
                    current.TotalSteps,
                    LastError: ex.Message);
            }
        }
        finally
        {
            _activeRuns.TryRemove(vesselId, out _);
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
                string.Equals(z.ZoneType, "LOAD_ZONE", StringComparison.OrdinalIgnoreCase));

            dumpZone = activeZones.FirstOrDefault(z =>
                z.GeofenceId == request.DumpGeofenceId.Value &&
                string.Equals(z.ZoneType, "DUMP_ZONE", StringComparison.OrdinalIgnoreCase));

            if (loadZone is null || dumpZone is null)
            {
                return (false, "Selected Dredging (LOAD_ZONE) or Dumping (DUMP_ZONE) geofence is not active or does not match its zone type.", null);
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
                string.Equals(z.ZoneType, "LOAD_ZONE", StringComparison.OrdinalIgnoreCase) &&
                z.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

            dumpZone = activeZones.FirstOrDefault(z =>
                string.Equals(z.ZoneType, "DUMP_ZONE", StringComparison.OrdinalIgnoreCase) &&
                z.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

            if (loadZone is null || dumpZone is null)
            {
                return (false, $"No active LOAD_ZONE and DUMP_ZONE pair found matching '{filter}'.", null);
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

        Stop(request.VesselId);

        var cts = new CancellationTokenSource();
        _activeRuns[request.VesselId] = cts;

        var initialStatus = new SimulationStatusDto(
            request.VesselId,
            request.VesselCode,
            label,
            IsRunning: true,
            CurrentTrip: 0,
            TotalTrips: tripCount,
            CurrentStep: 0,
            TotalSteps: waypoints.Count);

        _statuses[request.VesselId] = initialStatus;

        _ = Task.Run(
            () => RunLoopAsync(request.VesselId, request.VesselCode, label, tripCount, delayMs, waypoints, activeZones, cts.Token),
            cts.Token);

        return (true, null, initialStatus);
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
            string.Equals(z.ZoneType, "LOAD_ZONE", StringComparison.OrdinalIgnoreCase) &&
            z.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

        var dumpZone = activeZones.FirstOrDefault(z =>
            string.Equals(z.ZoneType, "DUMP_ZONE", StringComparison.OrdinalIgnoreCase) &&
            z.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

        if (loadZone is null || dumpZone is null)
            return null;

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