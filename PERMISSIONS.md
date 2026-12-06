# Permissions

| Permission | Purpose |
| --- | --- |
| `tattoosignartist.use` | Personal tattoo importing and visual editor for ordinary players and administrators |
| `tattoosignartist.admin` | Moderation, remote editing, shared UV region changes, global performance diagnostics and cache management |

Since 0.6.4, personal imports no longer require Rust admin status. Import bans and remote editing locks still apply. The user must be connected; tattoo modification additionally requires a ready player entity.

## Rust administrator exemption

- `RequirePermissionForAdmins: false` (default): Rust admins may use the personal editor without the use permission.
- `RequirePermissionForAdmins: true`: Rust admins must also have the use permission.
- Moderation always requires the separate admin permission in-game, regardless of Rust auth level. Server console/RCON can use moderation commands.
- The admin permission alone does not grant personal use when neither the use permission nor the Rust admin exemption applies.

## Grant access

```text
oxide.grant group default tattoosignartist.use
oxide.grant group admin tattoosignartist.use
oxide.grant group admin tattoosignartist.admin
oxide.grant user <SteamID64> tattoosignartist.use
oxide.grant user <SteamID64> tattoosignartist.admin
oxide.revoke user <SteamID64> tattoosignartist.admin
oxide.show user <SteamID64>
```

Never grant the admin permission to the default group. Players with personal access may list UV presets and benchmark their own editor, but cannot change shared presets, clear server caches or access global diagnostics without admin permission. Import bans and remote locks affect TattooSignArtist only.

## Creative Studio (0.8.0)

The personal-use and separate moderation permission gates are unchanged. Draft and layer controls belong to the personal editor; remote editing, archived backups and restore require the existing moderation permission. Confirmation in the moderation GUI is enabled by default and does not replace permission checks.

## Native 3D (introduced in 0.7.0)

When explicitly enabled in configuration, personal native launch uses the existing personal-use gate (including bans), and remote launch uses the explicit moderation permission. No Rust admin auth elevation is performed. Existing plugin imports are locked during managed native sessions. Rust's own independently opened tattoo sessions are not governed by the plugin. Revocation requests a native session close, which may commit pending native changes; it is not guaranteed to discard them.
