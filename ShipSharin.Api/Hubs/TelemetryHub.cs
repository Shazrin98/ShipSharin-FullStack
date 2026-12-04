using Microsoft.AspNetCore.SignalR;

namespace ShipSharin.Api.Hubs;

public sealed record TelemetryPushDto(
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

public sealed class TelemetryHub : Hub
{
    public Task SubscribeAllVessels()
        => Groups.AddToGroupAsync(Context.ConnectionId, "all_vessels");

    public Task SubscribeVessel(long vesselId)
        => Groups.AddToGroupAsync(Context.ConnectionId, $"vessel_{vesselId}");

    public Task UnsubscribeVessel(long vesselId)
        => Groups.RemoveFromGroupAsync(Context.ConnectionId, $"vessel_{vesselId}");
}