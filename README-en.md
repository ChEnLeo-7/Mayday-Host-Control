# Better Host Management

> Host-side enhancement mod for Mayday Airways: room settings, player moderation, reports & blacklist, item and leg tooling — all in one panel.

![version](https://img.shields.io/badge/version-1.2.2-1f6feb)
![game](https://img.shields.io/badge/game-Mayday%20Airways-0ea5e9)
![loader](https://img.shields.io/badge/MelonLoader-0.7.x-8b5cf6)
![license](https://img.shields.io/badge/license-MIT-22c55e)

**Other languages:** [中文](README.md)

---

## What's new in 1.2.2

- **Purchase lock**: a new **Block purchases / Allow purchases** button on every player card; a blocked player cannot buy supplies in the shop or upgrade the plane's skills. The interception happens at the server-side spending entry — the original logic never runs (no money taken, no goods issued) — covering all four money paths (supply shelf, checkout counter, auto-sell area and the skill tree); blocked players see a big white message "You don't have permission to shop or upgrade" (once per player every 15 seconds).
- **Not intercepted**: tips, the casino, the host dev console's free purchases, refunds and rebates pass through as usual.
- **Session-only list**: the blocklist is never persisted and is cleared automatically when the room starts or stops; every toggle and denial is written to the server log (`shop-block` / `shop-allow` / `shop-deny` / `shop-notice`).
- **Allow casino**: a new **Allow casino** toggle (on by default) in the Gameplay section of the room page. When it is turned off, any player — including the host — who walks into the casino's interior is automatically teleported to the casino doorway by the server (the game's own `CasinoHall` door spot); players may re-enter after leaving. The check and the teleport run entirely on the server, so clients do not need the mod installed. The toggle and each teleport are written to the server log (`casino-toggle` / `casino-tp` / `casino-notice`), teleported players see a big white message "The casino is closed" (once globally every 15 seconds), and a 3-second per-player cooldown prevents teleport loops.
- **Kick button**: a new **Kick** action on each remote player's card disconnects that player immediately and rejects any rejoin for the next 5 minutes. The rejoin check shares the connection-auth hook used by blacklist enforcement (keyed by SteamId) and lives in memory only — it expires and clears itself, nothing is persisted. The disconnect goes through the native kick path with a raw connection drop as fallback, logged as `kick` / `kick-reject`.
- **Ban disconnects too**: the 1.2.1 **Ban** action now also disconnects the player right after the local blacklist is written and the report window opens (if they had already left, the toast confirms "already offline"); submitting the report reports the disconnect outcome back (`ban-disconnect`).
- **Plane graffiti**: a new **Plane graffiti** section on the overview page (host only): **Import image** takes the newest PNG/JPG from the `Mods\Graffiti\` folder in the game directory and converts it into native drawing strokes on the plane (colors and placement decided server-side); **Text graffiti** draws typed text straight onto the plane; **Clear graffiti** removes every injected stroke and restores the replaced sticker; progress and results show in the status row.
- **Placement**: the last vanilla sticker on the plane is the anchor (shape, fuselage side and position follow that sticker); with no sticker it falls back to the fuselage side center. Strokes go through the official drawing channel — the same append + broadcast the server itself uses, throttled to at most 100 strokes / 32 KB per frame; at save time the mod temporarily filters the injected strokes out, so a plane reload clears the graffiti naturally — the save is never polluted.
- **Budget guard**: the vanilla hard cap is 2000 strokes / 64 KB with 300 strokes / 8 KB reserved for the player; when space runs low it downsamples automatically and reports "Not enough space for graffiti (N left)".
- **Locales**: 471 keys across 11 languages.

---

## What's new in 1.2.1

- **Player-list buttons**: card action text now auto-shrinks with an ellipsis instead of wrapping onto two lines.
- **Ban button**: a new **Ban** action on each player card writes the player into the local blacklist immediately and opens the report window with the chosen reason.
- **Blacklist enforcement**: players listed locally or in the synced list are now rejected on join with the native "banned" message.
- **Report dedupe**: the same report is uploaded only once; within 60 minutes one reporter may report the same target only once (changing the reason does not reset it).
- **Reporter public IP**: the IP recorded in a report is fetched from a public-IP service, falling back to the local address if that fails.
- **Engine thrust**: a new gameplay option with ten steps (50% / 100% / 150% / 200% / 300% / 400% / 600% / 800% / 1000% / 1500%); above 200%, overspeed-induced failures such as cabin tearing are disabled automatically.
- **Allow kidnapping**: a gameplay toggle; when enabled a downed player can be taped up (vanilla elimination plus a "(player name)" doll held by the captor), pressing `E` on the tied player unties and revives them in place; if thrown out of the plane or further than 100 m away they are rescued inside the cabin within 30 seconds; tying also works inside the cabin; turning the toggle off releases everyone.
- **Big white message broadcast**: press `\` to open the input box, Enter sends a big white message to everyone (visible even to players without this mod); all game input is blocked while typing, `Esc` closes the box.
- **Cockpit permission**: every player defaults to *crew* and cannot fly the plane; the **Captain / Crew** button on the player card toggles the permission (the host is always the captain); without permission the cockpit seat, buttons, ignition and flight inputs are denied, with a big white message "You don't have permission to fly the plane" (once per player every 15 seconds).
- **Locales**: grown to 435 keys across 11 languages.

---

## Table of contents

- [What's new in 1.2.2](#whats-new-in-122)
- [What's new in 1.2.1](#whats-new-in-121)
- [Features](#features)
- [Installation](#installation)
- [Usage](#usage)
- [Hotkeys](#hotkeys)
- [Generated files](#generated-files)
- [Building from source](#building-from-source)
- [Project layout](#project-layout)
- [Troubleshooting](#troubleshooting)
- [Community](#community)
- [License](#license)

---

## Features

### Room

| Feature | Description |
| --- | --- |
| Room name | Two-way synced with the Steam lobby; renames apply instantly |
| Player limit | 1–250, rewriting the Steam lobby slot count, `NetworkManager` and the transport listener limit |
| Joinable / visibility | Public, friends-only, invite-only; can unlock the room at any time |
| Steam room search | Lists current public Steam rooms inside the panel in official order, one-click join |
| Hide locked rooms | Filters password-protected rooms out of the room browser |

### Gameplay

| Option | Steps | Effect |
| --- | --- | --- |
| Passenger appetite | 25% / 50% / 100% / 150% | Scales how often passengers order food and drinks (`pax.request`) |
| Toilet frequency | 25% / 50% / 100% / 150% | Scales how fast passenger bladders fill (`pax.bladder`) |
| Passenger smokers | 25% / 50% / 100% / 150% | Scales the number of simultaneous smokers (1 / 2 slots) |
| Engine thrust | 50% / 100% / 150% / 200% / 300% / 400% / 600% / 800% / 1000% / 1500% | Scales the plane's engine thrust; above 200% the overspeed failures such as cabin tearing are turned off |
| Allow kidnapping | Off / On | Tape up a downed player, press `E` to untie and revive in place; automatic cabin rescue when off the plane |

100% is the vanilla value. Changes only take effect on the host (server side).

### Players

- Real nicknames, avatars and SteamIDs, with the **host pinned to the top**
- Per player: teleport, view profile, add friend, ban, report
- **Ban**: writes the player into the local blacklist immediately and opens the report window
- **Captain / Crew**: toggles the player's cockpit permission (defaults to crew, who cannot fly; the host is always the captain)
- **Block purchases / Allow purchases**: toggles the player's shop & plane-upgrade permission (the server refuses the charge outright and shows a big white message; the list is session-only and cleared when the room starts or stops)
- Bulk actions: bring everyone to the host, kick everyone
- Report window: pick a reason (cheating / room bombing / griefing with noise / trolling); choose report-only or report-and-ban
- Blacklist manager: list, add, remove, source tags (local / synced / local & synced), manual sync trigger

### Blacklist & reports

- Local blacklist lives in `<game>\blacklist\blacklist.json`
- The synced list is published by the server to `blacklist\online-blacklist.json`; fetched on launch and checked every minute
- Listed players are rejected when they try to join; entries you remove are remembered so the server will not push them back
- Reports are archived locally first and then uploaded; failed uploads are retried every 30 seconds
- Report dedupe: the same report is uploaded once; one reporter may hit the same target only once per 60 minutes
- The reporter's IP comes from a public-IP service (falling back to the local address)

### Tools

- **Item browser**: search by name or ID, favourite items, give to a specific player or drop on the ground, with quantity and destination control
- **Leg checkpoints**: create / restore / delete; on-ground checkpoints restore exactly, airborne ones return you safely to the departure airport
- **Overview**: flight phase, leg, player counts and limit consistency (Steam / manager / network), recovery state
- **Third person / free camera**: third-person view and a free-flying camera; the character keeps its pose but no longer accepts input
- **Force autopilot**, **hide HUD**, **aim camera at ping** and other host toggles
- **Main-menu group buttons**: direct links to the QQ and Telegram groups
- **Update check**: reads the newest GitHub tag, one-click download and in-place install

---

## Installation

### Requirements

1. **Mayday Airways** installed (Steam release)
2. **MelonLoader 0.7.x** (Mono runtime)
3. The **Mayday package manager** enabled in game (`Mods\Mayday.PackageManager.dll`)

### Steps

1. Download the latest `.maydaymod` from [Releases](https://github.com/ChEnLeo-7/Mayday-Host-Control/releases)
2. Launch the game and open the package manager
3. Click **Import** and pick the `.maydaymod` (`.zip` also works)
4. Enable the package and restart the game

After installation:

```text
Mayday Airways/
└─ Mods/
   └─ MaydayPkg.mayday-host-control/
      ├─ manifest.json
      └─ Mods/
         └─ Mayday.HostControl.dll
```

> Only the **host** (the machine that created the room) can use the management features. When joining as a regular player the panel will report that it is unavailable.

---

## Usage

Press **F8** to open the panel (rebindable under Settings → Input settings). It has five tabs:

| Tab | Contents |
| --- | --- |
| Overview | Flight and room status, limit consistency |
| Players | Player list, teleport, ban, reports, blacklist manager, captain permission |
| Room | Room name, limit, visibility, gameplay tuning, money and miles, Steam room search |
| Items | Item browser |
| Settings | Host permissions, revival, language, hotkeys, update check |

---

## Hotkeys

| Default | Action | Rebindable |
| --- | --- | --- |
| `F8` | Open / close the panel | Yes |
| `H` | Toggle free camera | Yes |
| `J` | Switch between "drive camera" and "drive character" while in free camera | Yes |
| `G` | Force autopilot | Yes |
| `K` | Hide HUD | Yes |
| `\` | Type a big white message | No |

While in free camera the character **accepts no input**, yet its pose and actions keep syncing to other players; the camera can be flown with WASD + mouse and first-person arms are hidden.

---

## Generated files

| Path | Contents |
| --- | --- |
| `blacklist\blacklist.json` | Local blacklist |
| `blacklist\online-blacklist.json` | List synced from the server |
| `blacklist\online-dismissed.json` | Entries you deleted that must not come back |
| `blacklist\report\` | Pending report archives, deleted after a successful upload |
| `Mods\_updates\` | Packages downloaded by the auto-updater |

---

## Building from source

You need the .NET SDK (with a C# compiler) and a game install to reference the game assemblies.

```powershell
dotnet build .\src\MaydayHostControl.csproj -c Release `
  -p:GameDir="D:\Program Files\steam\steamapps\common\Mayday Airways" `
  -p:LoaderDir="D:\Program Files\steam\steamapps\common\Mayday Airways\MelonLoader\net35" `
  -p:GenerateTargetFrameworkAttribute=false `
  -o .\src\bin\Release
```

Package (runs the static checks first, then zips into a `.maydaymod`):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\package.ps1 `
  -Game "D:\Program Files\steam\steamapps\common\Mayday Airways"
```

Output: `dist\Mayday-Host-Control-1.2.1.1.maydaymod`

> Save all `.ps1` files as **UTF-8 with BOM**; otherwise Windows PowerShell 5.1 parses them as GBK and mangles non-ASCII text.

---

## Project layout

```text
src/
├─ Plugin.cs               Entry point, config, capacity patches, handshake and lobby sync
├─ InGameGui.cs            Panel framework, room page, overview, settings, update check
├─ PlayerCards.cs          Player list and per-card actions
├─ PlayerModeration.cs     Kick / ban / eliminate
├─ PlayerReport.cs         Report window
├─ BlacklistWindow.cs      Blacklist manager window
├─ ReportMod.cs            Blacklist storage, report upload, synced list (S3 + curl)
├─ ItemBrowser.cs          Item browser
├─ WorldControl.cs         World and leg state operations
├─ ThirdPersonCamera.cs    Third person and free camera
├─ ForceAutopilot.cs       Force autopilot
├─ HudVisibility.cs        HUD toggle
├─ PingAimCamera.cs        Aim the camera at a ping
├─ PlayerTeleport.cs       Teleporting
├─ LobbySearch.cs          Steam room search
├─ LobbyListFilter.cs      Locked-room filter
├─ GameplayTuning.cs       Gameplay presets (appetite / toilet / smokers)
├─ EngineTuning.cs         Engine thrust steps and overspeed-failure gates
├─ KidnapMod.cs            Kidnapping: tie / untie / cabin rescue
├─ BigTextBroadcast.cs     Big white message input
├─ CockpitAccess.cs        Cockpit permission (captain / crew)
├─ PauseBanHook.cs         Intercepts the vanilla Ban action into the mod's report/ban flow
├─ ReportDedup.cs          Report dedupe and the 60-minute cooldown
├─ Localization.cs         Locale loading
├─ Locales/                11 languages
└─ ZipExtract.cs           Minimal zip reader used by the auto-updater
```

---

## Troubleshooting

**The panel will not open / says the room must be hosted locally**
Management features only work when this machine created the room (a solo room counts).

**The player limit shown in the Steam browser is wrong**
The Steam lobby slots, `NetworkManager.maxConnections` and the transport listener limit are three separate settings; the mod rewrites all of them. If the game re-initialises one of them, simply apply the limit again.

**Report upload fails**
The bundled Mono is stripped down and has no working TLS, so the mod uploads with the system `curl.exe`. If curl is missing or blocked by an antivirus the upload fails; reports stay in `blacklist\report\` and are retried automatically.

**New synced entries do not show up**
The server is polled once a minute; the **Sync** button in the panel triggers it immediately. Make sure the server is reachable first.

**Antivirus flags the mod**
It spawns `curl.exe` and reads/writes JSON files under the game directory, which does look like a downloader. The source is fully public — audit it and build it yourself.

---

## Community

- Bug reports: [Issues](https://github.com/ChEnLeo-7/Mayday-Host-Control/issues)
- QQ group: <https://qm.qq.com/q/jz2MkYLvl6>
- Telegram: <https://t.me/maydayairways>

---

## License

Released under the [MIT License](LICENSE).
Not affiliated with Mayday Airways or Lyngo Games. Use at your own risk.
