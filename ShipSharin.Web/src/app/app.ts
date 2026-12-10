import {
  Component,
  OnDestroy,
  OnInit,
  computed,
  effect,
  inject,
  signal
} from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import type * as LeafletNamespace from 'leaflet';
import {
  GeofenceItem,
  GeofenceTransitionAlert,
  RoutePoint,
  SimFilterMode,
  TelemetryStreamService,
  TripItem,
  TripsSummaryResponse,
  VesselStatus
} from './services/telemetry-stream.service';
import { environment } from '../environments/environment.dev';
// import { environment } from '../environments/environment.prod'; // Uncomment this line and comment the dev import above when deploying to production

export interface SimulationStatus {
  vesselId: number;
  vesselCode: string;
  corridor: string;
  state: 'Scheduled' | 'Running' | 'Idle' | 'Stopped' | 'Completed' | 'Error' | string;
  isRunning: boolean;
  currentTrip: number;
  totalTrips: number;
  currentStep: number;
  totalSteps: number;
  activeTripId?: number | null;
  scheduledStartAt?: string | null;
  scheduledStopAt?: string | null;
  lastError?: string | null;
  queueItemIndex?: number;
  queueItemTotal?: number;
}

export interface StackedTripItemDraft {
  loadGeofenceId: number | null;
  dumpGeofenceId: number | null;
  tripCount: number;
  stepDelayMs: number;
  idleGapMinutes: number;
  scheduledStartAt: string | null;
  scheduledStopAt: string | null;
}

export interface FleetTripSummaryItem {
  tripId: number;
  vesselId: number;
  status: string;
  startedAt: string;
  endedAt?: string | null;
  startDraftM?: number | null;
  endDraftM?: number | null;
  estimatedDumpM3?: number | null;
  isSimulated: boolean;
  parentTripId?: number | null;
}

export interface FleetVesselTripMonitorItem {
  vesselId: number;
  vesselCode: string;
  vesselName: string;
  vesselType: string;
  isActive: boolean;
  activeTrip: FleetTripSummaryItem | null;
  latestTrip: FleetTripSummaryItem | null;
  totalTripsInRange: number;
  totalDumpM3InRange: number;
}

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './app.html',
  styleUrl: './app.css'
})
export class App implements OnInit, OnDestroy {
  private readonly streamService = inject(TelemetryStreamService);

  // Auth state
  readonly currentUser = this.streamService.currentUser;
  readonly authChecked = this.streamService.authChecked;
  readonly isAdmin = computed(() => this.currentUser()?.role === 'Admin');

  loginUsername = '';
  loginPassword = '';
  showPassword = false;
  readonly loggingIn = signal<boolean>(false);
  readonly loginError = signal<string | null>(null);

  // Dashboard state
  readonly vessels = signal<VesselStatus[]>([]);
  readonly geofences = signal<GeofenceItem[]>([]);
  readonly tripsSummary = signal<TripsSummaryResponse>({
    totalTrips: 0,
    totalDumpM3: 0,
    trips: []
  });
  readonly routePoints = signal<RoutePoint[]>([]);
  readonly selectedVesselId = signal<number | null>(null);
  readonly selectedTripId = signal<number | null>(null);
  readonly simFilter = signal<SimFilterMode>('all');
  readonly showRoute = signal<boolean>(true);
  readonly diagnosticsOpen = signal<boolean>(false);
  readonly loading = signal<boolean>(false);
  readonly errorMsg = signal<string | null>(null);
  readonly hubState = this.streamService.hubState;

  // Admin-controlled account management
  readonly usersPanelOpen = signal(false);
  readonly usersList = signal<{ userId: number; username: string; role: string; isActive: boolean }[]>([]);
  readonly newUsername = signal('');
  readonly newUserPassword = signal('');
  readonly passwordTargetUserId = signal<number | null>(null);
  readonly newPasswordValue = signal('');
  readonly usersMessage = signal<string | null>(null);
  readonly usersBusy = signal(false);

  // Geofence notifications
  readonly toasts = signal<(GeofenceTransitionAlert & { toastId: number })[]>([]);
  readonly alertHistory = signal<(GeofenceTransitionAlert & { alertId: number })[]>([]);
  readonly alertsDrawerOpen = signal(false);
  private nextToastId = 1;

  // Geofence details
  readonly createGeofenceOpen = signal(false);
  readonly newGeofenceName = signal('');
  readonly newGeofenceType = signal<'LOAD_ZONE' | 'DUMP_ZONE'>('LOAD_ZONE');
  // One "lat, lng" pair per line
  readonly newGeofenceCoordsText = signal(
    '6.3160, 100.0250\n6.3200, 100.0250\n6.3200, 100.0300\n6.3160, 100.0300'
  );
  readonly createGeofenceStatus = signal<string | null>(null);
  readonly creatingGeofence = signal(false);
  readonly editingGeofenceId = signal<number | null>(null);

  // Simulation controls
  readonly simPanelOpen = signal(false);
  readonly simVesselId = signal<number>(1);
  readonly simCorridor = signal<string>('KPERLIS');
  readonly simTripCount = signal<number>(3);
  readonly simStepDelayMs = signal<number>(1500);
  readonly simIdleGapMinutes = signal<number>(1);
  readonly simBusy = signal(false);
  readonly simStatusMessage = signal<string | null>(null);
  simLiveStatus = signal<SimulationStatus | null>(null);
  simScheduledStart = signal<string>('');
  simScheduledStop = signal<string>('');
  simIdleGapMs = signal<number>(10000);
  readonly queuedTripItems = signal<StackedTripItemDraft[]>([]);

