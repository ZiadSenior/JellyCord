# JellyCord (Jellyfin Discord RPC Plugin)

Server-side **Discord Rich Presence** plugin for **Jellyfin 12.4.0** (`.NET 10.0`), powered by Discord's official **Social SDK OAuth2 + PKCE** flow (`openid sdk.social_layer_presence`).

Works automatically across **all Jellyfin clients** (web, desktop, mobile, TV, Kodi, Prism, AFinity, etc.) — **no Discord Desktop app required on the server** and **no user tokens required**.

## Plugin Repository URL
Add this URL in **Dashboard → Plugins → Repositories**:
```
https://raw.githubusercontent.com/ZiadSenior/JellyCord/main/manifest.json
```

## Features
- **Official Discord Social SDK OAuth2 + PKCE:** One-click **Sign in with Discord** with automatic token refresh — no copying tokens from DevTools, no client secret, no forced sign-outs.
- **Encrypted at rest:** Stored OAuth access and refresh tokens are encrypted with **AES-256-GCM** using a per-server random key saved separately in Jellyfin's data directory (`jellycord.key`). Existing plaintext tokens migrate automatically on startup.
- **All clients supported:** Subscribes to Jellyfin `ISessionManager` events (`PlaybackStart`, `PlaybackProgress`, `PlaybackStopped`).
- **Movies, TV Episodes, Music, & Live TV:** Formats `Watching` (`type: 3`) and `Listening` (`type: 2`) cards with `Title (Year)`, `S01E01 · Episode Title`, live progress bar (Unix ms timestamps), pause sync, and optional client name (`Watching on Prism`).
- **Artwork proxy:** Uses Discord's `/applications/{appId}/external-assets` proxy with public HTTPS filtering (skips LAN/private/Tailscale URLs), IMDb poster fallback (`images.metahub.space`), and fallback logo icon.
- **Lazy, rate-limited Gateway:** Connects only while a user is playing media (or running the 30s test), suppresses redundant progress-jitter updates (5 s drift tolerance), and disconnects after 15 s idle once cleared.
- **Admin Dashboard + Optional Plugin Pages:**
  - Works out of the box via **Dashboard → Plugins → Discord RPC**.
  - When **Plugin Pages** (`3.x`) is installed, automatically adds a **Discord RPC** entry to every user's menu so non-admin users can sign in and manage their own presence.
- **Duplicate prevention:** Per-user **Ignored Clients** list (comma-separated) so clients running their own RPC don't conflict.

## Installation
1. In Jellyfin, open **Dashboard → Plugins → Repositories** and click **Add**.
2. Set a name (e.g. `JellyCord`) and the repository URL:
   ```
   https://raw.githubusercontent.com/ZiadSenior/JellyCord/main/manifest.json
   ```
3. Go to **Dashboard → Plugins → Catalog**, find **Discord RPC** under **General**, click **Install**, and restart Jellyfin Server.
4. *(Optional — for non-admin self-service)* Install **Plugin Pages** (v3+) and **File Transformation** so every Jellyfin user gets their own **Discord RPC** settings page in the user menu.

## Discord Developer Portal Setup (One-Time, Server Admin)
1. Open https://discord.com/developers/applications and create a new application (name it whatever you want displayed on Discord, e.g. `Jellyfin`), then copy its **Application ID** from **General Information** to paste into **Default Discord Application ID** in **Dashboard → Plugins → Discord RPC**.
   - **Important:** Discord requires the application to belong to a **Developer Team** before Social SDK scopes work. If it is currently a personal app, go to **Teams → New Team**, create a team, and transfer the app to that team first.
2. In the left sidebar, open **Discord Social SDK → Getting Started** and enable **Discord Social SDK** for the application so Discord grants the `sdk.social_layer_presence` scope.
3. Open **OAuth2** in the left sidebar:
   - Enable **Public Client** (PKCE — no client secret needed).
   - Under **Redirects**, add your Jellyfin callback URL (shown with a **Copy** button at the top of **Dashboard → Plugins → Discord RPC**):
     - Local testing: `http://localhost:8096/DiscordRpc/OAuth/Callback`
     - Public/remote server: `https://your-jellyfin-domain.example/DiscordRpc/OAuth/Callback`
   - Click **Save Changes**.

