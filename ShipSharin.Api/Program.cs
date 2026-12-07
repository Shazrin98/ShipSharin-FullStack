using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.SignalR;
using ShipSharin.Api.Hubs;
using ShipSharin.Api.Services;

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

app.MapHub<TelemetryHub>("/hubs/telemetry").RequireAuthorization();

app.Run();

public sealed record LoginRequest(string Username, string Password);