  // Fleet monitor
  readonly fleetMonitorOpen = signal(false);
  readonly fleetMonitorRows = signal<FleetVesselTripMonitorItem[]>([]);

  readonly loadZones = computed(() =>
    this.geofences().filter((z) => {
      const t = z.zoneType?.toUpperCase();
      return t === 'LOAD_ZONE' || t === 'DREDGING';
    })
  );

  readonly dumpZones = computed(() =>
    this.geofences().filter((z) => {
      const t = z.zoneType?.toUpperCase();
      return t === 'DUMP_ZONE' || t === 'DUMPING';
    })
  );

  readonly simLoadGeofenceId = signal<number | null>(null);
  readonly simDumpGeofenceId = signal<number | null>(null);
  readonly allSimStatuses = signal<SimulationStatus[]>([]);

  // Vessel management (Admin only)
  readonly vesselsPanelOpen = signal(false);
  readonly adminVessels = signal<{
    vesselId: number;
    vesselCode: string;
    vesselName: string;
    vesselType: string;
    imei: string | null;
    draftEmptyM: number;
    draftFullM: number;
    hopperCapacityM3: number;
    isActive: boolean;
  }[]>([]);
  readonly editingVesselId = signal<number | null>(null);
  readonly vesselCodeInput = signal('');
  readonly vesselNameInput = signal('');
  readonly vesselTypeInput = signal('Split Hopper');
  readonly vesselImeiInput = signal('');
  readonly vesselDraftEmptyInput = signal<number>(1.0);
  readonly vesselDraftFullInput = signal<number>(3.5);
  readonly vesselHopperCapInput = signal<number>(1125);
  readonly vesselActiveInput = signal<boolean>(true);
  readonly vesselsBusy = signal(false);
  readonly vesselsMessage = signal<string | null>(null);

  private simPollTimer: ReturnType<typeof setInterval> | null = null;

  private L: typeof LeafletNamespace | null = null;
  private map: LeafletNamespace.Map | null = null;
  private geofenceLayerGroup: LeafletNamespace.LayerGroup | null = null;
  private routeLayerGroup: LeafletNamespace.LayerGroup | null = null;
  private vesselMarkers = new Map<number, LeafletNamespace.Marker>();
  private mapInitialized = false;

  constructor() {
    effect(() => {
      const evt = this.streamService.liveEvents();
      if (!evt || !this.currentUser()) return;

      this.vessels.update((list) =>
        list.map((v) => {
          if (v.vesselId !== evt.vesselId) return v;
          if (this.isAdmin() && this.simFilter() === 'real' && evt.isSimulated) return v;
          if (this.isAdmin() && this.simFilter() === 'simulated' && !evt.isSimulated) return v;

          return {
            ...v,
            latestTelemetry: {
              logId: v.latestTelemetry?.logId ?? 0,
              recordedAt: evt.recordedAt,
              latitude: evt.latitude,
              longitude: evt.longitude,
              speedKmh: evt.speedKmh,
              headingDeg: evt.headingDeg,
              draftMeters: evt.draftMeters,
              ain1Mv: evt.ain1Mv,
              extVoltageMv: evt.extVoltageMv,
              batteryPct: evt.batteryPct,
              gsmSignal: evt.gsmSignal,
              tripId: evt.tripId,
              isSimulated: evt.isSimulated
            }
          };
        })
      );

      this.refreshMapOverlays();
      if (this.selectedVesselId() === evt.vesselId) {
        this.loadTripsAndRoute(evt.vesselId);
      }
      if (this.fleetMonitorOpen()) {
        void this.loadFleetMonitor();
      }
    });

    effect(() => {
      const alert = this.streamService.geofenceAlerts();
      if (!alert || !this.currentUser()) return;

      const toastId = this.nextToastId++;
      const entry = { ...alert, alertId: toastId };

      this.alertHistory.update((list) => [entry, ...list].slice(0, 50));
      this.toasts.update((list) => [{ ...alert, toastId }, ...list].slice(0, 5));

      setTimeout(() => {
        this.dismissToast(toastId);
      }, 6000);
    });
  }

  async ngOnInit(): Promise<void> {
    const user = await this.streamService.checkSession();
    if (user) {
      await this.startAuthenticatedWorkspace();
    }
  }

  async ngOnDestroy(): Promise<void> {
    if (this.simPollTimer) {
      clearInterval(this.simPollTimer);
      this.simPollTimer = null;
    }
    await this.streamService.disconnectHub();
    this.map?.remove();
  }

  async onLoginSubmit(): Promise<void> {
    if (!this.loginUsername.trim() || !this.loginPassword) {
      this.loginError.set('Please enter your username and password.');
      return;
    }

    this.loggingIn.set(true);
    this.loginError.set(null);

    try {
      await this.streamService.login(this.loginUsername.trim(), this.loginPassword);
      this.loginPassword = '';
      this.simFilter.set('all');
      this.selectedTripId.set(null);
      await this.startAuthenticatedWorkspace();
    } catch {
      this.loginError.set('Invalid username or password.');
    } finally {
      this.loggingIn.set(false);
    }
  }

  async onLogout(): Promise<void> {
    this.map?.remove();
    this.map = null;
    this.mapInitialized = false;
    this.vesselMarkers.clear();
    this.selectedTripId.set(null);
    await this.streamService.logout();
  }

