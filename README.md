# TattooSignArtist

**Made by Snus** — advanced tattoo importing, visual placement and moderation for Rust dedicated servers running Oxide.

Current development version: **0.6.4** (experimental).

## Features

- Native Rust tattoo application, head (512 × 512) and body (2048 × 1024).
- Direct public HTTPS PNG/JPEG imports, fit/stretch/crop, transparent backgrounds and automatic resizing.
- Mesh-derived front/back/side previews, clickable placement, experimental drag positioning, scale, rotation and opacity.
- Staged previews, selective clearing and undo/redo.
- Moderation dashboard and remote visual editor for online/sleeping players, with target locks, persistent previous-state backups and audit logs.
- Shared UV map cache, spatial projection indexing, background processing and performance profiles.

## Getting started

See [installation](INSTALLATION.md), [permissions](PERMISSIONS.md) and [commands](COMMANDS.md). Use `/tsil gui` for personal placement and `/tsil admin gui` for moderation.

The mesh-derived preview PNGs and compressed UV maps are **not included** in this repository. Use your existing locally generated data files; the visual body editor needs them. Do not redistribute game-derived assets without checking the applicable rights and terms.

## Status

Development source, not a verified production release. Compilation and live cross-player GUI testing of 0.6.4 remain outstanding. Personal imports are available to ordinary players with `tattoosignartist.use`; Rust admins retain a configurable exemption. Moderation and shared server management require the separate admin permission. Moderation bans and locks apply to this plugin only, not Rust's native editor. Model selection is manual.

See [CHANGELOG.md](CHANGELOG.md). No open-source license has been selected.
