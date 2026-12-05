# Permissions

| Permission | Purpose |
| --- | --- |
| `tattoosignartist.use` | Personal import permission when RequirePermissionForAdmins is enabled |
| `tattoosignartist.admin` | Explicit moderation access, including remote visual editing |

**Important:** In 0.6.3, the personal import gate still requires `BasePlayer.IsAdmin`. Granting use to a non-admin does not bypass that check. By default Rust admins do not need use; set `RequirePermissionForAdmins` to true to require it. In-game moderation requires the separate admin permission, including for Rust admins. Server console/RCON can use moderation commands.

```text
oxide.grant user <SteamID64> tattoosignartist.use
oxide.grant user <SteamID64> tattoosignartist.admin
oxide.grant group admin tattoosignartist.use
oxide.grant group admin tattoosignartist.admin
oxide.revoke user <SteamID64> tattoosignartist.admin
oxide.show user <SteamID64>
```

Never grant the admin permission to the default group. Import bans and remote locks apply only to TattooSignArtist.
