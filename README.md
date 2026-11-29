# Minecraft Server Admin Web Panel (.NET 10 + Docker)

A lightweight **ASP.NET Core (.NET 10)** admin web application packaged with **Docker** to configure and manage your existing Minecraft server (for example `/opt/minecraft` running on Ubuntu or `../minecraft-setup/server`). Only the admin web app runs in Docker; your Minecraft server continues running natively on the host.

## Features

- **Live Dashboard** — Native Minecraft Server List Ping (SLP) status, latency, player count, online player chips, RAM allocation, world/backup storage usage, disk space, and security warnings.
- **Server Properties Editor** — Structured visual editor for `server.properties` (categorized into Gameplay, Players & Security, World & Performance, Network & RCON) plus Raw mode, preserving comments and creating automatic `.bak` backups.
- **JVM & EULA Config** — Visual `-Xms` / `-Xmx` RAM editor with presets, full raw `user_jvm_args.txt` editor, and `eula.txt` toggle.
- **Players Management** — Manage `whitelist.json`, `ops.json`, `banned-players.json`, and `banned-ips.json` with automatic offline-mode UUID generation and optional live RCON sync.
- **Mods Manager** — View installed `.jar` mods, drag-and-drop upload new `.jar` mods, enable/disable mods (`.jar` / `.jar.disabled`), and delete mods.
- **Mod Config Editor** — Browse and edit NeoForge mod config files (`.toml`, `.json`, `.cfg`, `.properties`, `.yml`) under `config/`.
- **Live RCON Console & Log Viewer** — Built-in Source RCON client with command history, quick buttons, one-click RCON setup, and live-refreshing `logs/latest.log` viewer with level filters.
- **Backups Manager** — Create compressed `.zip` backups (automatically runs `save-off` / `save-all flush` / `save-on` via RCON when connected), download archives, and prune old backups.

---

## Run the Admin Web App with Docker

### 1. Create `.env`

```bash
cd minecraft-admin
cp .env.example .env
```

Edit `.env`:
- Change `ADMIN_PASSWORD` to a strong password.
- Point `MC_SERVER_DIR` to your Minecraft server directory on the host (e.g., `/opt/minecraft` on Ubuntu, or `../minecraft-setup/server` locally).
- Keep `MC_SERVER_HOST=host.docker.internal` so the Docker container reaches your host Minecraft server on port `25565` and RCON port `25575`.

### 2. Build and Start the Docker Container

```bash
docker compose up -d --build
```

Open **http://localhost:8080** (or `http://<your-ubuntu-ip>:8080`).

> **Tip for RCON:** Click **Auto-Enable RCON** in the Dashboard or Server Properties tab to set `enable-rcon=true` with a generated `rcon.password`, then restart your host Minecraft server (`sudo systemctl restart minecraft`).

### 3. Enable Start / Stop / Restart from Docker (One-Time Ubuntu Setup)

Because the admin panel runs inside Docker while `minecraft.service` runs natively on Ubuntu `systemd`, run this **one-time command** on your Ubuntu host so the web panel can safely start, stop, and restart the Minecraft server:

```bash
docker exec minecraft-admin cat /app/scripts/install-ubuntu-control.sh | sudo bash
```

This auto-detects your mounted Minecraft server directory (or pass `-s -- --dir /opt/minecraft --service minecraft`), installs a locked-down `systemd` path watcher (`minecraft-admin-control.path`) that only allows `start`/`stop`/`restart`, and immediately unlocks the Start/Stop/Restart buttons in the web panel.

---

## Local Development (without Docker)

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
cd minecraft-admin
dotnet run
```

By default, `appsettings.Development.json` points directly to `../minecraft-setup/server`.
