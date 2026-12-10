using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.SignalR;
using ShipSharin.Api.Hubs;
using ShipSharin.Api.Services;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

string connString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Postgres");

string[] allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:4200"];

builder.Services.AddSingleton<PasswordService>();
builder.Services.AddSingleton(sp => new AuthRepository(
    connString,
    sp.GetRequiredService<PasswordService>()));
builder.Services.AddSingleton(new TelemetryQueryRepository(connString));

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "ShipSharin.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        // Set to CookieSecurePolicy.Always once served over HTTPS in production
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromHours(12);

        options.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddSignalR();

builder.Services.AddSingleton<GeofenceTransitionTracker>();

builder.Services.AddSingleton<SimulationRunnerService>();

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

// Seed local dev accounts ('admin' and 'standard') in Development
if (app.Environment.IsDevelopment())
{
    var authRepo = app.Services.GetRequiredService<AuthRepository>();
    await authRepo.EnsureSeedUsersAsync(CancellationToken.None);
}

app.UseCors("ShipSharinClient");
app.UseAuthentication();
app.UseAuthorization();

app.MapPost("/api/auth/login", async (
    LoginRequest req,
    AuthRepository authRepo,
    PasswordService passwordService,
    HttpContext http,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrEmpty(req.Password))
        return Results.BadRequest(new { message = "Username and password are required." });

    var user = await authRepo.FindByUsernameAsync(req.Username, ct);
    if (user is null || !user.IsActive || !passwordService.VerifyPassword(req.Password, user.PasswordHash))
        return Results.Unauthorized();

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.UserId.ToString()),
        new(ClaimTypes.Name, user.Username),
        new(ClaimTypes.Role, user.Role)
    };

    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    var principal = new ClaimsPrincipal(identity);

    await http.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        principal,
        new AuthenticationProperties { IsPersistent = true });

    return Results.Ok(new SessionUserDto(user.UserId, user.Username, user.Role));
});

app.MapPost("/api/auth/logout", async (HttpContext http) =>
{
    await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok(new { message = "Logged out." });
});

app.MapGet("/api/auth/me", (ClaimsPrincipal principal) =>
{
    if (principal.Identity?.IsAuthenticated != true)
        return Results.Unauthorized();

    string? idStr = principal.FindFirstValue(ClaimTypes.NameIdentifier);
    string? username = principal.FindFirstValue(ClaimTypes.Name);
    string? role = principal.FindFirstValue(ClaimTypes.Role);

    if (!long.TryParse(idStr, out long userId) || string.IsNullOrEmpty(username) || string.IsNullOrEmpty(role))
        return Results.Unauthorized();

    return Results.Ok(new SessionUserDto(userId, username, role));
}).RequireAuthorization();

app.MapGet("/api/vessels", async (
    ClaimsPrincipal principal,
    TelemetryQueryRepository repo,
    CancellationToken ct,
    string simFilter = "all") =>
{
    bool isAdmin = principal.IsInRole("Admin");
    // Standard users see all data seamlessly (real + simulated); Admin can filter
    bool includeSimulated = !isAdmin || !string.Equals(simFilter, "real", StringComparison.OrdinalIgnoreCase);

    var vessels = await repo.GetVesselsWithLatestAsync(includeSimulated, ct);
    return Results.Ok(vessels);
}).RequireAuthorization();

app.MapGet("/api/vessels/{vesselId:long}/route", async (
    long vesselId,
    ClaimsPrincipal principal,
    TelemetryQueryRepository repo,
    CancellationToken ct,
    DateTimeOffset? from = null,
    DateTimeOffset? to = null,
    string simFilter = "all") =>
{
    bool isAdmin = principal.IsInRole("Admin");
    bool includeSimulated = !isAdmin || !string.Equals(simFilter, "real", StringComparison.OrdinalIgnoreCase);

    DateTimeOffset effectiveTo = to ?? DateTimeOffset.UtcNow;
    DateTimeOffset effectiveFrom = from ?? effectiveTo.AddHours(-24);

    var route = await repo.GetRouteAsync(vesselId, effectiveFrom, effectiveTo, includeSimulated, ct);
    return Results.Ok(route);
}).RequireAuthorization();

