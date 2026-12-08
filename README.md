Using C# .NET 8 for backend,  postgresql 19 + PostGIS for the database, ASP.NET Core Web API + SignalR for the routing, Angular for the frontend.

Need to use "dotnet run" on each .NET program folder to run, and "ng serve" to run on the angular folder.

For production, be sure to change back the url from local to public.
They are in;
- ShipSharin.Web\src\environments
- ShipSharin.Web\src\app\app.ts
- ShipSharin.Web\src\app\services\telemetry-stream.service.ts
- ShipSharin.Api\appsettings.json
- BargeTelemetry.Ingestor\appsettings.json