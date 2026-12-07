using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using ShipSharin.Api.Hubs;

namespace ShipSharin.Api.Services;

public sealed record GeofenceTransitionDto(
    long VesselId,
    string VesselCode,
    long GeofenceId,
    string GeofenceName,
    string ZoneType,
    string Transition, // "ENTERED" or "EXITED"
    DateTimeOffset OccurredAt,
    bool IsSimulated
);

public sealed record ActiveGeofenceZone(
    long GeofenceId,
    string Name,
    string ZoneType,
    string GeoJsonGeometry
);

public sealed class GeofenceTransitionTracker(IHubContext<TelemetryHub> hubContext)
{
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<long, HashSet<long>> _insideByVessel = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastAlertAt = new();

    public async Task ProcessPointAsync(
        long vesselId,
        string vesselCode,
        DateTimeOffset recordedAt,
        bool isSimulated,
        double latitude,
        double longitude,
        IReadOnlyList<ActiveGeofenceZone> activeGeofences,
        CancellationToken ct)
    {
        var currentInside = new HashSet<long>();
        foreach (var zone in activeGeofences)
        {
            if (IsInsideGeoJson(latitude, longitude, zone.GeoJsonGeometry))
            {
                currentInside.Add(zone.GeofenceId);
            }
        }

        var previousInside = _insideByVessel.GetOrAdd(vesselId, _ => []);
        var transitions = new List<GeofenceTransitionDto>();

        lock (previousInside)
        {
            foreach (var zone in activeGeofences)
            {
                bool wasInside = previousInside.Contains(zone.GeofenceId);
                bool nowInside = currentInside.Contains(zone.GeofenceId);

                if (!wasInside && nowInside && ShouldEmit(vesselId, zone.GeofenceId, "ENTERED", recordedAt))
                {
                    transitions.Add(new GeofenceTransitionDto(
                        vesselId, vesselCode, zone.GeofenceId, zone.Name, zone.ZoneType,
                        "ENTERED", recordedAt, isSimulated));
                }
                else if (wasInside && !nowInside && ShouldEmit(vesselId, zone.GeofenceId, "EXITED", recordedAt))
                {
                    transitions.Add(new GeofenceTransitionDto(
                        vesselId, vesselCode, zone.GeofenceId, zone.Name, zone.ZoneType,
                        "EXITED", recordedAt, isSimulated));
                }
            }

            previousInside.Clear();
            foreach (var id in currentInside)
            {
                previousInside.Add(id);
            }
        }

        foreach (var alert in transitions)
        {
            await hubContext.Clients.Group("all_vessels").SendAsync("GeofenceTransition", alert, ct);
            await hubContext.Clients.Group($"vessel_{vesselId}").SendAsync("GeofenceTransition", alert, ct);
        }
    }

    private bool ShouldEmit(long vesselId, long geofenceId, string direction, DateTimeOffset at)
    {
        string key = $"{vesselId}:{geofenceId}:{direction}";
        if (_lastAlertAt.TryGetValue(key, out var prev) && (at - prev).Duration() < Cooldown)
        {
            return false;
        }
        _lastAlertAt[key] = at;
        return true;
    }

    private static bool IsInsideGeoJson(double lat, double lon, string geoJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(geoJson);
            var root = doc.RootElement;
            string? type = root.GetProperty("type").GetString();

            if (type == "Polygon")
            {
                return PointInRing(lon, lat, root.GetProperty("coordinates")[0]);
            }

            if (type == "MultiPolygon")
            {
                foreach (var poly in root.GetProperty("coordinates").EnumerateArray())
                {
                    if (PointInRing(lon, lat, poly[0])) return true;
                }
            }
        }
        catch
        {
            // Ignore malformed GeoJSON
        }
        return false;
    }

    private static bool PointInRing(double x, double y, JsonElement ring)
    {
        bool inside = false;
        var pts = ring.EnumerateArray().ToList();
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
        {
            double xi = pts[i][0].GetDouble(), yi = pts[i][1].GetDouble();
            double xj = pts[j][0].GetDouble(), yj = pts[j][1].GetDouble();
            double dy = (yj - yi) == 0 ? 1e-12 : (yj - yi);
            bool intersect = ((yi > y) != (yj > y)) && (x < (xj - xi) * (y - yi) / dy + xi);
            if (intersect) inside = !inside;
        }
        return inside;
    }
}