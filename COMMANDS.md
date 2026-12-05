# Commands

## Personal import

```text
/tsil gui
/tsil help
/tsil head <url> [fit|stretch|crop] [transparent|#RRGGBB]
/tsil body <url> [fit|stretch|crop] [transparent|#RRGGBB]
/tsil both <head-url> <body-url> [mode] [background]
/tsil clear head
/tsil clear body
/tsil clear both
/tsil status
/tsil cancel
/tsil debug
/tsil perf
/tsil benchmark
/tsil cache
/tsil cache clear
/tsil region list
/tsil region set <name> <head|body> <front|back> <x> <y> <width> <height>
/tsil region remove <name>
```

Personal access requires the use permission or the configured Rust admin exemption (see permissions). `debug`, `perf`, `cache`, `cache clear` and `region set/remove` additionally require the admin permission; personal `benchmark` and `region list` remain available to authorized users. F1 alternative: `tattoosignartist.import <arguments>`.

## Native 3D (experimental, opt-in)

- `/tsil native` — open your actual character in Rust's native editor.
- `/tsil native status` — display native mode/session status.
- `/tsil admin native <player>` — open a nearby player's native editor (moderator permission, in-game only).

Enable `EnableNative3D` in the configuration first. Stand within 2.5 m for remote launch. Finish or discard the session in Rust before using custom PNG placement again. Native pending edits are not controlled by the plugin's undo/redo or cancel command.

## Moderation

```text
/tsil admin help
/tsil admin gui
/tsil admin edit <player>
/tsil admin inspect <player>
/tsil admin clear <player> <head|body|both>
/tsil admin restore <player>
/tsil admin ban <player|SteamID64>
/tsil admin unban <player|SteamID64>
/tsil admin cancel <player>
/tsil admin set <player> head <url> [mode] [background]
/tsil admin set <player> body <url> [mode] [background]
/tsil admin set <player> both <head-url> <body-url> [mode] [background]
```

Targets can be online or sleeping player entities, selected by SteamID64 or unique name match. Ban/unban also accept offline SteamID64. For server console/RCON, replace `/tsil admin` with `tattoosignartist.admin`; GUI/edit require an in-game moderator. Restore uses the previous backed-up state. Player chat replies are targeted, not global broadcasts.