## Linking Your Discord Account

### Method 1 — Admin Dashboard (works out of the box)
1. Open **Dashboard → Plugins → Discord RPC**.
2. Under **Global Settings**, paste your Discord **Application ID** into **Default Discord Application ID** (and optionally set **App Display Name**, **Public Server URL** for posters, or **OAuth2 Redirect URI Override**), then click **Save Global Settings**.
3. Under **User Configuration**, select the Jellyfin user from the dropdown and click **Sign in with Discord**.
4. Authorize on Discord — you'll be redirected straight back to Jellyfin with your Discord username connected.
5. Click **Send Test Presence (30s)** to verify your *Watching* card appears on Discord.

### Method 2 — Per-User Self-Service (with Plugin Pages)
1. Sign in to Jellyfin Web as your user.
2. Click your **User Avatar (top-right) → Discord RPC** (or **Plugin Settings → Discord RPC** on classic themes).
3. Click **Sign in with Discord** and authorize on Discord.
4. Adjust your preferences, click **Save Settings**, and test with **Send Test Presence (30s)**.

*(Direct URL fallback if your theme hides the menu item: `http://<your-server>/web/#/userpluginsettings.html?pageUrl=/DiscordRpc/UserPage`.)*

## Options & Troubleshooting
- **`sdk.social_layer_presence` not granted / `"The requested scope is invalid, unknown, or malformed."`:** This usually means either the application is still a **personal app** (transfer it to a **Developer Team** under **Teams → New Team**) or **Discord Social SDK** has not been enabled yet under **Discord Social SDK → Getting Started** in the Discord Developer Portal.
- **Invalid OAuth2 redirect_uri:** Make sure the exact URL shown in JellyCord's **Dashboard → Plugins → Discord RPC** (including `http`/`https` and port) is listed under **OAuth2 → Redirects** in the Discord Developer Portal.
- **Ignored Clients:** Comma-separated client name substrings (case-insensitive), e.g. `AFinity, Jellyfin Media Player`, to prevent duplicate cards from clients with built-in RPC.
- **Public Server URL & Posters:** Private, loopback, LAN, `.local`/`.lan`, and Tailscale/CGNAT (`100.64.0.0/10`) URLs are skipped automatically and fall back to IMDb posters (`images.metahub.space`) and the configured fallback logo URL.
- **Member List Status Text:** Choose **App name** (*Watching Jellyfin*) or **Media title** (*Watching `<movie/show>`*, via Discord `status_display_type: 2`).
- **Status stays `Idle`:** Normal! JellyCord connects lazily only while playing media or running **Send Test Presence (30s)**, and disconnects after 15 s idle once stopped.
- **No activity showing in Discord:** Make sure Discord's **Settings → Activity Privacy → Share your detected activities with others** is enabled.
- **Old UI after updating:** Hard-refresh the Jellyfin Web tab (`Ctrl+F5`) after restarting the server.

## Upgrading from `1.x`
`v2.0.0.0` removes the unofficial user-token auth method completely. After updating, click **Sign in with Discord** once per user to link via official OAuth2.

## Build & Test
```powershell
.\.dotnet\dotnet.exe test -c Release
.\build-release.ps1
```
Output package: `dist\jellyfin-discord-rpc_<version>.zip` and updated `manifest.json`.

## Support
If you enjoy JellyCord and want to support development, you can buy me a coffee on [Ko-fi](https://ko-fi.com/ziadsenior).

## License
GNU General Public License v3.0 (GPL-3.0) — see [LICENSE](LICENSE).

## AI Usage Disclosure
This project was designed and implemented with AI assistance (Antigravity).
