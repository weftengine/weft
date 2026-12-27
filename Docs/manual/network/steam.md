# Steam

The global `steam` service exposes Steam user info, overlay, achievements, stats, leaderboards, rich presence, timeline markers, Steam Cloud saves (`cloud://`), and Steam Workshop mods (`workshop://`). Available to the **base game only** (blocked in mods).

When Steam is not running, under `--headless`, or without an App ID, `steam.is_active` is `false` (`steam.status` explains why) and all calls act as safe no-ops so games run identically outside Steam.

```lua
if steam.is_active then
	print(steam.user_name, steam.language)
end

steam:unlock_achievement("ACH_WIN_ONE_GAME")
steam:set_stat_int("NumGames", steam:stat_int("NumGames") + 1)
steam:store_stats() -- flushes in-memory stats to Steam

steam:set_rich_presence("status", "Delivering hay")
steam:add_timeline_event("Crash", "Hit a tree", "steam_death")
steam.overlay_activated:connect(function(open: boolean) paused = open end)
```

## Async calls and signals

Steam callbacks dispatch on the main thread at the start of every frame before scripts run. Async calls return immediately and deliver results via signals on a later frame. All 64-bit Steam IDs (users, Workshop items) are **decimal strings** in Luau.

![Three frames side by side: in each steam:update runs first; in frame 1 a script calls find_leaderboard, which returns at once; in frame 3 steam:update raises leaderboard_found before the scripts run](../../assets/diagrams/steam-frame.svg){ width="760" }
*Async calls return immediately; results arrive as signals at the start of a later frame.*

| Signal | Arguments | Trigger |
| --- | --- | --- |
| `overlay_activated` | `(open)` | Steam overlay opened/closed (pause gameplay when `true`). |
| `shutdown_requested` | `()` | Steam requested game exit. |
| `stats_received` / `stats_stored` | `(ok)` | Initial stats loaded / `store_stats()` completed. |
| `achievement_stored` | `(name, current, max)` | Achievement unlocked or progress updated. |
| `leaderboard_found` | `(name, found)` | `find_leaderboard` finished. |
| `score_uploaded` | `(name, ok, rank)` | `upload_score` finished. |
| `scores_downloaded` | `(name, users, ranks, scores)` | `download_scores` finished. |
| `text_input_dismissed` | `(submitted, text)` | Steam Deck on-screen keyboard closed. |
| `workshop_item_installed` / `downloaded` / `subscribed` / `unsubscribed` | `(id)` / `(id, ok)` | Workshop subscription or download events. |

## API summary

| Category | Members |
| --- | --- |
| **User & app** | `is_active`, `status`, `user_id`, `user_name`, `app_id`, `build_id`, `language`, `ui_language`, `country`, `is_subscribed`, `is_steam_deck`, `is_big_picture`, `owns_dlc(app_id)`, `is_dlc_installed(app_id)` |
| **Overlay & Deck** | `is_overlay_enabled`, `activate_overlay("friends" \| "community" \| "players" \| "settings" \| "stats" \| "achievements" \| "")`, `open_web_page(url)`, `open_store(app_id)`, `show_text_input(description)` |
| **Achievements & stats** | `achievement(name)`, `unlock_achievement(name)`, `clear_achievement(name)`, `achievement_progress(name, cur, max)`, `achievement_names()`, `stat_int(name)`, `stat_float(name)`, `set_stat_int(name, v)`, `set_stat_float(name, v)`, `store_stats()`, `reset_all_stats(include_achievements)` *(names must exist in Steamworks)* |
| **Leaderboards** | `find_leaderboard(name)`, `upload_score(name, score, keep_best)`, `download_scores(name, from, to, "global" \| "around_user" \| "friends")` *(auto-resolves leaderboard if not yet looked up)* |
| **Rich presence** | `set_rich_presence(key, value)` (`"status"` shows in friends list), `clear_rich_presence()` |
| **Screenshots & timeline** | `trigger_screenshot()`, `add_screenshot(path, w, h)`, `add_timeline_event(title, desc, icon, priority, offset_sec, featured)`, `set_timeline_state(text)`, `set_timeline_mode("playing" \| "staging" \| "menus" \| "loading")` |

## Cloud saves (`cloud://`)

Games read and write cloud saves through the mounted `cloud://` virtual path (`fs.write_text("cloud://slot1/save.json", data)`). When Steam Cloud is enabled (`steam.is_cloud_enabled`), files sync via Steam Cloud; otherwise `cloud://` maps to `<user dir>/cloud` locally (offline files are not auto-migrated later).

- Enable Steam Cloud quotas in your Steamworks app settings; inspect space with `steam:cloud_quota()`.
- Steam ignores the case of cloud file names and stores them in lower case: `Slot1.sav` and `slot1.sav` are one file, and `fs.list` gives `slot1.sav`. Use lower-case names, which work the same in the local folder.
- Steam Cloud stores paths flat with `/` separators; exceeding quota fails like a full disk.

## Workshop mods (`workshop://`)

Installed Workshop items containing a root `mod.wmod` mount automatically under `workshop://` (read-only) and load alongside `user://mods` using the same dependency solver, mod restrictions, and `user://mods.xml` toggles (local user mods win on ID conflict).

- **In-game mod browser API:** `subscribe(id)`, `unsubscribe(id)`, `subscribed_items()`, `workshop_item_folder(id)`, `download_workshop_item(id)`. Mods load on startup—prompt players to restart when `workshop_item_installed` fires.
- **Uploading via CLI** (run from a folder with `steam_appid.txt` while logged into Steam):

```sh
# Dry run (prints upload plan without uploading)
Weft.Runtime --workshop-upload Mods/my_mod --title "My mod" --description "Summary" --preview preview.png --tags Vehicles --visibility private

# Upload new item (starts private unless --visibility public)
Weft.Runtime --workshop-upload Mods/my_mod --title "My mod" --description "Summary" --preview preview.png --confirm

# Update existing item (what is not given, visibility included, stays as it is)
Weft.Runtime --workshop-upload Mods/my_mod --item 1234567890 --note "Bug fix" --confirm
```

## App ID setup and notes

- **Shipping:** Set `steamAppId` in [`game.wgam`](../packages/game-manifest.md). When launched outside Steam, the runtime asks Steam to relaunch the game and exits immediately (`--watch` disables relaunch).
- **Development:** Place `steam_appid.txt` (containing your App ID, or `480` for *Spacewar*) next to the runtime or in the working directory to disable Steam relaunch during local testing.
- **Input & networking:** Steam Input works automatically via SDL's virtual gamepad through [Input actions](../input/index.md). Steamworks networking/matchmaking has no high-level Luau layer yet.
