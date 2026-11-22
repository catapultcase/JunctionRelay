# JunctionRelay

**Design once. Deploy everywhere.**

JunctionRelay is a self-hosted hub for connected hardware and the machines around it. Design
on-screen displays in the browser with the FrameEngine and stream them to ESP32 screens, desktops
and dashboards. Pull data in from sensors, servers and cloud services. And keep a structured record
of your homelab and your local LLM fleet, readable and writable by AI agents over MCP.

🔴 [YouTube @catapultcase](https://www.youtube.com/@catapultcase)
📚 [Documentation](https://junctionrelay-docs.onrender.com)
🌐 [junctionrelay.com](https://junctionrelay.com)

![Dashboard Demo](./assets/ui/Dashboard.gif)
![FrameEngine](./assets/ui/FrameEngine.jpg)
![Examples](./assets/examples/sizzle.gif)

---

## What's inside

The web UI is a set of apps that share one server and one database:

| App | What it does |
|---|---|
| 🛰️ **Server** | The FrameEngine designer, devices, junctions (data routes), collectors, payloads, the EventEngine, streams and settings |
| 🏠 **Homelab** | Inventory of machines and parts, racks and rooms, the network topology and VLANs, backups, and price history |
| 🧠 **Models** | Your local LLM fleet: the model catalog and storage, serving (load and swap models, and keep your apps pointed at them), benchmarks and reports |
| 📖 **Documentation** | Browse your own MkDocs sites from inside the app |
| ☁️ **Cloud** | Optional JunctionRelay Cloud: device registration, backups, sync and the cloud MCP |

---

## FrameEngine – multi-platform OSD designer

* **Visual layout editor** – drag-and-drop builder for on-screen displays at any resolution
* **Real-time preview** – designs update live as sensor data flows in
* **Component library** – gauges, charts, text, media, effects, and sensor displays
* **Rive integration** – interactive, stateful [Rive](https://rive.app/) graphics bound to live data
* **Shaders** – GPU shader effects as layers and backgrounds
* **Data binding** – connect any sensor to any element with a simple mapping
* **EventEngine** – rule-based logic that transforms sensor values in real time
* **Render modes** – send devices a compact *payload* to draw themselves, *composite* frames assembled on the device, or fully *pre-rendered (blit)* frames for screens that only show pixels
* **FrameXchange / DeviceXchange** – share and download layouts and complete device projects
* **Virtual devices** – show your designs in a browser, on hardware, or in the desktop Virtual Device app

---

## Devices and data

### Streaming

Junctions route data from collectors to devices, over **WebSocket, HTTP, MQTT or serial (COM)**,
at a rate you set per junction.

### Device management

* Network discovery of local devices
* Over-the-air firmware updates
* Health monitoring with heartbeats
* Cloud registration for devices that need no network setup
* Push notifications through the Android app

### Collectors

Built in:

| | | |
|---|---|---|
| Cloudflare | GitHub | Host device (CPU, memory, disks, network) |
| HWiNFO | iCal calendars | LibreHardwareMonitor |
| MQTT brokers | NeoPixel color | Rate tester |
| Render.com | Sonarr calendar | SSH Linux hosts |
| Stripe | Unraid (GraphQL) | Uptime Kuma |

Shipped as plugins: Home Assistant, Generic JSON API, Internet Time, System Time, OpenWeather,
Windows host metrics and Claude usage.

**Plugins** extend the server without rebuilding it: collector plugins (a separate process over
JSON-RPC), FrameEngine element plugins, payload plugins and shader plugins, installed from a zip.
Want an integration? [Ask in Discussions](https://github.com/catapultcase/JunctionRelay/discussions).

### Grafana

`/api/grafana` exposes junction states, sensor time series and system metrics for Grafana.

---

## Homelab

A structured record of your hardware, replacing spreadsheets and notes that drift:

* **Machines and parts** – every machine and the components inside it, with specs per component type (types and their fields are editable)
* **Shelf and movements** – spare parts, what moved where and when, retired and sold parts
* **Prices** – launch price, invoice price and what you paid, plus a dated market-value history
* **Paperwork** – invoices and documents attached to each part
* **Spaces and rooms** – racks (with a U-by-U elevation), desks and shelves, nested inside rooms
* **Network** – a topology map built from your inventory: a switch or NIC brings its ports with it; links are drawn port to port. Plans are tabs beside the deployed map: edit a copy, then deploy it (the page it replaces is archived read-only, and deploying that is the undo). The layout runs on the server, so Checks and Tidy work from the page or over MCP without a browser
* **VLANs** – per-port membership (untagged or tagged), each VLAN traced from its gateway and drawn as a colored halo along the cables that carry it, a path tool that lays a VLAN from the gateway to its end devices, and gaps listed in the network checks
* **Backups** – your backup strategy read as 3-2-1: every data set, every copy, which box holds it, what is offsite (including cloud storage), and the jobs that make the copies

## Models

For anyone running local LLMs across several machines:

* **Catalog** – the models you hold, with published reference scores. An entry comes from its folder on disk and goes when its weights go
* **Storage** – your model folders and where they live. A refresh reads each folder's quants from its files (GGUF tiers, safetensors quantization config, MTP heads, measured sizes), fills blank details from Hugging Face, and flags a source taken down upstream
* **Benchmarks** – a matrix of measured speed (prefill, tokens/s, time to first token) and suite scores per exact setup and machine, including setups that would not load and why. Speed bands are settings, and machines can be folded into groups
* **Reports** – speed over time, and how mixture-of-experts models behave as layers move to system RAM

Benchmarks follow a public, versioned contract
([`docs/BENCHMARK-CONTRACT.md`](JunctionRelay_Server/docs/BENCHMARK-CONTRACT.md)), so any test
harness can post results.

### Serving

**Models → Serving** is the control for the machines that serve your models, and the place your apps
learn what to ask for:

* **Profiles** – which model servers run together, and which alias reaches which server. Exactly one is active; activating another shows the plan first, then stops, switches and loads as one job
* **Model servers** – anything that serves one endpoint: one machine, or a head with any number of workers. Each has its own alias, a driver and the presets it can load, each badged served, staged (weights already on the box) or archive. **LOAD** swaps the server to a preset, **Stage** copies the weights only, **Restart** reloads the preset it runs, and **Rollback** returns to the last good one
* **Presets** – the model setups a server can load: a checkpoint, a quant and a loader
* **Integrations** – the apps bound to an alias (OpenCode, Open WebUI, OpenClaw or your own), each showing whether it has applied the current contract; each re-reads it on its own timer, and one with a webhook is poked when it changes

Every alias has a **serving contract**, `GET /api/serving/<alias>`: the base URL, the model id to send,
the context window, output cap, slots and vision. An app reads it, applies it, and reports back what it
applied, so a model swap never means editing every app by hand.
[`docs/SERVING-TRUE-UP.md`](JunctionRelay_Server/docs/SERVING-TRUE-UP.md) describes the contract, and
[`Serving Examples/`](Serving%20Examples/) holds a reference box-side swap script and a true-up example.

Two ready-made integrations live in [`Integrations/`](Integrations/). JunctionRelay does not install
them: it publishes the contract, and each one, installed by you from this repository, reads it and
reports back.

* [**OpenCode plugin**](Integrations/opencode/README.md) – supplies OpenCode's providers, model ids and windows from the contract, with nothing written to `opencode.json`
* [**Open WebUI Function**](Integrations/open-webui/README.md) – lists one model per alias and effort tier, and forwards each chat to the model server the contract names

## MCP for AI agents

JunctionRelay is an [MCP](https://modelcontextprotocol.io) server. Point Claude, or any MCP client,
at `http://<your-server>:7180/mcp` with the key from **Settings → Local MCP**, and the agent can read
and update the Homelab and Models data: file a purchase from an invoice, move a part, record a
benchmark, rearrange a rack, wire the network map and its VLANs, load a model. The web UI and the
agent use the same rules, so neither can write something the other would refuse. The server
describes itself to the agent (`lab_guide`), so it knows the order to fill the pages in.

The key is stored encrypted, optionally behind a password only you know (the server then cannot use
it after a restart until you unlock it). A wrong or missing key gets a 404, as if the endpoint did
not exist.

The **Integration key**, also under **Settings → Local MCP**, is a read-only key for integrations
(OpenCode, Open WebUI, ClankerShift Clankers and your own scripts): it can read what each model server
is serving and report what was applied (`/api/serving/*`), and nothing else. It is refused on `/mcp`,
so an app on another machine holds nothing that can load or swap a model. Give integrations this key,
not the Local MCP key. Saving a new one rotates it; **Revoke** stops it.

* **Local MCP** – free, live, and the source of truth
* **Cloud MCP** – read-only access to your synced mirror from anywhere (JunctionRelay Cloud Pro)

---

## JunctionRelay Cloud (optional)

* **Cloud devices** – register ESP32 devices with a token and approve them; they appear in your server with no network setup
* **Cloud backups** – scheduled backups of your server
* **Cloud sync** – a push-only mirror of your Homelab and Models data for the cloud dashboard and cloud MCP. Nothing comes back down, and private fields (addresses, notes) never leave your server
* **Sign-in** – use your cloud account, or keep the server local-only with its own login

---

## Quick start (Docker)

```bash
docker run -d --name junctionrelay \
  -p 7180:7180 \
  -v /path/to/appdata:/app/data \
  catapultcase/junctionrelay:latest
```

Open `http://<host>:7180`. All data lives in `/app/data`. Images are published for x64 and arm64,
so a Raspberry Pi works too. Unraid users can install it from Community Applications.

Credentialed cross-origin requests (a page on another origin calling the API with your cookies or
token) are only honored for origins on an exact allow-list: the server's own loopback origins and
`http://localhost:3000` are trusted out of the box, and anything else - a separate SPA host, a
reverse-proxy name, a HTTPS front end - is listed explicitly in `Cors:AllowedOrigins`
(env `Cors__AllowedOrigins`, `;` or `,` separated). Scheme, host and port must all match, with no
wildcards, and a request from an unlisted origin gets no `Access-Control-Allow-Origin` header at all.

---

## Android app

* Connects to your local server and to the cloud
* Push notifications for devices you sync to the cloud

<p float="left">
  <img src="./assets/mobile/Mobile1.png" alt="Mobile app" width="200" />
  <img src="./assets/mobile/Mobile2.png" alt="Mobile app" width="200" />
  <img src="./assets/mobile/Mobile4.png" alt="Mobile app" width="200" />
</p>

---

![Examples](./assets/examples/examples.gif)

### Example builds

| Adafruit Feather ESP32 S3 | CrowPanel 5" | Rack display |
|:---:|:---:|:---:|
| [![Feather](./assets/examples/feather.gif)](https://junctionrelay-docs.onrender.com/examples/feather/) | ![CrowPanel 5"](./assets/examples/crowpanel5-charts.jpg) | ![Rack](./assets/examples/rack.jpg) |

### Screenshots

| Dashboard | Cloud Dashboard | Devices |
|:---:|:---:|:---:|
| ![Dashboard](./assets/ui/Dashboard.png) | ![CloudDashboard](./assets/ui/CloudDashboard.png) | ![Devices](./assets/ui/Devices.png) |

| Device Stats | Payloads | Settings |
|:---:|:---:|:---:|
| ![Stats](./assets/ui/Stats.png) | ![Payloads](./assets/ui/Payloads.png) | ![Settings](./assets/ui/Settings.png) |

| Configure Device 1 | Configure Device 2 | Stream Monitor |
|:---:|:---:|:---:|
| ![ConfigureDevice1](./assets/ui/ConfigureDevice1.png) | ![ConfigureDevice2](./assets/ui/ConfigureDevice2.png) | ![StreamMonitor](./assets/ui/StreamMonitor.png) |

---

## Repository layout

| Path | Contents |
|---|---|
| `JunctionRelay_Server/` | The .NET 8 server (`Controllers/`, `Services/`, `Models/`, `Collectors/`) and the React web UI (`junctionrelaywebui/`) |
| `JunctionRelay_Server/docs/` | Public contracts: the [benchmark contract](JunctionRelay_Server/docs/BENCHMARK-CONTRACT.md) and the [serving true-up](JunctionRelay_Server/docs/SERVING-TRUE-UP.md) |
| `Integrations/` | Ready-made serving integrations: the OpenCode plugin and the Open WebUI Function |
| `Serving Examples/` | Reference box-side swap script, preset table and true-up example |
| `tests/` | Regression checks for the server (auth, uploads, CORS, serving) |
| `JunctionRelay_ESP32_*` | Firmware for the supported ESP32 boards (Arduino) |
| `Device Examples/` | Example device builds |
| `assets/` | Images used in this README |

---

## License and source code

JunctionRelay is open core.

### Open source (GPL-3.0)

Under the [GNU General Public License v3.0](LICENSE.txt):

* The .NET 8 server
* The React web UI
* The collectors, Homelab, Models and MCP modules
* The serving integrations and examples
* The device firmware

Third-party licenses are listed in [`LICENSES-THIRD-PARTY.txt`](LICENSES-THIRD-PARTY.txt) and
[`JunctionRelay_Server/THIRD-PARTY-LICENSES.txt`](JunctionRelay_Server/THIRD-PARTY-LICENSES.txt).

### FrameEngine (proprietary)

The **FrameEngine** library is proprietary. It is **not in this repository**: it ships compiled
(minified and obfuscated) inside the JunctionRelay Docker image, and may be used only as part of
JunctionRelay Server. Building the web UI from source needs the FrameEngine package
(`@junctionrelay/frameengine`), which is not published here.

**You can:**
- ✅ Use JunctionRelay Server freely, for personal or commercial purposes
- ✅ Modify and redistribute the open-source parts under the GPL-3.0
- ✅ Build your own collectors, plugins and integrations

**You cannot:**
- ❌ Decompile, reverse engineer or extract the FrameEngine
- ❌ Use the FrameEngine outside JunctionRelay Server, or redistribute it separately

---

## Contributing

Contributions to the open-source parts are welcome: bug fixes, features, collectors, device
support and documentation. Contributions are accepted under the GPL-3.0.

* Bugs: [open an issue](https://github.com/catapultcase/JunctionRelay/issues)
* Ideas and feature requests, including FrameEngine ones: [start a discussion](https://github.com/catapultcase/JunctionRelay/discussions)
