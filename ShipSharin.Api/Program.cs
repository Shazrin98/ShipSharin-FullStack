using Microsoft.AspNetCore.SignalR;
using ShipSharin.Api.Hubs;
using ShipSharin.Api.Services;

var builder = WebApplication.CreateBuilder(args);

string connString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Postgres");

string[] allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:4200"];

builder.Services.AddSingleton(new TelemetryQueryRepository(connString));
builder.Services.AddSignalR();
builder.Services.AddCors(options =>
{
    options.AddPolicy("ShipSharinClient", policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

var app = builder.Build();

app.UseCors("ShipSharinClient");

app.MapGet("/api/vessels", async (
    TelemetryQueryRepository repo,
    CancellationToken ct,
    bool includeSimulated = false) =>
{
    var vessels = await repo.GetVesselsWithLatestAsync(includeSimulated, ct);
    return Results.Ok(vessels);
});

app.MapGet("/api/vessels/{vesselId:long}/route", async (
    long vesselId,
    TelemetryQueryRepository repo,
    CancellationToken ct,
    DateTimeOffset? from = null,
    DateTimeOffset? to = null,
    bool includeSimulated = false) =>
{
    DateTimeOffset effectiveTo = to ?? DateTimeOffset.UtcNow;
    DateTimeOffset effectiveFrom = from ?? effectiveTo.AddHours(-24);

    var route = await repo.GetRouteAsync(vesselId, effectiveFrom, effectiveTo, includeSimulated, ct);
    return Results.Ok(route);
});

app.MapGet("/api/geofences", async (
    TelemetryQueryRepository repo,
    CancellationToken ct) =>
{
    var zones = await repo.GetActiveGeofencesAsync(ct);
    return Results.Ok(zones);
});

app.MapGet("/api/trips", async (
    TelemetryQueryRepository repo,
    CancellationToken ct,
    long? vesselId = null,
    DateTimeOffset? from = null,
    DateTimeOffset? to = null,
    bool includeSimulated = false) =>
{
    var trips = await repo.GetTripsAsync(vesselId, from, to, includeSimulated, ct);
    decimal totalDumpM3 = trips.Sum(t => t.EstimatedDumpM3 ?? 0m);

    return Results.Ok(new
    {
        totalTrips = trips.Count,
        totalDumpM3,
        trips
    });
});

// Internal broadcast hook so BargeTelemetry.Ingestor (or a test caller) can push live SignalR updates
app.MapPost("/api/internal/telemetry-events", async (
    TelemetryPushDto payload,
    IHubContext<TelemetryHub> hubContext,
    CancellationToken ct) =>
{
    await hubContext.Clients.Group("all_vessels").SendAsync("TelemetryUpdated", payload, ct);
    await hubContext.Clients.Group($"vessel_{payload.VesselId}").SendAsync("TelemetryUpdated", payload, ct);
    return Results.Accepted();
});

app.MapHub<TelemetryHub>("/hubs/telemetry");

app.Run();