# Changelog

All notable user-visible changes to NasAmp are documented in this file. The
format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and
versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Automated checks, multi-platform release packaging, checksums, and GitHub
  Releases for tagged versions.

## [0.2.0] - 2026-12-30

### Added

- Cross-platform local playback through Windows Media Foundation on Windows and
  `ffplay` on Linux and macOS.
- A refreshed console layout with persistent target, queue, playback, page, and
  help information.
- Publish metadata for Windows, Linux, and macOS on x64 and ARM64.

### Changed

- Playback destinations, discovery, queue management, and console behavior now
  share the same target-agnostic application flow across supported platforms.
- Documentation is framed around standard UPnP/DLNA MediaServers rather than a
  particular server implementation.

### Existing capabilities

- UPnP/DLNA server discovery and ContentDirectory browsing.
- Local playback and Chromecast playback with an application-managed queue.
- Search, auto-resume, persistent settings, and configurable keyboard
  shortcuts.
- Separate mDNS Chromecast discovery and best-effort UPnP/DLNA renderer
  discovery.
