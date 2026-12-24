# JellyCord (Jellyfin Discord RPC Plugin)

Server-side **Discord Rich Presence** plugin for **Jellyfin 12.4.0** (`.NET 10.0`).
Works automatically across **all Jellyfin clients** (web, desktop, mobile, TV, Kodi, Jellyfin Origin, AFinity, etc.) without needing per-client Discord integration.

## Plugin Repository URL
Add this URL in **Dashboard → Plugins → Repositories**:
```
https://raw.githubusercontent.com/ZiadSenior/JellyCord/main/manifest.json
```

> **Unofficial Discord API notice:** This plugin connects to Discord's Gateway directly using a user token. Discord does not officially support user-token Gateway automation/RPC. Tokens are stored only on your Jellyfin server and are never returned to browsers in plain text.

## Features
- **All clients supported:** Subscribes to Jellyfin `ISessionManager` events (`PlaybackStart`, `PlaybackProgress`, `PlaybackStopped`).
- **Movies, TV Episodes, Music, & Live TV:** Formats `Watching` (`type: 3`) and `Listening` (`type: 2`) cards with `Title (Year)`, `S01E01 · Episode Title`, progress bars (Unix ms timestamps), pause sync, and optional client name (`Watching on Jellyfin Origin`).
- **Artwork proxy:** Uses Discord's `/applications/{appId}/external-assets` proxy with public HTTPS filtering (skips LAN/private/Tailscale URLs), IMDb poster fallback (`images.metahub.space`), and fallback logo icon.
- **Lazy Gateway connections:** Only opens a user's WebSocket while they are actively playing media (or running the 30s test), rate-limits presence updates, and disconnects after 15 seconds idle once cleared.
- **Admin Dashboard + Optional Plugin Pages:**
  - Works out of the box via **Dashboard → Plugins → Discord RPC**.
  - When **Plugin Pages** (`3.x`) is installed, automatically adds a **Discord RPC** entry to every user's sidebar so non-admin users can link and manage their own Discord presence.
- **Duplicate prevention:** Per-user **Ignored Clients** list (comma-separated) so clients that run their own RPC don't conflict.

## Build & Test
```powershell
.\.dotnet\dotnet.exe test -c Release
.\build-release.ps1
```
Output package: `dist\jellyfin-discord-rpc_1.0.0.0.zip` and updated `manifest.json`.

## AI Usage Disclosure
This project was designed and implemented with AI assistance (Antigravity).