  private async startAuthenticatedWorkspace(): Promise<void> {
    setTimeout(async () => {
      await this.ensureMapInitialized();
      await this.streamService.connectHub();
      await this.refreshAll();
    }, 0);
  }

  private async ensureMapInitialized(): Promise<void> {
    if (typeof window === 'undefined' || this.mapInitialized) return;

    const container = document.getElementById('shipsharin-map');
    if (!container) return;

    const leafletModule = await import('leaflet');
    this.L = leafletModule.default ?? leafletModule;

    this.map = this.L.map(container, {
      center: [2.97, 101.27],
      zoom: 12
    });

    this.L.tileLayer('https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png', {
      attribution: '&copy; OpenStreetMap contributors'
    }).addTo(this.map);

    this.geofenceLayerGroup = this.L.layerGroup().addTo(this.map);
    this.routeLayerGroup = this.L.layerGroup().addTo(this.map);
    this.mapInitialized = true;
  }

  simStatusForVessel(vesselId: number): SimulationStatus | null {
    if (this.simLiveStatus()?.vesselId === vesselId) {
      return this.simLiveStatus();
    }
    return this.allSimStatuses().find(s => s.vesselId === vesselId) ?? null;
  }

  toggleVesselsPanel(): void {
    this.vesselsMessage.set(null);
    const next = !this.vesselsPanelOpen();
    this.vesselsPanelOpen.set(next);
    if (next) {
      void this.loadAdminVessels();
    }
  }

  toggleFleetMonitor(): void {
    const next = !this.fleetMonitorOpen();
    this.fleetMonitorOpen.set(next);
    if (next) {
      void this.loadFleetMonitor();
    }
  }

  async loadFleetMonitor(): Promise<void> {
    try {
      const params = new URLSearchParams();
      params.set('simFilter', this.simFilter());
      const fromIso = this.buildFromIso();
      const toIso = this.buildToIso();
      if (fromIso) params.set('from', fromIso);
      if (toIso) params.set('to', toIso);

      const res = await fetch(`${environment.apiBaseUrl}/api/trips/fleet-monitor?${params.toString()}`, {
        credentials: 'include'
      });
      if (res.ok) {
        const data = await res.json();
        this.fleetMonitorRows.set(data.vessels ?? []);
        if (this.isAdmin() && Array.isArray(data.simulations)) {
          this.allSimStatuses.set(data.simulations);
        }
      }
    } catch {
      // Keep existing monitor state on transient error
    }
  }

  async focusVesselFromMonitor(vesselId: number): Promise<void> {
    this.fleetMonitorOpen.set(false);
    await this.selectVessel(vesselId);
  }

  async loadAdminVessels(): Promise<void> {
    try {
      const res = await fetch(`${environment.apiBaseUrl}/api/admin/vessels`, {
        credentials: 'include'
      });
      if (!res.ok) {
        this.vesselsMessage.set(`Failed to load vessels (${res.status}).`);
        return;
      }
      this.adminVessels.set(await res.json());
    } catch {
      this.vesselsMessage.set('Network error loading vessels.');
    }
  }

  startEditVessel(v: {
    vesselId: number;
    vesselCode: string;
    vesselName: string;
    vesselType: string;
    imei: string | null;
    draftEmptyM: number;
    draftFullM: number;
    hopperCapacityM3: number;
    isActive: boolean;
  }): void {
    this.editingVesselId.set(v.vesselId);
    this.vesselCodeInput.set(v.vesselCode);
    this.vesselNameInput.set(v.vesselName);
    this.vesselTypeInput.set(v.vesselType);
    this.vesselImeiInput.set(v.imei ?? '');
    this.vesselDraftEmptyInput.set(v.draftEmptyM);
    this.vesselDraftFullInput.set(v.draftFullM);
    this.vesselHopperCapInput.set(v.hopperCapacityM3);
    this.vesselActiveInput.set(v.isActive);
    this.vesselsMessage.set(null);
  }

  resetVesselForm(): void {
    this.editingVesselId.set(null);
    this.vesselCodeInput.set('');
    this.vesselNameInput.set('');
    this.vesselTypeInput.set('Split Hopper');
    this.vesselImeiInput.set('');
    this.vesselDraftEmptyInput.set(1.0);
    this.vesselDraftFullInput.set(3.5);
    this.vesselHopperCapInput.set(1125);
    this.vesselActiveInput.set(true);
  }

