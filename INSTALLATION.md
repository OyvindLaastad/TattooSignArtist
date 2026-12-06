# Installation

1. Use a compatible Rust dedicated server with Oxide installed.
2. Copy `TattooSignArtist.cs` to `oxide/plugins/`.
3. For visual body placement, copy your existing locally generated model previews and UV maps into `oxide/data/TattooSignArtist/`. Eight view pairs are expected: male/female, each with front, back, side-a and side-b, each as `.png` and `.map.gz`. These are deliberately excluded from Git.
4. Reload with `oxide.reload TattooSignArtist`.
5. Grant permissions as described in [PERMISSIONS.md](PERMISSIONS.md).
6. Test `/tsil debug`, `/tsil gui` and `/tsil admin gui` on a staging server.

Existing v0.5/v0.6 UV data can be retained. Back up your config and moderation data before upgrading. The plugin creates moderation storage under `oxide/data/TattooSignArtist/moderation/`; keep backups, bans and logs private.

Direct image URLs must return supported image bytes over public HTTPS, not HTML. DNS preflight checks are best-effort; enforce network egress restrictions independently. Existing configuration values may override new defaults.

The maintainer reports successful live server testing of v0.8.0 Creative Studio. Test compatibility with your own deployed Rust/Oxide build before broad deployment. To enable ordinary player access, grant the use permission to the default group. Existing configs and model data remain compatible. Test native application, target isolation, undo/redo, restart persistence, permissions and RCON before production deployment.

## Upgrading to Creative Studio v0.8.0

Replace only the C# plugin if compatible model data is already installed. Existing configuration is migrated; review the new editor, source-memory, layer and backup limits. Keep draft data and moderation history private and include them in server backups. `EnableNative3D` defaults to false; Creative Studio does not need native mode.

## Experimental native 3D

Set `EnableNative3D` to `true` in the generated configuration and reload on a staging server. Use `/tsil native` or `/tsil admin native <player>`. The server assembly used for development exposes `BasePlayer.StartTattooSession(BasePlayer artist)`, `TattooArtist`, and `RequestEndTattooSession()`. Test compatibility against the deployed build. Native mode is separate from custom PNG placement; keep the existing model data for that editor.
