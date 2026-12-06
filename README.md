# TattooSignArtist

**Made by Snus**

Advanced tattoo importing, visual placement and moderation for Rust dedicated servers running Oxide.

![Version](https://img.shields.io/badge/version-0.8.0-blue)
![Platform](https://img.shields.io/badge/platform-Rust%20%2F%20Oxide-orange)
![Language](https://img.shields.io/badge/language-C%23-blue)
![Status](https://img.shields.io/badge/status-server%20tested-brightgreen)

## Charity dedication

TattooSignArtist was created in honour of the [Isles of Dominion](https://islesofdominion.com/) × [Jingle Jam](https://www.jinglejam.co.uk/) Rust charity event in support of [Campaign Against Living Miserably (CALM)](https://www.thecalmzone.net/).

I believe in the important work CALM does to prevent suicide and provide mental health support. As a developer, creating this plugin is my way of giving back to the Rust community and contributing to a cause that matters beyond the game.

Thank you to the organisers, creators, players and everyone who supports the cause.

**— Snus**

## Overview

TattooSignArtist allows authorized players to import custom images and place them on their characters using an interactive visual body editor. Administrators can use the same editor to manage tattoos on other players, alongside a dedicated moderation dashboard.

## Creative Studio — v0.8.0

The Creative Studio build has been tested on a live Rust server by the maintainer. This release uses the original standalone mannequin editor; the experimental unified native 3D overlay is not included.

- Larger character viewport, 100–400% zoom, zoom-aware body picking and drag placement.
- Precise numeric transforms, fine/coarse steps, horizontal and vertical mirroring.
- Editable staged design layers, including preservation of placements when switching views.
- Explicit local draft saving and recovery with texture CRC validation.
- Download progress, cancellation, failed-import source preservation and queued Apply.
- Moderator player search, online/sleeping filters, destructive-action confirmations and timestamped backup history.
- Profile-independent adaptive placement sampling, retaining lossless native-resolution PNG output.

Use `/tsil gui` to open Creative Studio. Existing model data remains compatible.

## Native 3D mode (experimental)

Introduced in v0.7.0, the separate native mode provides an opt-in handoff to Rust's native tattoo editor, which renders the actual in-game character on the artist's client. Enable `EnableNative3D` in the plugin configuration and reload. Use `/tsil native` for your own character, or `/tsil admin native <player>` for a nearby target (within 2.5 metres). A **Native 3D** button is also available in both plugin editors when enabled.

The native editor and the existing custom PNG placement editor are **separate modes**. Apply the custom image in TattooSignArtist first, then open Native 3D to inspect the committed result or use Rust's native painting tools. Finish or discard the native session before reopening the custom editor. Pending custom previews and undo history are not transferred. Native 3D itself does not need the mesh-derived PNG/map files; the existing visual placement mode still needs them.

Native remote sessions require the existing moderation permission; previous textures are backed up and session activity is audited. Permission loss or plugin unload requests a native close, which may save native pending edits (not a guaranteed discard). Native launch is disabled by default pending live testing. No Rust auth-level elevation is used.

## Features

### Tattoo editor

- Mesh-derived male and female body previews with front, back and side views.
- Clickable body placement and experimental drag-and-drop positioning.
- Scale, rotation, opacity and position controls.
- Automatic staged previews, selective clearing, Undo and Redo.
- Dedicated UV texture editor and calibrated region presets.
- Public HTTPS PNG/JPEG importing, automatic resizing, fit/stretch/crop modes and transparent or custom backgrounds.
- Native Rust tattoo textures: 512 × 512 head and 2048 × 1024 body.

### Moderation

- Dedicated moderation dashboard and remote visual editor.
- Target online and sleeping players by username, unique partial username or SteamID64.
- Inspect, apply, clear and restore player tattoos.
- Persistent previous-state backups, bounded timestamped backup archives, import bans and administrative audit logs.
- Protection against conflicting plugin editor sessions and outdated previews.
- Private command replies and target notifications.
- Server console/RCON moderation commands.

### Performance

- Spatially indexed UV projection and shared LRU model caching.
- Debounced preview processing, partial CUI updates and background rendering/PNG processing.
- Configurable Performance, Balanced and Quality profiles.
- Performance diagnostics, projection benchmark and cache management.

## Installation

1. Install Oxide on a compatible Rust dedicated server.
2. [Download the complete repository ZIP](https://github.com/Snus-dev/TattooSignArtist/archive/refs/heads/main.zip) and extract it.
3. Copy `TattooSignArtist.cs` into your server's `oxide/plugins/` directory.
4. Copy the contents of the included [`data/TattooSignArtist/`](data/TattooSignArtist/) directory into your server's `oxide/data/TattooSignArtist/` directory. Keep all 16 files together; do not extract the `.map.gz` files.
5. Reload the plugin:

   ```text
   oxide.reload TattooSignArtist
   ```

6. Configure permissions and test the editors on a staging server.

**Required model data is included:** The repository contains all eight mannequin preview PNGs and eight matching compressed UV projection maps for the male and female front, back and side views. No separate model-data download is required. Existing compatible assets can be reused. Merge the included files into the server's data directory without deleting existing drafts, moderation backups or logs.

See [INSTALLATION.md](INSTALLATION.md) for further details.

## Permissions

| Permission | Description |
| --- | --- |
| `tattoosignartist.use` | Import and edit your own tattoos, including for ordinary players. |
| `tattoosignartist.admin` | Moderation dashboard, remote editing, backups/restoration, import bans, shared UV region changes and global diagnostics/cache management. |

### Server owner setup

Run the following in the server console or RCON:

```text
oxide.grant group default tattoosignartist.use
oxide.grant group admin tattoosignartist.use
oxide.grant group admin tattoosignartist.admin
```

To grant access individually:

```text
oxide.grant user <SteamID64> tattoosignartist.use
oxide.grant user <SteamID64> tattoosignartist.admin
```

To revoke or inspect permissions:

```text
oxide.revoke user <SteamID64> tattoosignartist.use
oxide.revoke user <SteamID64> tattoosignartist.admin
oxide.show user <SteamID64>
oxide.show group admin
oxide.show group default
```

Never grant `tattoosignartist.admin` to the default group.

Since v0.6.4, ordinary players no longer need Rust administrator status. By default Rust administrators retain an exemption from the personal-use permission; set `RequirePermissionForAdmins` to true to require the permission for them as well. In-game moderation always requires the explicit admin permission. Admin permission alone does not grant personal import access without the use permission or the configured Rust admin exemption.

See [PERMISSIONS.md](PERMISSIONS.md).

## Player commands

| Command | Description |
| --- | --- |
| `/tsil gui` | Open the visual tattoo editor. |
| `/tsil help` | Show available commands. |
| `/tsil head <url>` | Import a full head tattoo. |
| `/tsil body <url>` | Import a full body tattoo. |
| `/tsil both <head-url> <body-url>` | Import both textures. |
| `/tsil clear head` | Remove head tattoos. |
| `/tsil clear body` | Remove body tattoos. |
| `/tsil clear both` | Remove all personal tattoos. |
| `/tsil status` | Display personal tattoo/import status. |
| `/tsil cancel` | Cancel an active import. |
| `/tsil benchmark` | Display projection candidate counts for the selected editor placement. |
| `/tsil region list` | List calibrated UV regions. |

### Image import options

| Option | Description |
| --- | --- |
| `fit` | Preserve aspect ratio and fit within the texture. |
| `stretch` | Stretch the image to fill the texture. |
| `crop` | Fill the texture while preserving aspect ratio, cropping excess content. |
| `transparent` | Use a transparent background. |
| `#RRGGBB` | Use a custom hexadecimal background color. |

Example:

```text
/tsil body <url> fit transparent
```

## Administrator commands

| Command | Description |
| --- | --- |
| `/tsil admin help` | Show moderation commands. |
| `/tsil admin gui` | Open the moderation dashboard. |
| `/tsil admin edit <player>` | Open the remote visual tattoo editor. |
| `/tsil admin inspect <player>` | Inspect tattoo and moderation status. |
| `/tsil admin clear <player> head` | Clear head tattoos. |
| `/tsil admin clear <player> body` | Clear body tattoos. |
| `/tsil admin clear <player> both` | Clear all tattoos. |
| `/tsil admin restore <player> [backup-id]` | Restore the previous backed-up tattoo state or a named archive. |
| `/tsil admin backups <player>` | List available backup archives. |
| `/tsil admin ban <player>` | Prevent personal importing through this plugin. |
| `/tsil admin unban <player>` | Remove the import ban. |
| `/tsil admin cancel <player>` | Cancel pending imports and close target editing sessions. |
| `/tsil admin set <player> head <url>` | Apply a complete head texture. |
| `/tsil admin set <player> body <url>` | Apply a complete body texture. |
| `/tsil admin set <player> both <head-url> <body-url>` | Apply both textures. |

For precise placement, select a player in the moderation dashboard and press **Visual Editor**, or use `/tsil admin edit <player>`. The editor operates on the selected player rather than the administrator's character.

Ban/unban also accept offline SteamID64 targets. Other tattoo modifications require an available living player entity. The set commands support the existing resize and background options.

## Server management

These shared-management commands require admin permission as well as personal access:

```text
/tsil perf
/tsil cache
/tsil cache clear
/tsil debug
/tsil region set <name> <head|body> <front|back> <x> <y> <width> <height>
/tsil region remove <name>
```

## Server console / RCON

```text
tattoosignartist.admin help
tattoosignartist.admin inspect <player>
tattoosignartist.admin clear <player> head
tattoosignartist.admin clear <player> body
tattoosignartist.admin clear <player> both
tattoosignartist.admin restore <player> [backup-id]
tattoosignartist.admin backups <player>
tattoosignartist.admin ban <player>
tattoosignartist.admin unban <player>
tattoosignartist.admin cancel <player>
tattoosignartist.admin set <player> head <url>
tattoosignartist.admin set <player> body <url>
tattoosignartist.admin set <player> both <head-url> <body-url>
```

GUI commands require an in-game player. See [COMMANDS.md](COMMANDS.md) for full syntax.

### Plugin management

```text
oxide.load TattooSignArtist
oxide.unload TattooSignArtist
oxide.reload TattooSignArtist
```

## Configuration and data

```text
oxide/
├── plugins/
│   └── TattooSignArtist.cs
├── config/
│   └── TattooSignArtist.json
└── data/
    └── TattooSignArtist/
        ├── <model-view>.png
        ├── <model-view>.map.gz
        └── moderation/
            ├── bans.txt
            ├── audit.log
            └── <SteamID64>.backup
```

| Configuration option | Description |
| --- | --- |
| `RequirePermissionForAdmins` | If true, Rust administrators also require the use permission for personal editing. Default: false. |
| `PerformanceProfile` | performance, balanced (default), or quality. |
| `MaxDownloadBytes` | Maximum image download size. |
| `MaxImageDimension` | Maximum accepted input image dimension. |
| `MaxConcurrentImports` | Limits concurrent imports. |
| `CooldownSeconds` | Personal import cooldown. |
| `EnableDragPlacement` | Enable experimental drag placement. |
| `MaxOpenEditors` | Maximum simultaneous editors (default 8). |
| `EditorIdleMinutes` | Editor inactivity timeout (default 20). |
| `MaxDraftLayers` | Kept layer limit (default 4). |
| `MaxEditorSourceMiB` | Source memory budget per editor (default 24 MiB). |
| `MaxModerationBackups` | Archived backups per player (default 5). |
| `ConfirmModerationActions` | Confirm destructive dashboard actions (default true). |
| `EnableNative3D` | Separate experimental native editor (default false). |

### Performance profiles

| Profile | Preview debounce | Render workers | Model cache budget | Undo history limit |
| --- | ---: | ---: | ---: | ---: |
| Performance | 500 ms | 1 | 32 MiB | 3 |
| Balanced | 250 ms | 2 | 64 MiB | 5 |
| Quality | 150 ms | 2 | 128 MiB | 10 |

Individual configuration overrides may change these defaults. Adaptive placement sampling is independent of the performance profile, with up to 16 samples per projected pixel. The preview and final export share staged pixels; native output dimensions remain unchanged.

## Moderation and security

- Administrative changes save the previous tattoo textures to persistent storage.
- Administrative actions are recorded in an audit log.
- Plugin replies are private; affected players may receive moderation notifications. Server logs or other plugins may still record commands, and applied tattoos are visible to other players.
- Permission checks, target locks and CRC checks protect against conflicting or stale operations.
- Public HTTPS downloads are subject to configured limits and best-effort address checks. Enforce independent server network egress restrictions.
- Keep moderation backups, drafts (which contain source image data), audit logs, player information and server runtime configuration private.

## Current limitations

- v0.8.0 has maintainer-reported live server testing. This is not independent certification or a load benchmark. The separate native 3D mode remains experimental and disabled by default. Arbitrary custom PNG previews inside that native editor are not implemented.
- The visual editor requires the 16 included model previews and UV maps to be installed in the server's data directory. Model selection is manual.
- Drag-and-drop support remains experimental.
- Layers remain individually editable before Apply, and head/body designs are handled separately. After Apply the native texture is flattened.
- Original 320 × 512 projection maps are retained; zoom improves placement rather than increasing actual map detail.
- Drafts are saved explicitly, not automatically, and are refused when base CRCs have changed.
- Import bans and temporary editor locks affect TattooSignArtist only, not the native Rust tattoo editor or other plugins.
- No open-source license has been selected.

## Documentation

- [Installation](INSTALLATION.md)
- [Permissions](PERMISSIONS.md)
- [Commands](COMMANDS.md)
- [Changelog](CHANGELOG.md)

---

**Made by Snus** · Rust / Oxide · C#
