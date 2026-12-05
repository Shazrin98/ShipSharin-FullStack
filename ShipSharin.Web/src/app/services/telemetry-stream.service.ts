import { Injectable, inject, signal } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import * as signalR from '@microsoft/signalr';
import { firstValueFrom } from 'rxjs';

export interface LatestTelemetry {
  logId: number;
  recordedAt: string;
  latitude: number;
  longitude: number;
  speedKmh: number | null;
  headingDeg: number | null;
  draftMeters: number | null;
  ain1Mv: number | null;
  extVoltageMv: number | null;
  batteryPct: number | null;
  gsmSignal: number | null;
  tripId: number | null;
  isSimulated: boolean;
}

export interface VesselStatus {
  vesselId: number;
  imei: string;
  vesselCode: string;
  vesselName: string;
  vesselType: string;
  draftEmptyM: number;
  draftFullM: number;
  hopperCapacityM3: number;
  latestTelemetry: LatestTelemetry | null;
}

export interface GeofenceItem {
  geofenceId: number;
  name: string;
  zoneType: string;
  geoJsonGeometry: string;
}

export interface TripItem {
  tripId: number;
  vesselId: number;
  status: string;
  startedAt: string;
  endedAt: string | null;
  startDraftM: number | null;
  endDraftM: number | null;
  estimatedDumpM3: number | null;
  isSimulated: boolean;
  parentTripId: number | null;
}

export interface TripsSummaryResponse {
  totalTrips: number;
  totalDumpM3: number;
  trips: TripItem[];
}

export interface RoutePoint {
  logId: number;
  recordedAt: string;
  latitude: number;
  longitude: number;
  speedKmh: number | null;
  headingDeg: number | null;
  draftMeters: number | null;
  tripId: number | null;
  isSimulated: boolean;
}

export interface TelemetryPushEvent {
  vesselId: number;
  vesselCode: string;
  recordedAt: string;
  latitude: number;
  longitude: number;
  speedKmh: number | null;
  headingDeg: number | null;
  draftMeters: number | null;
  ain1Mv: number | null;
  extVoltageMv: number | null;
  batteryPct: number | null;
  gsmSignal: number | null;
  tripId: number | null;
  isSimulated: boolean;
}

@Injectable({ providedIn: 'root' })
export class TelemetryStreamService {
  private readonly http = inject(HttpClient);
  private readonly apiBaseUrl = 'http://localhost:5231';
  private hubConnection: signalR.HubConnection | null = null;

  readonly liveEvents = signal<TelemetryPushEvent | null>(null);
  readonly hubState = signal<'Disconnected' | 'Connecting' | 'Connected'>('Disconnected');

  async getVessels(includeSimulated = false): Promise<VesselStatus[]> {
    const params = new HttpParams().set('includeSimulated', String(includeSimulated));
    return firstValueFrom(
      this.http.get<VesselStatus[]>(`${this.apiBaseUrl}/api/vessels`, { params })
    );
  }

  async getGeofences(): Promise<GeofenceItem[]> {
    return firstValueFrom(
      this.http.get<GeofenceItem[]>(`${this.apiBaseUrl}/api/geofences`)
    );
  }

  async getTrips(vesselId?: number, includeSimulated = false): Promise<TripsSummaryResponse> {
    let params = new HttpParams().set('includeSimulated', String(includeSimulated));
    if (vesselId !== undefined) {
      params = params.set('vesselId', String(vesselId));
    }
    return firstValueFrom(
      this.http.get<TripsSummaryResponse>(`${this.apiBaseUrl}/api/trips`, { params })
    );
  }

  async getRoute(vesselId: number, includeSimulated = false): Promise<RoutePoint[]> {
    const params = new HttpParams().set('includeSimulated', String(includeSimulated));
    return firstValueFrom(
      this.http.get<RoutePoint[]>(`${this.apiBaseUrl}/api/vessels/${vesselId}/route`, { params })
    );
  }

  async connectHub(): Promise<void> {
    if (typeof window === 'undefined') return;
    if (this.hubConnection && this.hubConnection.state === signalR.HubConnectionState.Connected) {
      return;
    }

    this.hubState.set('Connecting');
    const connection = new signalR.HubConnectionBuilder()
      .withUrl(`${this.apiBaseUrl}/hubs/telemetry`)
      .withAutomaticReconnect()
      .build();

    connection.on('TelemetryUpdated', (payload: TelemetryPushEvent) => {
      this.liveEvents.set(payload);
    });

    connection.onreconnected(() => {
      this.hubState.set('Connected');
      connection.invoke('SubscribeAllVessels').catch(() => {});
    });

    connection.onclose(() => {
      this.hubState.set('Disconnected');
    });

    try {
      await connection.start();
      await connection.invoke('SubscribeAllVessels');
      this.hubConnection = connection;
      this.hubState.set('Connected');
    } catch {
      this.hubState.set('Disconnected');
    }
  }

  async disconnectHub(): Promise<void> {
    if (this.hubConnection) {
      await this.hubConnection.stop();
      this.hubConnection = null;
      this.hubState.set('Disconnected');
    }
  }
}