  async saveVessel(): Promise<void> {
    if (!this.vesselCodeInput().trim() ||
      !this.vesselNameInput().trim() ||
      !this.vesselImeiInput().trim()) {
      this.vesselsMessage.set('Vessel Code, Vessel Name, and IMEI are required.');
      return;
    }

    this.vesselsBusy.set(true);
    this.vesselsMessage.set(null);
    const editId = this.editingVesselId();
    const url = editId
      ? `${environment.apiBaseUrl}/api/admin/vessels/${editId}`
      : `${environment.apiBaseUrl}/api/admin/vessels`;
    const method = editId ? 'PUT' : 'POST';

    try {
      const res = await fetch(url, {
        method,
        headers: { 'Content-Type': 'application/json' },
        credentials: 'include',
        body: JSON.stringify({
          vesselCode: this.vesselCodeInput().trim(),
          vesselName: this.vesselNameInput().trim(),
          vesselType: this.vesselTypeInput().trim() || 'Split Hopper',
          imei: this.vesselImeiInput().trim() || null,
          draftEmptyM: Number(this.vesselDraftEmptyInput()),
          draftFullM: Number(this.vesselDraftFullInput()),
          hopperCapacityM3: Number(this.vesselHopperCapInput()),
          isActive: this.vesselActiveInput()
        })
      });

      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        this.vesselsMessage.set(body.error ?? `Save failed (${res.status}).`);
        return;
      }

      this.vesselsMessage.set(editId ? 'Vessel updated.' : 'Vessel created.');
      this.resetVesselForm();
      await Promise.all([this.loadAdminVessels(), this.refreshAll()]);
    } catch {
      this.vesselsMessage.set('Network error saving vessel.');
    } finally {
      this.vesselsBusy.set(false);
    }
  }

  async deactivateVessel(vesselId: number, vesselCode: string): Promise<void> {
    this.vesselsBusy.set(true);
    this.vesselsMessage.set(null);
    try {
      const res = await fetch(`${environment.apiBaseUrl}/api/admin/vessels/${vesselId}`, {
        method: 'DELETE',
        credentials: 'include'
      });
      if (!res.ok) {
        this.vesselsMessage.set(`Deactivate failed (${res.status}).`);
        return;
      }
      this.vesselsMessage.set(`Deactivated vessel "${vesselCode}" and stopped any active simulation.`);
      await Promise.all([this.loadAdminVessels(), this.refreshAll()]);
    } catch {
      this.vesselsMessage.set('Network error deactivating vessel.');
    } finally {
      this.vesselsBusy.set(false);
    }
  }

  toggleUsersPanel(): void {
    this.usersMessage.set(null);
    const next = !this.usersPanelOpen();
    this.usersPanelOpen.set(next);
    if (next) {
      void this.loadUsers();
    }
  }

  async loadUsers(): Promise<void> {
    try {
      const res = await fetch(`${environment.apiBaseUrl}/api/admin/users`, {
        credentials: 'include'
      });
      if (res.ok) {
        const list = await res.json();
        this.usersList.set(list);
        if (!this.passwordTargetUserId() && list.length > 0) {
          this.passwordTargetUserId.set(list[0].userId);
        }
      }
    } catch {
      this.usersMessage.set('Failed to load accounts.');
    }
  }

  async createStandardUser(): Promise<void> {
    const username = this.newUsername().trim();
    const password = this.newUserPassword();
    if (!username || !password) {
      this.usersMessage.set('Enter both username and password.');
      return;
    }

    this.usersBusy.set(true);
    this.usersMessage.set(null);
    try {
      const res = await fetch(`${environment.apiBaseUrl}/api/admin/users`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        credentials: 'include',
        body: JSON.stringify({ username, password })
      });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        this.usersMessage.set(body.error ?? `Create failed (${res.status}).`);
        return;
      }
      this.newUsername.set('');
      this.newUserPassword.set('');
      this.usersMessage.set(`Created Standard account "${username}".`);
      await this.loadUsers();
    } catch {
      this.usersMessage.set('Network error creating account.');
    } finally {
      this.usersBusy.set(false);
    }
  }

  async submitPasswordChange(): Promise<void> {
    const userId = this.passwordTargetUserId();
    const newPassword = this.newPasswordValue();
    if (!userId || !newPassword) {
      this.usersMessage.set('Select an account and enter a new password.');
      return;
    }

    this.usersBusy.set(true);
    this.usersMessage.set(null);
    try {
      const res = await fetch(`${environment.apiBaseUrl}/api/admin/users/${userId}/password`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        credentials: 'include',
        body: JSON.stringify({ newPassword })
      });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        this.usersMessage.set(body.error ?? `Password update failed (${res.status}).`);
        return;
      }
      this.newPasswordValue.set('');
      this.usersMessage.set('Password updated.');
    } catch {
      this.usersMessage.set('Network error updating password.');
    } finally {
      this.usersBusy.set(false);
    }
  }

  async deleteStandardUser(user: { userId: number; username: string; role: string }): Promise<void> {
    if (user.role !== 'Standard') return;
    this.usersBusy.set(true);
    this.usersMessage.set(null);
    try {
      const res = await fetch(`${environment.apiBaseUrl}/api/admin/users/${user.userId}`, {
        method: 'DELETE',
        credentials: 'include'
      });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        this.usersMessage.set(body.error ?? `Delete failed (${res.status}).`);
        return;
      }
      this.usersMessage.set(`Deleted Standard account "${user.username}".`);
      await this.loadUsers();
    } catch {
      this.usersMessage.set('Network error deleting account.');
    } finally {
      this.usersBusy.set(false);
    }
  }

  // Date-range filter inputs (YYYY-MM-DD from <input type="date">)
  fromDateInput = '';
  toDateInput = '';
  readonly rangeError = signal<string | null>(null);

  private buildFromIso(): string | undefined {
    const val = this.fromDateInput.trim();
    if (!val) return undefined;
    const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(val);
    if (!match) return undefined;
    const year = Number(match[1]);
    if (year < 2000 || year > 2100) return undefined;
    return `${val}T00:00:00.000Z`;
  }

  private buildToIso(): string | undefined {
    const val = this.toDateInput.trim();
    if (!val) return undefined;
    const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(val);
    if (!match) return undefined;
    const year = Number(match[1]);
    if (year < 2000 || year > 2100) return undefined;
    return `${val}T23:59:59.999Z`;
  }

  async applyDateRange(): Promise<void> {
    this.rangeError.set(null);

    if (this.fromDateInput && !this.buildFromIso()) {
      this.rangeError.set('Enter a valid 4-digit From year (2000–2100).');
      return;
    }
    if (this.toDateInput && !this.buildToIso()) {
      this.rangeError.set('Enter a valid 4-digit To year (2000–2100).');
      return;
    }
    if (this.fromDateInput && this.toDateInput && this.fromDateInput > this.toDateInput) {
      this.rangeError.set('From date must be on or before To date.');
      return;
    }

    this.selectedTripId.set(null);
    await this.refreshAll();
  }

  async setTodayRange(): Promise<void> {
    const today = new Date().toISOString().slice(0, 10);
    this.fromDateInput = today;
    this.toDateInput = today;
    this.rangeError.set(null);
    this.selectedTripId.set(null);
    await this.refreshAll();
  }

  async clearDateRange(): Promise<void> {
    this.fromDateInput = '';
    this.toDateInput = '';
    this.rangeError.set(null);
    this.selectedTripId.set(null);
    await this.refreshAll();
  }

  async onSimFilterChange(mode: SimFilterMode): Promise<void> {
    if (!this.isAdmin()) return;
    this.simFilter.set(mode);
    this.selectedTripId.set(null);
    await this.refreshAll();
  }

  toggleRoute(checked: boolean): void {
    this.showRoute.set(checked);
    this.refreshMapOverlays();
  }

  toggleDiagnostics(): void {
    this.diagnosticsOpen.update((open) => !open);
  }

  dismissToast(toastId: number): void {
    this.toasts.update((list) => list.filter((t) => t.toastId !== toastId));
  }

  toggleAlertsDrawer(): void {
    this.alertsDrawerOpen.update((open) => !open);
  }

  clearAlertHistory(): void {
    this.alertHistory.set([]);
  }

  async selectVessel(vesselId: number): Promise<void> {
    this.selectedVesselId.set(vesselId);
    this.selectedTripId.set(null);
    await this.loadTripsAndRoute(vesselId);
    this.centerOnSelectedVessel();
  }

  selectTrip(trip: TripItem): void {
    if (this.selectedTripId() === trip.tripId) {
      this.selectedTripId.set(null);
    } else {
      this.selectedTripId.set(trip.tripId);
    }
    this.refreshMapOverlays();
    this.zoomToSelectedTripIfPossible();
  }

  clearSelectedTrip(): void {
    this.selectedTripId.set(null);
    this.refreshMapOverlays();
  }

  toggleCreateGeofence(): void {
    this.createGeofenceStatus.set(null);
    this.createGeofenceOpen.update((v) => !v);
  }

  async submitNewGeofence(): Promise<void> {
    const name = this.newGeofenceName().trim();
    if (!name) {
      this.createGeofenceStatus.set('Enter a geofence name.');
      return;
    }

    const lines = this.newGeofenceCoordsText()
      .split(/\r?\n/)
      .map((l) => l.trim())
      .filter((l) => l.length > 0);

    const points: number[][] = [];
    for (const line of lines) {
      const parts = line.split(',').map((p) => Number(p.trim()));
      if (parts.length !== 2 || Number.isNaN(parts[0]) || Number.isNaN(parts[1])) {
        this.createGeofenceStatus.set(`Invalid coordinate line: "${line}". Use "lat, lng".`);
        return;
      }
      points.push([parts[0], parts[1]]);
    }

    if (points.length < 3) {
      this.createGeofenceStatus.set('Enter at least 3 "lat, lng" points to form a polygon.');
      return;
    }

    this.creatingGeofence.set(true);
    this.createGeofenceStatus.set(null);

    const editId = this.editingGeofenceId();
    const url = editId
      ? `${environment.apiBaseUrl}/api/admin/geofences/${editId}`
      : `${environment.apiBaseUrl}/api/admin/geofences`;
    const method = editId ? 'PUT' : 'POST';

    try {
      const res = await fetch(url, {
        method,
        headers: { 'Content-Type': 'application/json' },
        credentials: 'include',
        body: JSON.stringify({
          name,
          zoneType: this.newGeofenceType(),
          latLngPoints: points,
          isActive: true
        })
      });

      if (!res.ok) {
        const errText = await res.text();
        this.createGeofenceStatus.set(`Failed (${res.status}): ${errText}`);
        return;
      }

      this.newGeofenceName.set('');
      this.editingGeofenceId.set(null);
      this.createGeofenceOpen.set(false);
      this.refreshAll();
    } catch {
      this.createGeofenceStatus.set(`Network error calling ${url}.`);
    } finally {
      this.creatingGeofence.set(false);
    }
  }

  openCreateGeofence(): void {
    this.editingGeofenceId.set(null);
    this.newGeofenceName.set('');
    this.newGeofenceType.set('DUMP_ZONE');
    this.newGeofenceCoordsText.set(
      '2.9900, 101.3400\n2.9960, 101.3400\n2.9960, 101.3480\n2.9900, 101.3480'
    );
    this.createGeofenceStatus.set(null);
    this.createGeofenceOpen.set(true);
  }

  startEditGeofence(zone: GeofenceItem): void {
    this.editingGeofenceId.set(zone.geofenceId);
    this.newGeofenceName.set(zone.name);
    const zoneTypeUpper = zone.zoneType?.toUpperCase() ?? '';
    const isLoad = zoneTypeUpper === 'LOAD_ZONE' || zoneTypeUpper === 'DREDGING';
    this.newGeofenceType.set(isLoad ? 'LOAD_ZONE' : 'DUMP_ZONE');

    try {
      const parsed = JSON.parse(zone.geoJsonGeometry);
      const ring: [number, number][] = parsed?.coordinates?.[0] ?? [];
      // GeoJSON ring is [lng, lat]; convert to "lat, lng" and drop duplicate closing vertex if present
      const latLngLines = ring
        .slice(0, ring.length > 1 && ring[0][0] === ring[ring.length - 1][0] && ring[0][1] === ring[ring.length - 1][1] ? -1 : undefined)
        .map(([lng, lat]) => `${lat}, ${lng}`);
      this.newGeofenceCoordsText.set(latLngLines.join('\n'));
    } catch {
      this.newGeofenceCoordsText.set('');
    }

    this.createGeofenceStatus.set(null);
    this.createGeofenceOpen.set(true);
  }

  async deleteGeofence(zone: GeofenceItem): Promise<void> {
    this.createGeofenceStatus.set(null);
    try {
      const res = await fetch(`${environment.apiBaseUrl}/api/admin/geofences/${zone.geofenceId}`, {
        method: 'DELETE',
        credentials: 'include'
      });
      if (!res.ok) {
        this.createGeofenceStatus.set(`Delete failed (${res.status}).`);
        return;
      }
      this.refreshAll();
    } catch {
      this.createGeofenceStatus.set('Network error deleting geofence.');
    }
  }

  async refreshAll(): Promise<void> {
    this.loading.set(true);
    this.errorMsg.set(null);

    try {
      const effectiveFilter: SimFilterMode = this.isAdmin() ? this.simFilter() : 'all';
      const [vesselList, zoneList] = await Promise.all([
        this.streamService.getVessels(effectiveFilter),
        this.streamService.getGeofences()
      ]);

      this.vessels.set(vesselList);
      this.geofences.set(zoneList);

      let activeId = this.selectedVesselId();
      if (activeId === null && vesselList.length > 0) {
        activeId = vesselList[0].vesselId;
        this.selectedVesselId.set(activeId);
      }

      if (activeId !== null) {
        await this.loadTripsAndRoute(activeId);
      }

      this.refreshMapOverlays();
      this.centerOnSelectedVessel();
      void this.loadFleetMonitor();
    } catch (err) {
      this.errorMsg.set(
        err instanceof Error ? err.message : 'Failed to load data from ShipSharin.Api'
      );
    } finally {
      this.loading.set(false);
    }
  }

  private async loadTripsAndRoute(vesselId: number): Promise<void> {
    const effectiveFilter: SimFilterMode = this.isAdmin() ? this.simFilter() : 'all';
    const fromIso = this.buildFromIso();
    const toIso = this.buildToIso();

    const [tripsRes, routeList] = await Promise.all([
      this.streamService.getTrips(vesselId, effectiveFilter, fromIso, toIso),
      this.streamService.getRoute(vesselId, effectiveFilter, fromIso, toIso)
    ]);
    this.tripsSummary.set(tripsRes);
    this.routePoints.set(routeList);
    this.refreshMapOverlays();
  }

  computeLoadDumpStatus(vessel: VesselStatus): string {
    const lt = vessel.latestTelemetry;
    if (!lt || lt.draftMeters === null) return 'UNKNOWN';

    const draft = lt.draftMeters;
    const empty = vessel.draftEmptyM;
    const full = vessel.draftFullM;
    const span = Math.max(0.2, full - empty);

    const pts = this.routePoints();
    let draftDropping = false;
    if (pts.length >= 2) {
      const prev = pts[pts.length - 2].draftMeters;
      if (prev !== null && prev - draft >= 0.1) {
        draftDropping = true;
      }
    }

    if (draftDropping && draft < full - span * 0.25) {
      return 'DUMPING';
    }
    if (draft >= empty + span * 0.65) {
      return 'LOADED';
    }
    if (draft <= empty + 0.35) {
      return 'EMPTY';
    }
    return 'TRANSIT';
  }

  private createHeadingDivIcon(headingDeg: number | null): LeafletNamespace.DivIcon | null {
    if (!this.L) return null;
    const angle = headingDeg ?? 0;
    return this.L.divIcon({
      className: 'vessel-heading-icon',
      html: `<div style="transform: rotate(${angle}deg); width: 28px; height: 28px; display: flex; align-items: center; justify-content: center;">
        <svg width="24" height="24" viewBox="0 0 24 24" fill="none">
          <polygon points="12,2 20,21 12,16.5 4,21" fill="#22c55e" stroke="#ffffff" stroke-width="2"/>
        </svg>
      </div>`,
      iconSize: [28, 28],
      iconAnchor: [14, 14]
    });
  }

  private refreshMapOverlays(): void {
    if (!this.L || !this.map || !this.geofenceLayerGroup || !this.routeLayerGroup) return;

    this.geofenceLayerGroup.clearLayers();
    for (const zone of this.geofences()) {
      try {
        const geom = JSON.parse(zone.geoJsonGeometry);
        const zoneTypeUpper = zone.zoneType?.toUpperCase() ?? '';
        const isDump = zoneTypeUpper === 'DUMP_ZONE' || zoneTypeUpper === 'DUMPING';
        const color = isDump ? '#d97706' : '#0284c7';
        const layer = this.L.geoJSON(geom, {
          style: {
            color,
            weight: 2,
            fillOpacity: 0.18
          }
        }).bindPopup(`<strong>${zone.name}</strong><br/>Type: ${zone.zoneType}`);
        layer.addTo(this.geofenceLayerGroup);
      } catch {
        // Ignore malformed GeoJSON entry
      }
    }

    this.routeLayerGroup.clearLayers();
    const activeTripId = this.selectedTripId();
    const allPts = this.routePoints();

    if (this.showRoute() && allPts.length > 1) {
      if (activeTripId !== null) {
        // Dim full route, highlight selected trip's path
        const fullCoords = allPts.map((p) => [p.latitude, p.longitude] as [number, number]);
        this.L.polyline(fullCoords, {
          color: '#64748b',
          weight: 2,
          opacity: 0.45,
          dashArray: '4 4'
        }).addTo(this.routeLayerGroup);

        const tripPts = allPts.filter((p) => p.tripId === activeTripId);
        if (tripPts.length > 1) {
          const tripCoords = tripPts.map((p) => [p.latitude, p.longitude] as [number, number]);
          this.L.polyline(tripCoords, {
            color: '#f59e0b',
            weight: 5,
            opacity: 0.95
          })
            .bindPopup(`Highlighted Trip #${activeTripId}`)
            .addTo(this.routeLayerGroup);
        }
      } else {
        const coords = allPts.map((p) => [p.latitude, p.longitude] as [number, number]);
        this.L.polyline(coords, {
          color: '#2563eb',
          weight: 3,
          opacity: 0.85
        }).addTo(this.routeLayerGroup);
      }
    }

    for (const v of this.vessels()) {
      const lt = v.latestTelemetry;
      if (!lt) continue;

      const latLng: [number, number] = [lt.latitude, lt.longitude];
      const icon = this.createHeadingDivIcon(lt.headingDeg);
      const popupText = `<strong>${v.vesselCode}</strong> (${v.vesselName})<br/>Draft: ${lt.draftMeters ?? 'N/A'} m | Speed: ${lt.speedKmh ?? 0} km/h | Heading: ${lt.headingDeg ?? 0}°`;

      const existing = this.vesselMarkers.get(v.vesselId);
      if (existing) {
        existing.setLatLng(latLng).setPopupContent(popupText);
        if (icon) existing.setIcon(icon);
      } else if (icon) {
        const marker = this.L.marker(latLng, { icon })
          .bindPopup(popupText)
          .addTo(this.map);
        marker.on('click', () => this.selectVessel(v.vesselId));
        this.vesselMarkers.set(v.vesselId, marker);
      }
    }
  }

  private zoomToSelectedTripIfPossible(): void {
    if (!this.map || this.selectedTripId() === null) return;
    const tripPts = this.routePoints().filter((p) => p.tripId === this.selectedTripId());
    if (tripPts.length > 0) {
      const first = tripPts[0];
      this.map.setView([first.latitude, first.longitude], this.map.getZoom(), { animate: true });
    }
  }

  private centerOnSelectedVessel(): void {
    if (!this.map || this.selectedTripId() !== null) return;
    const active = this.vessels().find((v) => v.vesselId === this.selectedVesselId());
    if (active?.latestTelemetry) {
      this.map.setView(
        [active.latestTelemetry.latitude, active.latestTelemetry.longitude],
        this.map.getZoom(),
        { animate: true }
      );
    }
  }

  selectedVessel(): VesselStatus | undefined {
    return this.vessels().find((v) => v.vesselId === this.selectedVesselId());
  }

  toggleSimPanel(): void {
    this.simStatusMessage.set(null);
    const next = !this.simPanelOpen();
    this.simPanelOpen.set(next);
    if (next) {
      const selected = this.selectedVesselId() ?? this.vessels()[0]?.vesselId ?? 1;
      this.simVesselId.set(selected);
      void this.refreshSimStatus();
    }
  }

  async refreshSimStatus(): Promise<void> {
    const vesselId = this.simVesselId();
    if (!vesselId) return;

    try {
      const res = await fetch(
        `${environment.apiBaseUrl}/api/admin/simulations/status?vesselId=${vesselId}`,
        { credentials: 'include' }
      );
      if (res.ok) {
        const data = await res.json();
        this.simLiveStatus.set(data);
        if (!data.isRunning && this.simPollTimer) {
          clearInterval(this.simPollTimer);
          this.simPollTimer = null;
        }
      }
    } catch {
      // Ignore transient poll error
    }
  }

  private toIsoOrNull(localDateTime: string): string | null {
    const trimmed = localDateTime.trim();
    if (!trimmed) return null;
    const parsed = new Date(trimmed);
    return Number.isNaN(parsed.getTime()) ? null : parsed.toISOString();
  }

  async startSimulation(): Promise<void> {
    const vesselId = Number(this.simVesselId());
    if (!vesselId) {
      this.simStatusMessage.set('Select a vessel first.');
      return;
    }

    const scheduledStartAt = this.toIsoOrNull(this.simScheduledStart());
    const scheduledStopAt = this.toIsoOrNull(this.simScheduledStop());

    if (scheduledStartAt && scheduledStopAt && new Date(scheduledStopAt) <= new Date(scheduledStartAt)) {
      this.simStatusMessage.set('Scheduled Stop must be later than Scheduled Start.');
      return;
    }

    let itemsToRun: StackedTripItemDraft[];
    const existingQueue = this.queuedTripItems();

    if (existingQueue.length > 0) {
      itemsToRun = existingQueue;
    } else {
      const loadGeofenceId = this.simLoadGeofenceId() ?? this.loadZones()[0]?.geofenceId ?? null;
      const dumpGeofenceId = this.simDumpGeofenceId() ?? this.dumpZones()[0]?.geofenceId ?? null;

      if (!loadGeofenceId || !dumpGeofenceId) {
        this.simStatusMessage.set('Select both an active Dredging Zone and Dumping Zone first.');
        return;
      }

      const tripCount = Math.min(20, Math.max(1, Number(this.simTripCount()) || 1));
      const stepDelayMs = Math.min(15000, Math.max(300, Number(this.simStepDelayMs()) || 1500));
      const idleGapMinutes = Math.min(60, Math.max(0, Number(this.simIdleGapMinutes()) || 0));

      itemsToRun = [{
        loadGeofenceId,
        dumpGeofenceId,
        tripCount,
        stepDelayMs,
        idleGapMinutes,
        scheduledStartAt,
        scheduledStopAt
      }];
    }

    this.simBusy.set(true);
    this.simStatusMessage.set(null);

    try {
      const res = await fetch(`${environment.apiBaseUrl}/api/admin/simulations/stack`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        credentials: 'include',
        body: JSON.stringify({
          vesselId,
          items: itemsToRun,
          appendToExisting: false
        })
      });

      if (!res.ok) {
        const errText = await res.text();
        this.simStatusMessage.set(`Start failed (${res.status}): ${errText}`);
        return;
      }

      const status: SimulationStatus = await res.json();
      this.simLiveStatus.set(status);
      this.queuedTripItems.set([]);

      const totalTripsPlanned = itemsToRun.reduce((sum, item) => sum + item.tripCount, 0);
      if (status.state === 'Scheduled' && status.scheduledStartAt) {
        this.simStatusMessage.set(
          `Scheduled ${totalTripsPlanned} trip(s) across ${itemsToRun.length} stack item(s) starting at ${new Date(status.scheduledStartAt).toLocaleString()}.`
        );
      } else {
        this.simStatusMessage.set(
          `Started ${totalTripsPlanned} simulated trip(s) across ${itemsToRun.length} stack item(s).`
        );
      }

      if (this.simPollTimer) {
        clearInterval(this.simPollTimer);
      }
      this.simPollTimer = setInterval(() => {
        void this.refreshSimStatus();
      }, 1500);
    } catch {
      this.simStatusMessage.set('Network error starting simulation.');
    } finally {
      this.simBusy.set(false);
    }
  }

  async stopSimulation(): Promise<void> {
    const vesselId = Number(this.simVesselId());
    this.simBusy.set(true);
    this.simStatusMessage.set(null);

    try {
      const res = await fetch(
        `${environment.apiBaseUrl}/api/admin/simulations/stop?vesselId=${vesselId}`,
        {
          method: 'POST',
          credentials: 'include'
        }
      );

      if (!res.ok) {
        const errText = await res.text();
        this.simStatusMessage.set(`Stop failed (${res.status}): ${errText}`);
        return;
      }

      if (this.simPollTimer) {
        clearInterval(this.simPollTimer);
        this.simPollTimer = null;
      }
      await this.refreshSimStatus();
      this.simStatusMessage.set('Simulation stopped.');
    } catch {
      this.simStatusMessage.set('Network error stopping simulation.');
    } finally {
      this.simBusy.set(false);
    }
  }

  private buildCurrentTripItemDraft(): StackedTripItemDraft | null {
    const loadId = this.simLoadGeofenceId() ?? this.loadZones()[0]?.geofenceId ?? null;
    const dumpId = this.simDumpGeofenceId() ?? this.dumpZones()[0]?.geofenceId ?? null;
    if (!loadId || !dumpId) {
      this.simStatusMessage.set('Select both an active Dredging Zone and Dumping Zone first.');
      return null;
    }

    const scheduledStartAt = this.toIsoOrNull(this.simScheduledStart());
    const scheduledStopAt = this.toIsoOrNull(this.simScheduledStop());

    if (scheduledStartAt && scheduledStopAt && new Date(scheduledStopAt) <= new Date(scheduledStartAt)) {
      this.simStatusMessage.set('Scheduled Stop must be later than Scheduled Start.');
      return null;
    }

    const tripCount = Math.min(20, Math.max(1, Number(this.simTripCount()) || 1));
    const stepDelayMs = Math.min(15000, Math.max(300, Number(this.simStepDelayMs()) || 1500));
    const idleGapMinutes = Math.min(60, Math.max(0, Number(this.simIdleGapMinutes()) || 0));

    const startRaw = this.simScheduledStart().trim();
    const stopRaw = this.simScheduledStop().trim();

    return {
      loadGeofenceId: loadId,
      dumpGeofenceId: dumpId,
      tripCount,
      stepDelayMs,
      idleGapMinutes,
      scheduledStartAt,
      scheduledStopAt
    };
  }

  addTripToStack(): void {
    this.simStatusMessage.set(null);
    const draft = this.buildCurrentTripItemDraft();
    if (!draft) return;

    this.queuedTripItems.update(list => [...list, draft]);
    this.simStatusMessage.set(`Added item #${this.queuedTripItems().length} to stack.`);
  }

  removeQueuedTripItem(index: number): void {
    this.queuedTripItems.update(list => list.filter((_, i) => i !== index));
  }

  clearQueuedTripItems(): void {
    this.queuedTripItems.set([]);
  }

  zoneNameById(id: number | null): string {
    if (!id) return 'None';
    return this.geofences().find(z => z.geofenceId === id)?.name ?? `#${id}`;
  }
}