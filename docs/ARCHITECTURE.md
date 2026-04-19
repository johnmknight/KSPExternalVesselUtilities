# KSPEVU architecture (v0.1 plan)

## What it does

In-game KSP 1.12.5 plugin that watches the active vessel, exports its
geometry on change, caches it, and notifies external consumers via MQTT.

## Data flow

```
KSP Flight Scene
      │
      │  GameEvents.onVesselChange / onPartCouple / onPartDie
      ▼
┌───────────────────────────────────────────────────┐
│  KSPEVU Plugin (this project)                     │
│                                                   │
│  VesselExporter:                                  │
│    walk vessel.parts → extract MeshFilter data    │
│    compute structural hash (SHA256)               │
│    lookup in Cache/                               │
│      hit  → reuse existing <hash>.glb             │
│      miss → SharpGLTF writes <hash>.glb           │
│    update Cache/index.json                        │
│                                                   │
│  ModelServer (HttpListener :8090):                │
│    GET /vessel/<hash>.glb → Cache/<hash>.glb      │
│    GET /viewer/...        → GameData/.../viewer/  │
│                                                   │
│  MqttBridge:                                      │
│    publish ksp/vessel_model/ready (retained)      │
│    {id, structureHash, url, partCount, ...}       │
└───────────────────────────────────────────────────┘
                        │
                        │  MQTT
                        ▼
                 Mosquitto (appserv1)
                        │
      ┌─────────────────┼─────────────────────┐
      ▼                 ▼                     ▼
  Browser         Mission-control         Other mods
  Viewer          dashboards              (MarchogSystemsOps,
  (bundled)       (CommandDeck, etc.)      CommandDeck, etc.)
      │                                       │
      ▼                                       ▼
  GET /vessel/<hash>.glb                  GET /vessel/<hash>.glb
      (from KSPEVU HTTP listener)
```

## Key architectural decisions

**Separate from KSPBridge.** KSPBridge continues to publish realtime
vessel state (telemetry + a new staging topic). KSPEVU only publishes
notifications about exported geometry. Consumers subscribe to both
topics under the same broker for a coherent view.

**Content-addressable cache.** Each glTF is named by the SHA256 hash
of its structure. Identical ships share one file — satellite
constellations with five identical Kerbal-X copies produce one .glb,
not five. Detecting "is this ship the one I exported before?" is a
single hash comparison; no structural diff needed.

**Staging state lives on KSPBridge, not here.** KSPBridge gets a new
`ksp/telemetry/staging` topic (event-driven, retained) that publishes
the current stage + full plan. KSPEVU's glTF is static per vessel;
each part carries `inverseStage` and `persistentId` attributes so the
viewer can toggle visibility based on the staging snapshot without
re-fetching geometry.

**Solid-fill + wireframe aesthetic.** The viewer renders each part as
an opaque `MeshBasicMaterial` hull + a `LineSegments(WireframeGeometry)`
overlay. No textures, no PBR — keeps the export lightweight and matches
the FDO console / SmartLabLauncher visual language.

## MQTT topics

| Topic | Publisher | Rate | Retained | Purpose |
|---|---|---|---|---|
| `ksp/vessel_model/ready` | KSPEVU | On vessel load / structural change | yes | URL + hash of the glTF just exported (or cache-hit). |
| `ksp/telemetry/staging` | KSPBridge | On stage activation / reorder | yes | Current stage + plan. |
| `ksp/telemetry/*` (existing) | KSPBridge | 2/10 Hz | no | Flight telemetry. |

## Phase plan

1. **Scaffold** — plugin shell loads, logs settings. (this phase)
2. **MQTT bridge** — port KSPBridge's MqttBridge + heartbeat pattern.
3. **Structural hashing** — walk vessel.parts, compute stable SHA256.
4. **Geometry export** — SharpGLTF writer producing `<hash>.glb` with
   per-part nodes + staging metadata.
5. **HTTP listener** — serve cache + viewer folders.
6. **Ready notification** — publish on vessel change, with dedupe.
7. **Web viewer** — HTML + Three.js, subscribes to both topics, renders.
8. **KSPBridge staging producer** — new event-driven publisher in the
   companion project, emits `ksp/telemetry/staging`.