app.MapGet("/api/admin/vessels", async (TelemetryQueryRepository repo, CancellationToken ct) =>
{
    var items = await repo.GetAllVesselsForAdminAsync(ct);
    return Results.Ok(items);
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapPost("/api/admin/vessels", async (UpsertVesselRequest req, TelemetryQueryRepository repo, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.VesselCode) ||
        string.IsNullOrWhiteSpace(req.VesselName) ||
        string.IsNullOrWhiteSpace(req.Imei))
        return Results.BadRequest(new { error = "VesselCode, VesselName, and IMEI are required." });

    if (req.Imei.Trim().Length > 20)
        return Results.BadRequest(new { error = "IMEI must be 20 characters or fewer." });

    if (req.DraftFullM <= req.DraftEmptyM || req.HopperCapacityM3 <= 0)
        return Results.BadRequest(new { error = "DraftFullM must exceed DraftEmptyM and HopperCapacityM3 must be > 0." });

    try
    {
        long id = await repo.CreateVesselAsync(req, ct);
        return Results.Created($"/api/admin/vessels/{id}", new { vesselId = id });
    }
    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
    {
        return Results.Conflict(new { error = "A vessel with that code or IMEI already exists." });
    }
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapPut("/api/admin/vessels/{id:long}", async (long id, UpsertVesselRequest req, TelemetryQueryRepository repo, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.VesselCode) || string.IsNullOrWhiteSpace(req.VesselName))
        return Results.BadRequest(new { error = "VesselCode and VesselName are required." });

    if (req.DraftFullM <= req.DraftEmptyM || req.HopperCapacityM3 <= 0)
        return Results.BadRequest(new { error = "DraftFullM must exceed DraftEmptyM and HopperCapacityM3 must be > 0." });

    try
    {
        bool updated = await repo.UpdateVesselAsync(id, req, ct);
        return updated ? Results.NoContent() : Results.NotFound();
    }
    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
    {
        return Results.Conflict(new { error = "A vessel with that code or IMEI already exists." });
    }
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapDelete("/api/admin/vessels/{id:long}", async (
    long id,
    SimulationRunnerService simRunner,
    TelemetryQueryRepository repo,
    CancellationToken ct) =>
{
    simRunner.Stop(id);
    bool ok = await repo.DeactivateVesselAsync(id, ct);
    return ok ? Results.NoContent() : Results.NotFound();
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapGet("/api/geofences", async (
    TelemetryQueryRepository repo,
    CancellationToken ct) =>
{
    var zones = await repo.GetActiveGeofencesAsync(ct);
    return Results.Ok(zones);
}).RequireAuthorization();

app.MapGet("/api/trips", async (
    ClaimsPrincipal principal,
    TelemetryQueryRepository repo,
    CancellationToken ct,
    long? vesselId = null,
    DateTimeOffset? from = null,
    DateTimeOffset? to = null,
    string simFilter = "all") =>
{
    bool isAdmin = principal.IsInRole("Admin");
    bool includeSimulated = !isAdmin || !string.Equals(simFilter, "real", StringComparison.OrdinalIgnoreCase);

    var trips = await repo.GetTripsAsync(vesselId, from, to, includeSimulated, ct);

    if (isAdmin && string.Equals(simFilter, "simulated", StringComparison.OrdinalIgnoreCase))
    {
        trips = trips.Where(t => t.IsSimulated).ToList();
    }

    decimal totalDumpM3 = trips.Sum(t => t.EstimatedDumpM3 ?? 0m);

    return Results.Ok(new
    {
        totalTrips = trips.Count,
        totalDumpM3,
        trips
    });
}).RequireAuthorization();

app.MapPost("/api/internal/telemetry-events", async (
    TelemetryPushDto payload,
    IHubContext<TelemetryHub> hubContext,
    GeofenceTransitionTracker transitionTracker,
    TelemetryQueryRepository repo,
    CancellationToken ct) =>
{
    await hubContext.Clients.Group("all_vessels").SendAsync("TelemetryUpdated", payload, ct);
    await hubContext.Clients.Group($"vessel_{payload.VesselId}").SendAsync("TelemetryUpdated", payload, ct);

    var zones = await repo.GetActiveGeofencesAsync(ct);
    var activeZones = zones
        .Select(z => new ActiveGeofenceZone(z.GeofenceId, z.Name, z.ZoneType, z.GeoJsonGeometry))
        .ToList();

    await transitionTracker.ProcessPointAsync(
        payload.VesselId,
        payload.VesselCode,
        payload.RecordedAt,
        payload.IsSimulated,
        payload.Latitude,
        payload.Longitude,
        activeZones,
        ct);

    return Results.Accepted();
});

app.MapPost("/api/admin/simulations/start", async (
    SimulationStartRequest req,
    SimulationRunnerService simRunner,
    CancellationToken ct) =>
{
    var result = await simRunner.TryStartAsync(req, ct);
    if (!result.Ok)
    {
        return Results.BadRequest(new { error = result.Error });
    }

    return Results.Accepted($"/api/admin/simulations/status?vesselId={req.VesselId}", result.Status);
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapPost("/api/admin/simulations/stack", async (
    StackedSimulationStartRequest req,
    SimulationRunnerService simRunner,
    CancellationToken ct) =>
{
    var result = await simRunner.TryStartStackAsync(req, ct);
    if (!result.Ok)
    {
        return Results.BadRequest(new { error = result.Error });
    }

    return Results.Accepted($"/api/admin/simulations/status?vesselId={req.VesselId}", result.Status);
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapPost("/api/admin/simulations/stop", (
    long vesselId,
    SimulationRunnerService simRunner) =>
{
    bool stopped = simRunner.Stop(vesselId);
    return Results.Ok(new { vesselId, stopped });
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapGet("/api/admin/simulations/status", (
    long vesselId,
    SimulationRunnerService simRunner) =>
{
    var status = simRunner.GetStatus(vesselId);
    return status is null ? Results.NotFound() : Results.Ok(status);
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapPost("/api/admin/geofences", async (
    CreateGeofenceRequest req,
    TelemetryQueryRepository repo,
    CancellationToken ct) =>
{
    string zoneType = req.ZoneType.Trim().ToUpperInvariant();
    if (zoneType is not ("LOAD_ZONE" or "DUMP_ZONE" or "DREDGING" or "DUMPING"))
    {
        return Results.BadRequest(new { error = "ZoneType must be LOAD_ZONE, DUMP_ZONE, DREDGING, or DUMPING." });
    }

    if (req.LatLngPoints is null || req.LatLngPoints.Length < 3)
    {
        return Results.BadRequest(new { error = "At least 3 [lat, lng] points are required." });
    }

    var ring = req.LatLngPoints
        .Select(p => $"{p[1].ToString(System.Globalization.CultureInfo.InvariantCulture)} {p[0].ToString(System.Globalization.CultureInfo.InvariantCulture)}")
        .ToList();

    if (ring[0] != ring[^1])
    {
        ring.Add(ring[0]);
    }

    string wkt = $"POLYGON(({string.Join(", ", ring)}))";

    var created = await repo.CreateGeofenceAsync(req.Name.Trim(), zoneType, wkt, ct);

    return Results.Created($"/api/geofences/{created.GeofenceId}", new
    {
        geofenceId = created.GeofenceId,
        name = created.Name,
        zoneType = created.ZoneType,
        isActive = created.IsActive
    });
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapPut("/api/admin/geofences/{geofenceId:long}", async (
    long geofenceId,
    UpdateGeofenceRequest req,
    TelemetryQueryRepository repo,
    CancellationToken ct) =>
{
    string zoneType = req.ZoneType.Trim().ToUpperInvariant();
    if (zoneType is not ("LOAD_ZONE" or "DUMP_ZONE"))
    {
        return Results.BadRequest(new { error = "zoneType must be LOAD_ZONE or DUMP_ZONE." });
    }

    if (req.LatLngPoints is null || req.LatLngPoints.Length < 3)
    {
        return Results.BadRequest(new { error = "At least 3 [lat, lng] points are required." });
    }

    var ring = req.LatLngPoints
        .Select(p => $"{p[1].ToString(System.Globalization.CultureInfo.InvariantCulture)} {p[0].ToString(System.Globalization.CultureInfo.InvariantCulture)}")
        .ToList();

    if (ring[0] != ring[^1])
    {
        ring.Add(ring[0]);
    }

    string wkt = $"POLYGON(({string.Join(", ", ring)}))";
    bool updated = await repo.UpdateGeofenceAsync(geofenceId, req.Name.Trim(), zoneType, wkt, req.IsActive, ct);
    return updated ? Results.Ok(new { geofenceId, updated = true }) : Results.NotFound();
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapDelete("/api/admin/geofences/{geofenceId:long}", async (
    long geofenceId,
    TelemetryQueryRepository repo,
    CancellationToken ct) =>
{
    bool deleted = await repo.DeleteGeofenceAsync(geofenceId, ct);
    return deleted ? Results.Ok(new { geofenceId, deleted = true }) : Results.NotFound();
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapGet("/api/admin/users", async (
    AuthRepository authRepo,
    CancellationToken ct) =>
{
    var users = await authRepo.GetUsersAsync(ct);
    return Results.Ok(users);
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapPost("/api/admin/users", async (
    CreateStandardUserRequest req,
    AuthRepository authRepo,
    CancellationToken ct) =>
{
    var result = await authRepo.CreateStandardUserAsync(req.Username, req.Password, ct);
    if (!result.Ok)
    {
        return Results.BadRequest(new { error = result.Error });
    }

    return Results.Created($"/api/admin/users/{result.User!.UserId}", result.User);
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapPut("/api/admin/users/{userId:long}/password", async (
    long userId,
    ChangePasswordRequest req,
    ClaimsPrincipal principal,
    AuthRepository authRepo,
    CancellationToken ct) =>
{
    string? idStr = principal.FindFirstValue(ClaimTypes.NameIdentifier);
    if (!long.TryParse(idStr, out long actorUserId))
    {
        return Results.Unauthorized();
    }

    bool actorIsAdmin = principal.IsInRole("Admin");
    var result = await authRepo.ChangePasswordAsync(userId, req.NewPassword, actorUserId, actorIsAdmin, ct);
    if (!result.Ok)
    {
        return Results.BadRequest(new { error = result.Error });
    }

    return Results.Ok(new { userId, updated = true });
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapDelete("/api/admin/users/{userId:long}", async (
    long userId,
    ClaimsPrincipal principal,
    AuthRepository authRepo,
    CancellationToken ct) =>
{
    string? idStr = principal.FindFirstValue(ClaimTypes.NameIdentifier);
    if (!long.TryParse(idStr, out long actorUserId))
    {
        return Results.Unauthorized();
    }

    var result = await authRepo.DeleteStandardUserAsync(userId, actorUserId, ct);
    if (!result.Ok)
    {
        return Results.BadRequest(new { error = result.Error });
    }

    return Results.Ok(new { userId, deleted = true });
}).RequireAuthorization(policy => policy.RequireRole("Admin"));

app.MapGet("/api/trips/fleet-monitor", async (
    ClaimsPrincipal principal,
    TelemetryQueryRepository repo,
    SimulationRunnerService simRunner,
    CancellationToken ct,
    DateTimeOffset? from = null,
    DateTimeOffset? to = null,
    string simFilter = "all") =>
{
    bool isAdmin = principal.IsInRole("Admin");
    bool includeSimulated = !isAdmin || !string.Equals(simFilter, "real", StringComparison.OrdinalIgnoreCase);
    bool? simulatedOnly = isAdmin && string.Equals(simFilter, "simulated", StringComparison.OrdinalIgnoreCase)
        ? true
        : null;

    var vesselsMonitor = await repo.GetFleetMonitorAsync(from, to, includeSimulated, simulatedOnly, ct);
    var simStatuses = isAdmin ? simRunner.GetAllStatuses() : Array.Empty<SimulationStatusDto>();

    return Results.Ok(new
    {
        vessels = vesselsMonitor,
        simulations = simStatuses
    });
}).RequireAuthorization();

app.MapHub<TelemetryHub>("/hubs/telemetry").RequireAuthorization();

app.Run();

public sealed record LoginRequest(string Username, string Password);
public sealed record CreateStandardUserRequest(string Username, string Password);
public sealed record ChangePasswordRequest(string NewPassword);

public sealed record CreateGeofenceRequest(
    string Name,
    string ZoneType, // "LOAD_ZONE" or "DUMP_ZONE"
    double[][] LatLngPoints // e.g. [[6.316, 100.025], [6.320, 100.025], [6.320, 100.030], [6.316, 100.030]]
);

public sealed record UpdateGeofenceRequest(
    string Name,
    string ZoneType,
    double[][] LatLngPoints,
    bool IsActive = true
);