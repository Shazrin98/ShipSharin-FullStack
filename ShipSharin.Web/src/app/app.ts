import {
  AfterViewInit,
  Component,
  OnDestroy,
  effect,
  inject,
  signal
} from '@angular/core';
import { CommonModule } from '@angular/common';
import type * as LeafletNamespace from 'leaflet';
import {
  GeofenceItem,
  RoutePoint,
  TelemetryStreamService,
  TripsSummaryResponse,
  VesselStatus
} from './services/telemetry-stream.service';

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [CommonModule],
  templateUrl: './app.html',
  styleUrl: './app.css'
})
export class App implements AfterViewInit, OnDestroy {
  private readonly streamService = inject(TelemetryStreamService);

  readonly vessels = signal<VesselStatus[]>([]);
  readonly geofences = signal<GeofenceItem[]>([]);
  readonly tripsSummary = signal<TripsSummaryResponse>({
    totalTrips: 0,
    totalDumpM3: 0,
    trips: []
  });
  readonly routePoints = signal<RoutePoint[]>([]);
  readonly selectedVesselId = signal<number | null>(null);
  readonly includeSimulated = signal<boolean>(false);
  readonly showRoute = signal<boolean>(true);
  readonly loading = signal<boolean>(false);
  readonly errorMsg = signal<string | null>(null);
  readonly hubState = this.streamService.hubState;

  private L: typeof LeafletNamespace | null = null;
  private map: LeafletNamespace.Map | null = null;
  private geofenceLayerGroup: LeafletNamespace.LayerGroup | null = null;
  private routeLayerGroup: LeafletNamespace.LayerGroup | null = null;
  private vesselMarkers = new Map<number, LeafletNamespace.CircleMarker>();

  constructor() {
    effect(() => {
      const evt = this.streamService.liveEvents();
      if (!evt) return;

      this.vessels.update((list) =>
        list.map((v) => {
          if (v.vesselId !== evt.vesselId) return v;
          if (!this.includeSimulated() && evt.isSimulated) return v;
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
    });
  }

  async ngAfterViewInit(): Promise<void> {
    if (typeof window === 'undefined') return;

    const leafletModule = await import('leaflet');
    this.L = leafletModule.default ?? leafletModule;

    this.map = this.L.map('shipsharin-map', {
      center: [2.97, 101.27],
      zoom: 12
    });

    this.L.tileLayer('https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png', {
      attribution: '&copy; OpenStreetMap contributors'
    }).addTo(this.map);

    this.geofenceLayerGroup = this.L.layerGroup().addTo(this.map);
    this.routeLayerGroup = this.L.layerGroup().addTo(this.map);

    await this.streamService.connectHub();
    await this.refreshAll();
  }

  async ngOnDestroy(): Promise<void> {
    await this.streamService.disconnectHub();
    this.map?.remove();
  }

  async toggleSimulated(checked: boolean): Promise<void> {
    this.includeSimulated.set(checked);
    await this.refreshAll();
  }

  async toggleRoute(checked: boolean): Promise<void> {
    this.showRoute.set(checked);
    this.refreshMapOverlays();
  }

  async selectVessel(vesselId: number): Promise<void> {
    this.selectedVesselId.set(vesselId);
    await this.loadTripsAndRoute(vesselId);
    this.centerOnSelectedVessel();
  }

  async refreshAll(): Promise<void> {
    this.loading.set(true);
    this.errorMsg.set(null);

    try {
      const sim = this.includeSimulated();
      const [vesselList, zoneList] = await Promise.all([
        this.streamService.getVessels(sim),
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
    } catch (err) {
      this.errorMsg.set(
        err instanceof Error ? err.message : 'Failed to load data from ShipSharin.Api'
      );
    } finally {
      this.loading.set(false);
    }
  }

  private async loadTripsAndRoute(vesselId: number): Promise<void> {
    const sim = this.includeSimulated();
    const [tripsRes, routeList] = await Promise.all([
      this.streamService.getTrips(vesselId, sim),
      this.streamService.getRoute(vesselId, sim)
    ]);
    this.tripsSummary.set(tripsRes);
    this.routePoints.set(routeList);
    this.refreshMapOverlays();
  }

  private refreshMapOverlays(): void {
    if (!this.L || !this.map || !this.geofenceLayerGroup || !this.routeLayerGroup) return;

    this.geofenceLayerGroup.clearLayers();
    for (const zone of this.geofences()) {
      try {
        const geom = JSON.parse(zone.geoJsonGeometry);
        const color = zone.zoneType === 'DUMP_ZONE' ? '#d97706' : '#0284c7';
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
    if (this.showRoute() && this.routePoints().length > 1) {
      const latLngs = this.routePoints().map(
        (p) => [p.latitude, p.longitude] as [number, number]
      );
      this.L.polyline(latLngs, {
        color: '#2563eb',
        weight: 3,
        opacity: 0.85
      }).addTo(this.routeLayerGroup);
    }

    for (const v of this.vessels()) {
      const lt = v.latestTelemetry;
      if (!lt) continue;

      const existing = this.vesselMarkers.get(v.vesselId);
      const latLng: [number, number] = [lt.latitude, lt.longitude];
      const popupText = `<strong>${v.vesselCode}</strong> (${v.vesselName})<br/>Draft: ${lt.draftMeters ?? 'N/A'} m | Speed: ${lt.speedKmh ?? 0} km/h`;

      if (existing) {
        existing.setLatLng(latLng).setPopupContent(popupText);
      } else {
        const marker = this.L.circleMarker(latLng, {
          radius: 8,
          color: '#ffffff',
          weight: 2,
          fillColor: '#16a34a',
          fillOpacity: 0.95
        })
          .bindPopup(popupText)
          .addTo(this.map);
        marker.on('click', () => this.selectVessel(v.vesselId));
        this.vesselMarkers.set(v.vesselId, marker);
      }
    }
  }

  private centerOnSelectedVessel(): void {
    if (!this.map) return;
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
}