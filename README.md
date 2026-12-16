# Cachd

**A smarter browser experience, built around intelligent prediction, resource management and offline access.**

Cachd is a Windows desktop browser designed to make everyday browsing more efficient through predictive preloading, intelligent resource management and offline capabilities.

Instead of simply loading pages when requested, Cachd analyzes browsing patterns, predicts likely navigation paths and prepares resources in advance — aiming to reduce waiting times while keeping system resource consumption under control.

<p align="center">
  <strong>Version 0.5.0</strong> · Windows · .NET 10
</p>

---

## Features

### Intelligent Prediction
- Navigation prediction based on browsing transitions.
- Predicts potentially relevant next destinations.
- Uses transition-based prediction alongside baseline approaches.
- Helps prepare frequently visited destinations in advance.

### Predictive Preloading
- Loads predicted resources before they are requested.
- Reduces waiting times during navigation.
- Configurable preloading behavior.
- Designed to balance performance and resource consumption.

### Offline Browsing
- Save web pages for offline access.
- Open previously saved pages without an internet connection.
- Local access to cached content.
- Custom `cachd://` internal browser pages.

### Resource Management
- Configurable resource profiles:
  - Low
  - Balanced
  - Performance
  - Custom
- Adjustable cache limits and retention policies.
- Resource-aware preloading.
- Designed to adapt to different hardware configurations.

### Customization
- Dark and light themes.
- Customizable browser settings.
- Dedicated home page.
- Browsing history and frequently visited destinations.

---

## Technology Stack

| Technology | Purpose |
|---|---|
| C# | Main programming language |
| .NET 10 | Application framework |
| WPF | Desktop application interface |
| CefSharp | Chromium-based browser engine |
| Chromium | Web rendering and browsing |
| Git | Version control |

---

## Architecture

Cachd is built around several independent components:

- **Predictor** — analyzes navigation transitions and predicts likely destinations.
- **CacheManager** — manages cached resources and storage limits.
- **PreloadingManager** — coordinates predictive resource loading.
- **ResourceProfile** — defines resource consumption policies.
- **ChromiumPreloadExecutor** — executes preloading operations through Chromium.

The modular architecture allows individual components to be developed, tested and improved independently.

---

## 📥 Installation

1. Open the [Releases](../../releases) page.
2. Download the latest `Cachd` installer.
3. Run the installer.
4. Launch Cachd.

> Cachd is currently developed for Windows x64.

---

## Getting Started

After launching Cachd:

1. Open a website using the address bar.
2. Browse normally — prediction and preloading operate in the background.
3. Customize resource profiles according to your hardware.
4. Save pages for offline access.
5. Explore browser settings to configure your experience.

---

## Research & Development

Cachd is also an ongoing software engineering research project focused on predictive browsing and efficient resource utilization.

The research explores:
- Navigation prediction algorithms.
- Transition-based browsing behavior analysis.
- Predictive preloading strategies.
- Cache management and resource optimization.
- The relationship between prediction accuracy and browsing performance.

The project includes experimental evaluation using synthetic navigation sessions and controlled performance tests.

---

## Project Status

**Current version: 0.5.0**

Cachd is under active development. Features, architecture and user experience may change between releases.

---

## License

Cachd is distributed under the [Apache License 2.0](LICENSE).

---

<p align="center">
  <strong>Cachd</strong><br/>
  Browse smarter. Load faster. Stay offline.
</p>
