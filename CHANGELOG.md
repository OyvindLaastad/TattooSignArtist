# Changelog

## 0.8.0 — Creative Studio (server-tested)
- Redesigned standalone mannequin editor with a larger viewport, zoom-aware placement, numeric transforms, fine/coarse controls and mirroring.
- Editable uncommitted layers, view switching with preserved placement, explicit persistent drafts and CRC-checked recovery.
- Adaptive alpha-aware placement sampling independent of performance profile; lossless native-size textures retained.
- Download progress and cancellation, previous source preservation on failed replacement, queued Apply and unsaved-design warnings.
- Moderation search and filters, confirmation prompts, bounded timestamped backups and archive restore.
- Configurable editor limits, idle timeout, layer/source budgets and backup retention.
- Original UV assets remain compatible; no unified native overlay. Separate v0.7.0 native mode remains optional and experimental.
- Maintainer reports successful live server testing. Exact tested C# source published without modification; independent benchmarking remains outstanding.

## 0.7.0 — Experimental Native 3D Session Mode
- Opt-in native Rust character editor launch from commands and both plugin GUIs.
- Personal and nearby remote session support using the native target/artist API.
- Existing permission gates, plugin-session conflict checks, remote pre-edit backups and audit records.
- Session tracking and native close requests on permission loss or unload.
- Existing visual custom PNG editor retained; live arbitrary custom PNG previews inside native 3D are not implemented.
- Native API inspected in supplied assembly; compilation and live compatibility testing pending.

## 0.6.4 — Permission Fix
- Allow non-admin players with `tattoosignartist.use` to import and edit their own tattoos.
- Retain configurable Rust admin exemption, moderation permission checks, import bans and target locks.
- Restrict global diagnostics, shared UV region changes and cache management to moderators.
- Update user-facing permission messages.
- Static permission-logic checks completed; live compilation and server testing pending.

## 0.6.3 — Remote Visual Editor
- Reuse visual/UV editor for selected moderation target.
- Target-specific previews, apply, undo/redo and editing locks.
- Backups and audit logging for remote edits.

## 0.6.2 — Moderation
- Separate permission, dashboard, inspect/clear/set/restore/ban/unban/cancel.
- Persistent previous-state backup and audit log.
- Server console/RCON command route.

## 0.6.1
- Made by Snus branding in placement editor.

## 0.6.0 — Optimized Visual Engine
- Indexed projection, shared model cache, staged preview processing and partial CUI updates.
- Performance profiles, diagnostics, experimental drag and undo/redo.

## 0.5.0
- Mesh-derived visual body editor with eight views.

## 0.4.0
- CUI texture editor and configurable UV regions.

## 0.3.x
- Native Rust API, public HTTPS imports, automatic PNG/JPEG conversion and resizing.

Historical entries summarize development changes, not certification of live server compatibility.
