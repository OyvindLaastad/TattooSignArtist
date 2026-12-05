# Changelog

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
