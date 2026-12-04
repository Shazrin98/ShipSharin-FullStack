using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BargeTelemetry.Ingestor.Services;

public sealed class TcpIngestionWorker(
    IConfiguration config,
    TelemetryRepository repository,
    GeofenceTripService tripService,
    TelemetryNotifier notifier,
    ILogger<TcpIngestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int port = config.GetValue<int>("TelemetryIngestion:TcpPort", 5027);
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        logger.LogInformation("Teltonika Codec 8E TCP listener started on port {Port}", port);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(stoppingToken);
                _ = Task.Run(() => HandleClientAsync(client, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        string endpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        logger.LogInformation("Client connected from {Endpoint}", endpoint);

        int ain1Id = config.GetValue<int>("TelemetryIngestion:DefaultAin1IoId", 9);
        int extVoltId = config.GetValue<int>("TelemetryIngestion:DefaultExtVoltageIoId", 66);
        int battId = config.GetValue<int>("TelemetryIngestion:DefaultBatteryPctIoId", 113);
        int gsmId = config.GetValue<int>("TelemetryIngestion:DefaultGsmSignalIoId", 21);

        using (client)
        await using (NetworkStream stream = client.GetStream())
        {
            VesselCalibration? vessel = null;
            var buffer = new byte[8192];
            int bufferedBytes = 0;

            try
            {
                // 1. IMEI Handshake
                while (vessel is null && !ct.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(bufferedBytes, buffer.Length - bufferedBytes), ct);
                    if (read == 0) return;
                    bufferedBytes += read;

                    try
                    {
                        string imei = Codec8ExtendedParser.ReadImeiHandshake(
                            buffer.AsSpan(0, bufferedBytes), out int consumed);

                        bufferedBytes -= consumed;
                        if (bufferedBytes > 0)
                            buffer.AsSpan(consumed, bufferedBytes).CopyTo(buffer);

                        vessel = await repository.GetVesselByImeiAsync(imei, ct);
                        if (vessel is null)
                        {
                            logger.LogWarning("Unknown or inactive IMEI '{Imei}' from {Endpoint}. Rejecting.", imei, endpoint);
                            await stream.WriteAsync(new byte[] { 0x00 }, ct);
                            return;
                        }

                        logger.LogInformation("Authenticated IMEI {Imei} -> Vessel {Code} (ID {Id})",
                            imei, vessel.VesselCode, vessel.VesselId);
                        await stream.WriteAsync(new byte[] { 0x01 }, ct);
                    }
                    catch (InvalidDataException)
                    {
                        // Wait for more bytes to arrive
                    }
                }

                // 2. AVL Data Loop
                while (!ct.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(bufferedBytes, buffer.Length - bufferedBytes), ct);
                    if (read == 0)
                    {
                        logger.LogInformation("Vessel {Code} disconnected ({Endpoint})", vessel!.VesselCode, endpoint);
                        return;
                    }
                    bufferedBytes += read;

                    while (bufferedBytes >= 12)
                    {
                        uint dataLen = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(4, 4));
                        int packetSize = 4 + 4 + checked((int)dataLen) + 4;

                        if (bufferedBytes < packetSize)
                            break;

                        var records = Codec8ExtendedParser.ParseAvlPacket(buffer.AsSpan(0, packetSize));

                        bufferedBytes -= packetSize;
                        if (bufferedBytes > 0)
                            buffer.AsSpan(packetSize, bufferedBytes).CopyTo(buffer);

                        foreach (var rec in records)
                        {
                            int? ain1Mv = rec.IoValues.TryGetValue((ushort)ain1Id, out var vAin) ? (int?)vAin : null;
                            decimal? draftM = TelemetryRepository.ComputeDraftMeters(ain1Mv, vessel!);
                            int? extVoltMv = rec.IoValues.TryGetValue((ushort)extVoltId, out var vExt) ? (int?)vExt : null;
                            short? battPct = rec.IoValues.TryGetValue((ushort)battId, out var vBat) ? (short?)vBat : null;
                            short? gsmSig = rec.IoValues.TryGetValue((ushort)gsmId, out var vGsm) ? (short?)vGsm : null;

                            await repository.InsertTelemetryRecordAsync(
                                vessel!, rec, ain1Mv, draftM, extVoltMv, battPct, gsmSig, ct);

                            var (insertedLogId, insertedRecordedAt) = await repository.InsertTelemetryRecordAsync(
                                vessel!, rec, ain1Mv, draftM, extVoltMv, battPct, gsmSig, ct);

                            await tripService.ProcessIngestedPointAsync(
                                vessel!.VesselId, insertedLogId, insertedRecordedAt, rec.Longitude, rec.Latitude, draftM, ct);

                            await notifier.NotifyTelemetryUpdatedAsync(
                                new TelemetryPushPayload(
                                    VesselId: vessel!.VesselId,
                                    VesselCode: vessel.VesselCode,
                                    RecordedAt: insertedRecordedAt,
                                    Latitude: rec.Latitude,
                                    Longitude: rec.Longitude,
                                    SpeedKmh: rec.SpeedKmh,
                                    HeadingDeg: (short)rec.AngleDeg,
                                    DraftMeters: draftM,
                                    Ain1Mv: ain1Mv,
                                    ExtVoltageMv: extVoltMv,
                                    BatteryPct: battPct,
                                    GsmSignal: gsmSig,
                                    TripId: null,
                                    IsSimulated: false
                                ),
                            ct);
                        }

                        // Reply with 4-byte big-endian record count ACK
                        byte[] ack = new byte[4];
                        BinaryPrimitives.WriteInt32BigEndian(ack, records.Count);
                        await stream.WriteAsync(ack, ct);

                        logger.LogInformation("Stored {Count} AVL records for {Code}", records.Count, vessel!.VesselCode);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error handling TCP client {Endpoint}", endpoint);
            }
        }
    }
}