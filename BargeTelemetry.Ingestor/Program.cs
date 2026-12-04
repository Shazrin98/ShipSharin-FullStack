using BargeTelemetry.Ingestor.Services;

var builder = Host.CreateApplicationBuilder(args);

string connString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Postgres");

var simOptions = builder.Configuration
    .GetSection("TripSimulation")
    .Get<TripSimulationOptions>() ?? new TripSimulationOptions();

builder.Services.AddSingleton(new TelemetryRepository(connString));
builder.Services.AddSingleton(sp => new GeofenceTripService(
    connString,
    simOptions,
    sp.GetRequiredService<ILogger<GeofenceTripService>>()));
builder.Services.AddHostedService<TcpIngestionWorker>();

var host = builder.Build();
host.Run();