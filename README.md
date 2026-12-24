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
  - When **Plugin Pages** (`3.x`) is installed, automatically adds a **Discord RPC** entry to every user's menu so non-admin users can link and manage their own Discord presence.
- **Duplicate prevention:** Per-user **Ignored Clients** list (comma-separated) so clients that run their own RPC don't conflict.

## Installation
1. In Jellyfin, open **Dashboard → Plugins → Repositories** and click **Add**.
2. Set a name (e.g. `JellyCord`) and the repository URL:
   ```
   https://raw.githubusercontent.com/ZiadSenior/JellyCord/main/manifest.json
   ```
3. Go to **Dashboard → Plugins → Catalog**, find **Discord RPC** under **General**, click **Install**, and restart Jellyfin Server.
4. *(Optional — for non-admin self-service)* Install **Plugin Pages** (v3+) and **File Transformation** so every Jellyfin user gets their own **Discord RPC** settings page in the user menu.

## Getting Your Discord User Token
1. Open https://discord.com/app in a desktop browser and sign in.
2. Press `F12` (or `Ctrl+Shift+I` / `Cmd+Option+I`) to open Developer Tools and switch to the **Network** tab.
3. Filter requests by `api/v` (or `messages`, `science`, or `@me`), then click around in Discord (e.g., switch channels) so a request appears.
4. Click one of the requests to `discord.com/api/...`, open the **Headers** tab, scroll to **Request Headers**, and copy the value of `authorization` (without any quotes).

> **Security warning:** Treat your Discord user token like your password — **never share it publicly**. JellyCord validates the token once against `GET https://discord.com/api/v10/users/@me`, saves it only inside your Jellyfin server's plugin configuration folder, and never sends it back in HTTP GET responses.

## Linking Your Discord Account

### Method 1 — Admin Dashboard (works out of the box)
1. Open **Dashboard → Plugins → Discord RPC**.
2. Under **Global Settings**, optionally set:
   - **Default Discord Application ID** (defaults to `1585723720087896188`)
   - **App Display Name** (shown as *Watching `<name>`* on Discord, defaults to `Jellyfin`)
   - **Public Server URL** (optional — only needed if your server has a public HTTPS URL so Discord can fetch library posters directly)
   - **Fallback Logo URL** (public HTTPS icon used when no poster is available)
   - **Enable Plugin Pages self-service menu** (on by default)
3. Click **Save Global Settings**.
4. Under **User Configuration**, select the Jellyfin user from the dropdown, paste the Discord user token, adjust preferences, and click **Save User Settings**.
5. Click **Send Test Presence (30s)** and check your Discord profile to confirm the *Watching* card appears.

### Method 2 — Per-User Self-Service (with Plugin Pages)
1. Sign in to Jellyfin Web as your user.
2. Click your **User Avatar (top-right) → Discord RPC** (or open **Plugin Settings → Discord RPC** in the sidebar on classic themes).
3. Paste your **Discord User Token**, choose your preferences, and click **Save Settings**.
4. Click **Send Test Presence (30s)** to verify your presence appears on Discord.

*(Direct URL fallback if your theme hides the menu item: `http://<your-server>/web/#/userpluginsettings.html?pageUrl=/DiscordRpc/UserPage`.)*

## Options & Troubleshooting
- **Ignored Clients:** Comma-separated client name substrings (case-insensitive), e.g. `AFinity, Jellyfin Origin`. Use this if a client already runs its own Discord Rich Presence to avoid duplicate cards.
- **Public Server URL & Posters:** Private, loopback, LAN, `.local`/`.lan`, and Tailscale/CGNAT (`100.64.0.0/10`) URLs are automatically skipped because Discord's image proxy cannot reach them. When skipped or unset, JellyCord falls back to IMDb posters (`images.metahub.space`) and the configured fallback logo URL.
- **Member List Status Text:** Choose **App name** (shows *Watching Jellyfin*) or **Media title** (sets Discord `status_display_type: 2` so member lists display *Watching `<movie/show>`*).
- **Custom Discord Application ID:** Leave blank to use the server default, or create your own app at https://discord.com/developers/applications (name it whatever you want displayed on Discord, e.g. `Jellyfin`) and paste its numeric **Application ID**.
- **Status shows `Invalid token`:** Your Discord token expired or was invalidated (e.g., password change or logout). Grab a fresh token and save it again — JellyCord stops reconnect attempts automatically until you update it.
- **Status stays `Idle`:** Normal! JellyCord connects lazily only while you are playing media or running **Send Test Presence (30s)**, and disconnects cleanly after 15 seconds idle once playback stops.
- **No activity showing in Discord:** Make sure Discord's **Settings → Activity Privacy → Share your detected activities with others** is enabled.
- **Old UI after updating:** Hard-refresh the Jellyfin Web tab (`Ctrl+F5`) after restarting the server.

## Build & Test
```powershell
.\.dotnet\dotnet.exe test -c Release
.\build-release.ps1
```
Output package: `dist\jellyfin-discord-rpc_1.0.0.0.zip` and updated `manifest.json`.

## AI Usage Disclosure
This project was designed and implemented with AI assistance (Antigravity).
