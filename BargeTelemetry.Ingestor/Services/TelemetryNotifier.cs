using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace BargeTelemetry.Ingestor.Services;

public sealed record TelemetryPushPayload(
    long VesselId,
    string VesselCode,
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

public sealed class TelemetryNotifier(
    HttpClient httpClient,
    ILogger<TelemetryNotifier> logger)
{
    public async Task NotifyTelemetryUpdatedAsync(TelemetryPushPayload payload, CancellationToken ct)
    {
        try
        {
            using var response = await httpClient.PostAsJsonAsync(
                "/api/internal/telemetry-events", payload, ct);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "SignalR broadcast endpoint returned {StatusCode} for vessel {VesselCode}",
                    (int)response.StatusCode, payload.VesselCode);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Keep ingestion resilient even if the Web API is offline
            logger.LogWarning(ex,
                "Failed to push live telemetry event for vessel {VesselCode} to ShipSharin.Api",
                payload.VesselCode);
        }
    }
}