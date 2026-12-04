# MQTTProbe

**The MQTT diagnostic tool built for IIoT.**

Connect to any broker, browse/filter live topics, inspect payloads, chart payload fields. Native Sparkplug B dashboard and MQTT/SpB node emulation.

[![CI](https://github.com/bluegrassiot/mqttprobe/actions/workflows/ci.yml/badge.svg)](https://github.com/bluegrassiot/mqttprobe/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache%202.0-blue)](LICENSE)
[![Release](https://img.shields.io/github/v/release/bluegrassiot/mqttprobe?cacheSeconds=86400)](https://github.com/bluegrassiot/mqttprobe/releases/latest)
[![Docker Pulls](https://img.shields.io/docker/pulls/bluegrassiot/mqttprobe?cacheSeconds=86400)](https://hub.docker.com/r/bluegrassiot/mqttprobe)

![MQTTProbe demo: connecting to a broker, browsing topics, and decoding Sparkplug B messages](docs/images/demo.gif)

## Highlights

![MQTTProbe interface](docs/images/screenshot-browser.png)

- Live topic tree
- Payload browser
- Native Decodable Payloads:
  - JSON
  - XML
  - Plain text (UTF-8)
  - MessagePack
  - CBOR
  - Sparkplug B
  - Protobuf, when schemas and topic mappings are installed via plugins
  - Hex-encoded text
  - Base64-encoded text
  - Binary, displayed as a hex dump
- Extensible with plugins (payload formats, protobuf schemas)
- Sparkplug B dashboard (with rebirth/reboot commands and metric writes over NCMD/DCMD)
- Sparkplug B EoN node and MQTT emulators (emulated devices apply metric writes received over DCMD)
- Live charts from payload fields/SpB metrics
- Topic exclusions to ignore noisy topics
- Multiple saved connections, TLS/MQTTS, WebSocket
- OIDC sign-in on the web host (Keycloak, Authentik, or any OIDC provider)
- Runs local: Desktop (Windows, macOS, Linux), Android (sideload), Docker, Web, iOS (App Store)
- Updates directly available in the Desktop apps

## Get MQTTProbe

[![Download on the App Store](https://developer.apple.com/assets/elements/badges/download-on-the-app-store.svg)](https://apps.apple.com/gb/app/mqttprobe-mqtt-client/id6822484688)

| Platform | Artifact | Notes |
|----------|----------|-------|
| Windows | [MQTTProbe-win-Setup.exe](https://github.com/bluegrassiot/mqttprobe/releases/latest/download/MQTTProbe-win-Setup.exe) | Per-user, auto-update. SmartScreen: More info, Run anyway |
| macOS | [MQTTProbe-osx-Setup.pkg](https://github.com/bluegrassiot/mqttprobe/releases/latest/download/MQTTProbe-osx-Setup.pkg) | Signed and notarized, auto-update, installs to Applications |
| Linux | [MQTTProbe.AppImage](https://github.com/bluegrassiot/mqttprobe/releases/latest/download/MQTTProbe.AppImage) | `chmod +x` and run. WebKit and GTK are bundled; needs `libfuse2` on Ubuntu 22.04+ |
| Android | [APK on latest release](https://github.com/bluegrassiot/mqttprobe/releases/latest) | `mqttprobe-android-*.apk`; sideload, allow unknown apps if prompted |
| Docker | [bluegrassiot/mqttprobe](https://hub.docker.com/r/bluegrassiot/mqttprobe) | See Docker section |
| iOS | [App Store](https://apps.apple.com/gb/app/mqttprobe-mqtt-client/id6822484688) | iPhone, iOS 15 or later |

See all builds on the [latest release page](https://github.com/bluegrassiot/mqttprobe/releases/latest).

## Docker

```bash
docker run -d --name mqttprobe -p 8080:8080 -v mqttprobe-config:/app/config --restart unless-stopped bluegrassiot/mqttprobe:latest
```

No repository checkout is needed. Open http://localhost:8080 and create your admin password on first launch.

Your configuration persists in the `mqttprobe-config` volume across restarts. For LAN access, TLS, reverse proxy, and plugin storage, see the [Docker Deployment wiki](https://github.com/bluegrassiot/mqttprobe/wiki/05-Docker-Deployment).

## After install

Create your admin password, add a broker connection, then subscribe to topics and start probing.

See [Getting Started](https://github.com/bluegrassiot/mqttprobe/wiki/01-Getting-Started) and [Connection Setup](https://github.com/bluegrassiot/mqttprobe/wiki/02-Connection-Setup).

## Wiki

- [Home](https://github.com/bluegrassiot/mqttprobe/wiki)

Website: https://mqttprobe.com

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for guidelines on getting started, code style, and the CI pipeline.

## License

Apache License 2.0. See [LICENSE](LICENSE).

Third-party components and their licenses are documented in [NOTICES](NOTICES).
