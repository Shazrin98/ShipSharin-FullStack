import { Injectable, inject, signal } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import * as signalR from '@microsoft/signalr';
import { firstValueFrom } from 'rxjs';
import { environment } from '../../environments/environment.dev';
// import { environment } from '../../environments/environment.prod'; // Uncomment this line and comment the dev import above when deploying to production

export type UserRole = 'Standard' | 'Admin';
export type SimFilterMode = 'all' | 'real' | 'simulated';

export interface SessionUser {
  userId: number;
  username: string;
  role: UserRole;
}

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

export interface GeofenceTransitionAlert {
  vesselId: number;
  vesselCode: string;
  geofenceId: number;
  geofenceName: string;
  zoneType: string;
  transition: 'ENTERED' | 'EXITED';
  occurredAt: string;
  isSimulated: boolean;
}

@Injectable({ providedIn: 'root' })
export class TelemetryStreamService {
  private readonly http = inject(HttpClient);
  private readonly apiBaseUrl = environment.apiBaseUrl; // Use the environment variable for the API base URL
  private hubConnection: signalR.HubConnection | null = null;

  readonly currentUser = signal<SessionUser | null>(null);
  readonly authChecked = signal<boolean>(false);
  readonly liveEvents = signal<TelemetryPushEvent | null>(null);
  readonly hubState = signal<'Disconnected' | 'Connecting' | 'Connected'>('Disconnected');
  readonly geofenceAlerts = signal<GeofenceTransitionAlert | null>(null);

  async checkSession(): Promise<SessionUser | null> {
    try {
      const user = await firstValueFrom(
        this.http.get<SessionUser>(`${this.apiBaseUrl}/api/auth/me`, { withCredentials: true })
      );
      this.currentUser.set(user);
      return user;
    } catch {
      this.currentUser.set(null);
      return null;
    } finally {
      this.authChecked.set(true);
    }
  }

  async login(username: string, password: string): Promise<SessionUser> {
    const user = await firstValueFrom(
      this.http.post<SessionUser>(
        `${this.apiBaseUrl}/api/auth/login`,
        { username, password },
        { withCredentials: true }
      )
    );
    this.currentUser.set(user);
    return user;
  }

  async logout(): Promise<void> {
    await this.disconnectHub();
    try {
      await firstValueFrom(
        this.http.post(`${this.apiBaseUrl}/api/auth/logout`, {}, { withCredentials: true })
      );
    } finally {
      this.currentUser.set(null);
    }
  }

  async getVessels(simFilter: SimFilterMode = 'all'): Promise<VesselStatus[]> {
    const params = new HttpParams().set('simFilter', simFilter);
    return firstValueFrom(
      this.http.get<VesselStatus[]>(`${this.apiBaseUrl}/api/vessels`, {
        params,
        withCredentials: true
      })
    );
  }

  async getGeofences(): Promise<GeofenceItem[]> {
    return firstValueFrom(
      this.http.get<GeofenceItem[]>(`${this.apiBaseUrl}/api/geofences`, {
        withCredentials: true
      })
    );
  }

  async getTrips(
    vesselId?: number,
    simFilter: SimFilterMode = 'all',
    fromIso?: string,
    toIso?: string
  ): Promise<TripsSummaryResponse> {
    let params = new HttpParams().set('simFilter', simFilter);
    if (vesselId !== undefined) {
      params = params.set('vesselId', String(vesselId));
    }
    if (fromIso) {
      params = params.set('from', fromIso);
    }
    if (toIso) {
      params = params.set('to', toIso);
    }
    return firstValueFrom(
      this.http.get<TripsSummaryResponse>(`${this.apiBaseUrl}/api/trips`, {
        params,
        withCredentials: true
      })
    );
  }

  async getRoute(
    vesselId: number,
    simFilter: SimFilterMode = 'all',
    fromIso?: string,
    toIso?: string
  ): Promise<RoutePoint[]> {
    let params = new HttpParams().set('simFilter', simFilter);
    if (fromIso) {
      params = params.set('from', fromIso);
    }
    if (toIso) {
      params = params.set('to', toIso);
    }
    return firstValueFrom(
      this.http.get<RoutePoint[]>(`${this.apiBaseUrl}/api/vessels/${vesselId}/route`, {
        params,
        withCredentials: true
      })
    );
  }

  async connectHub(): Promise<void> {
    if (typeof window === 'undefined') return;
    if (this.hubConnection && this.hubConnection.state === signalR.HubConnectionState.Connected) {
      return;
    }

    this.hubState.set('Connecting');
    const connection = new signalR.HubConnectionBuilder()
      .withUrl(`${this.apiBaseUrl}/hubs/telemetry`, { withCredentials: true })
      .withAutomaticReconnect()
      .build();

    connection.on('TelemetryUpdated', (payload: TelemetryPushEvent) => {
      this.liveEvents.set(payload);
    });

    connection.on('GeofenceTransition', (alert: GeofenceTransitionAlert) => {
      this.geofenceAlerts.set(alert);
    });

    connection.onreconnected(() => {
      this.hubState.set('Connected');
      connection.invoke('SubscribeAllVessels').catch(() => { });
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