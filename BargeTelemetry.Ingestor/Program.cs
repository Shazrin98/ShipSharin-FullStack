using BargeTelemetry.Ingestor.Services;

var builder = Host.CreateApplicationBuilder(args);

string connString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Postgres");

var simOptions = builder.Configuration
    .GetSection("TripSimulation")
    .Get<TripSimulationOptions>() ?? new TripSimulationOptions();

string apiBaseUrl = builder.Configuration["ShipSharinApi:BaseUrl"]
    ?? "http://localhost:5231";

builder.Services.AddSingleton(new TelemetryRepository(connString));
builder.Services.AddSingleton(sp => new GeofenceTripService(
    connString,
    simOptions,
    sp.GetRequiredService<ILogger<GeofenceTripService>>()));
builder.Services.AddHttpClient<TelemetryNotifier>(client =>
{
    client.BaseAddress = new Uri(apiBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(3);
});
builder.Services.AddHostedService<TcpIngestionWorker>();

var host = builder.Build();
host.Run();