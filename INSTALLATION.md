# Installation

1. Use a compatible Rust dedicated server with Oxide installed.
2. [Download the complete repository ZIP](https://github.com/Snus-dev/TattooSignArtist/archive/refs/heads/main.zip) and extract it.
3. Copy `TattooSignArtist.cs` to your server's `oxide/plugins/` directory.
4. Copy all 16 files from the repository's [`data/TattooSignArtist/`](data/TattooSignArtist/) directory into your server's `oxide/data/TattooSignArtist/` directory. Create the destination directory if necessary. Keep `.map.gz` files compressed and merge into any existing directory without deleting runtime data.
5. Reload with `oxide.reload TattooSignArtist`.
6. Grant permissions as described in [PERMISSIONS.md](PERMISSIONS.md).
7. Test `/tsil debug`, `/tsil gui` and `/tsil admin gui` on a staging server.

## Required editor assets

All 16 required editor files are included in the repository. No separate download is needed.

| View | Preview | UV projection map |
| --- | --- | --- |
| male front | `male-front.png` | `male-front.map.gz` |
| male back | `male-back.png` | `male-back.map.gz` |
| male side-a | `male-side-a.png` | `male-side-a.map.gz` |
| male side-b | `male-side-b.png` | `male-side-b.map.gz` |
| female front | `female-front.png` | `female-front.map.gz` |
| female back | `female-back.png` | `female-back.map.gz` |
| female side-a | `female-side-a.png` | `female-side-a.map.gz` |
| female side-b | `female-side-b.png` | `female-side-b.map.gz` |

The installed structure must be:

```text
oxide/
├── plugins/
│   └── TattooSignArtist.cs
└── data/
    └── TattooSignArtist/
        ├── male-front.png
        ├── male-front.map.gz
        └── ... (remaining seven view pairs)
```

If visual assets are unavailable, check that all files are in this exact directory, with their original filenames, and that no extra nested `data` or `TattooSignArtist` directory was created.

Existing compatible v0.5/v0.6 UV data can be retained, or refreshed using the included assets. Back up your config and moderation data before upgrading. The plugin creates moderation storage under `oxide/data/TattooSignArtist/moderation/`; keep backups, bans and logs private.

Direct image URLs must return supported image bytes over public HTTPS, not HTML. DNS preflight checks are best-effort; enforce network egress restrictions independently. Existing configuration values may override new defaults.

The maintainer reports successful live server testing of v0.8.0 Creative Studio. Test compatibility with your own deployed Rust/Oxide build before broad deployment. To enable ordinary player access, grant the use permission to the default group. Existing configs and model data remain compatible. Test native application, target isolation, undo/redo, restart persistence, permissions and RCON before production deployment.

## Upgrading to Creative Studio v0.8.0

Replace only the C# plugin if compatible model data is already installed. Existing configuration is migrated; review the new editor, source-memory, layer and backup limits. Keep draft data and moderation history private and include them in server backups. `EnableNative3D` defaults to false; Creative Studio does not need native mode.

## Experimental native 3D

Set `EnableNative3D` to `true` in the generated configuration and reload on a staging server. Use `/tsil native` or `/tsil admin native <player>`. The server assembly used for development exposes `BasePlayer.StartTattooSession(BasePlayer artist)`, `TattooArtist`, and `RequestEndTattooSession()`. Test compatibility against the deployed build. Native mode is separate from custom PNG placement; keep the existing model data for that editor.
