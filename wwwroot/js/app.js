(() => {
  "use strict";

  const state = {
    activeTab: "dashboard",
    propsData: {},
    propsRaw: "",
    propsMode: "visual",
    mods: [],
    modsFilter: "enabled",
    worldsData: null,
    worldUploading: false,
    configs: [],
    activeConfigPath: null,
    rconHistory: [],
    rconHistoryIdx: -1,
    logsTimer: null,
    statusTimer: null,
    allLogLines: []
  };

  // Curated metadata for server.properties visual editor
  const PROPERTY_GROUPS = [
    {
      title: "General & Gameplay",
      keys: [
        { key: "motd", type: "text", desc: "Server description shown in the multiplayer server list" },
        { key: "gamemode", type: "select", options: ["survival", "creative", "adventure", "spectator"], desc: "Default game mode for new players" },
        { key: "difficulty", type: "select", options: ["peaceful", "easy", "normal", "hard"], desc: "World difficulty" },
        { key: "hardcore", type: "bool", desc: "Set players to spectator mode on death" },
        { key: "pvp", type: "bool", desc: "Allow player vs. player combat" },
        { key: "force-gamemode", type: "bool", desc: "Force players into default gamemode on join" },
        { key: "allow-flight", type: "bool", desc: "Allow flight (recommended true for modded servers)" },
        { key: "allow-nether", type: "bool", desc: "Allow travel to the Nether dimension" },
        { key: "enable-command-block", type: "bool", desc: "Enable command blocks" },
        { key: "spawn-protection", type: "number", desc: "Spawn protection radius in blocks (0 disables)" }
      ]
    },
    {
      title: "Players & Security",
      keys: [
        { key: "max-players", type: "number", desc: "Maximum concurrent players" },
        { key: "online-mode", type: "bool", desc: "Verify players with Mojang auth (false for offline/cracked)" },
        { key: "white-list", type: "bool", desc: "Only allow players listed in whitelist.json" },
        { key: "enforce-whitelist", type: "bool", desc: "Kick non-whitelisted players when whitelist reloads" },
        { key: "enforce-secure-profile", type: "bool", desc: "Require Mojang-signed chat keys" },
        { key: "op-permission-level", type: "select", options: ["1", "2", "3", "4"], desc: "Default operator permission level" },
        { key: "player-idle-timeout", type: "number", desc: "Kick idle players after N minutes (0 disables)" },
        { key: "hide-online-players", type: "bool", desc: "Hide player names in server list status ping" },
        { key: "prevent-proxy-connections", type: "bool", desc: "Reject VPN/proxy connections" },
        { key: "log-ips", type: "bool", desc: "Log client IP addresses in server logs" }
      ]
    },
    {
      title: "World & Performance",
      keys: [
        { key: "level-name", type: "text", desc: "World folder name" },
        { key: "level-seed", type: "text", desc: "World generation seed (empty for random)" },
        { key: "level-type", type: "text", desc: "World generator type (e.g. minecraft\\:normal)" },
        { key: "generate-structures", type: "bool", desc: "Generate villages, dungeons, and structures" },
        { key: "view-distance", type: "number", desc: "Chunk view radius sent to clients (3-32)" },
        { key: "simulation-distance", type: "number", desc: "Chunk simulation tick radius (3-32)" },
        { key: "max-world-size", type: "number", desc: "World border max radius" },
        { key: "max-tick-time", type: "number", desc: "Watchdog max tick ms (-1 disables)" },
        { key: "pause-when-empty-seconds", type: "number", desc: "Pause world ticks when empty (seconds)" },
        { key: "sync-chunk-writes", type: "bool", desc: "Synchronous chunk writes for crash safety" },
        { key: "entity-broadcast-range-percentage", type: "number", desc: "Entity visibility range % (10-1000)" },
        { key: "network-compression-threshold", type: "number", desc: "Compress packets larger than N bytes" },
        { key: "region-file-compression", type: "select", options: ["deflate", "lz4", "none"], desc: "World region compression algorithm" }
      ]
    },
    {
      title: "Network & RCON",
      keys: [
        { key: "server-ip", type: "text", desc: "Bind IP (leave empty to listen on all interfaces)" },
        { key: "server-port", type: "number", desc: "Minecraft TCP port (default 25565)" },
        { key: "enable-rcon", type: "bool", desc: "Enable RCON remote console for live admin commands" },
        { key: "rcon.port", type: "number", desc: "RCON TCP port (default 25575)" },
        { key: "rcon.password", type: "password", desc: "RCON password (required when enable-rcon=true)" },
        { key: "broadcast-rcon-to-ops", type: "bool", desc: "Broadcast RCON command output to online ops" },
        { key: "broadcast-console-to-ops", type: "bool", desc: "Broadcast console output to online ops" },
        { key: "enable-query", type: "bool", desc: "Enable GameSpy4 UDP query protocol" },
        { key: "query.port", type: "number", desc: "UDP query port" },
        { key: "enable-status", type: "bool", desc: "Respond to server list status pings" },
        { key: "rate-limit", type: "number", desc: "Max packets per second before kick (0 disables)" }
      ]
    }
  ];

  // ==================== HELPERS ====================

  const $ = (sel) => document.querySelector(sel);
  const $$ = (sel) => Array.from(document.querySelectorAll(sel));

  function escapeHtml(str) {
    return String(str ?? "")
      .replaceAll("&", "&amp;")
      .replaceAll("<", "&lt;")
      .replaceAll(">", "&gt;")
      .replaceAll('"', "&quot;");
  }

  function formatBytes(bytes) {
    if (bytes == null || isNaN(bytes)) return "--";
    if (bytes === 0) return "0 B";
    const units = ["B", "KB", "MB", "GB", "TB"];
    const i = Math.min(Math.floor(Math.log(bytes) / Math.log(1024)), units.length - 1);
    return `${(bytes / Math.pow(1024, i)).toFixed(i === 0 ? 0 : 1)} ${units[i]}`;
  }

  function formatDate(iso) {
    if (!iso) return "--";
    try {
      return new Date(iso).toLocaleString();
    } catch {
      return iso;
    }
  }

  function stripMcFormatting(text) {
    return String(text ?? "").replace(/\u00a7[0-9a-fk-or]/gi, "");
  }

  function toast(message, isError = false) {
    const el = document.createElement("div");
    el.className = `toast${isError ? " error" : ""}`;
    el.textContent = message;
    $("#toast-container").appendChild(el);
    setTimeout(() => el.remove(), 4200);
  }

  async function api(url, options = {}) {
    const res = await fetch(url, {
      credentials: "same-origin",
      ...options
    });

    if (res.status === 401 && !url.startsWith("/api/auth")) {
      showLogin();
      throw new Error("Session expired. Please sign in again.");
    }

    const contentType = res.headers.get("content-type") || "";
    const payload = contentType.includes("application/json")
      ? await res.json()
      : await res.text();

    if (!res.ok) {
      const msg = (payload && payload.error) || (typeof payload === "string" && payload) || `Request failed (${res.status})`;
      throw new Error(msg);
    }

    return payload;
  }

  // ==================== AUTH ====================

  function showLogin() {
    $("#login-view").classList.remove("hidden");
    $("#app-shell").classList.add("hidden");
    stopTimers();
  }

  function showApp(authData) {
    $("#login-view").classList.add("hidden");
    $("#app-shell").classList.remove("hidden");
    $("#topbar-user").textContent = authData.username || "admin";
    $("#default-password-banner").classList.toggle("hidden", !authData.usingDefaultPassword);
    startTimers();
    loadTab(state.activeTab);
  }

  async function checkAuth() {
    try {
      const data = await api("/api/auth/status");
      if (data.authenticated) {
        showApp(data);
      } else {
        showLogin();
      }
    } catch {
      showLogin();
    }
  }

  $("#login-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const errEl = $("#login-error");
    errEl.classList.add("hidden");
    const btn = $("#login-submit");
    btn.disabled = true;

    try {
      const data = await api("/api/auth/login", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          username: $("#login-username").value.trim(),
          password: $("#login-password").value
        })
      });
      $("#login-password").value = "";
      showApp(data);
      toast("Signed in successfully.");
    } catch (err) {
      errEl.textContent = err.message;
      errEl.classList.remove("hidden");
    } finally {
      btn.disabled = false;
    }
  });

  $("#logout-btn").addEventListener("click", async () => {
    try {
      await api("/api/auth/logout", { method: "POST" });
    } catch { /* ignore */ }
    showLogin();
  });

  // ==================== NAVIGATION ====================

  const TAB_TITLES = {
    dashboard: "Dashboard",
    properties: "Server Properties",
    jvm: "JVM & EULA",
    players: "Players Management",
    worlds: "Worlds Manager",
    mods: "Mods Manager",
    configs: "Mod Config Files",
    console: "RCON Console & Logs",
    backups: "Backups Manager"
  };

  function switchTab(tab) {
    state.activeTab = tab;
    $$(".nav-item").forEach((b) => b.classList.toggle("active", b.dataset.tab === tab));
    $$(".tab-panel").forEach((p) => p.classList.toggle("active", p.id === `tab-${tab}`));
    $("#page-title").textContent = TAB_TITLES[tab] || tab;
    $("#sidebar").classList.remove("open");
    loadTab(tab);
  }

  $$(".nav-item").forEach((btn) => {
    btn.addEventListener("click", () => switchTab(btn.dataset.tab));
  });

  $("#mobile-menu-btn").addEventListener("click", () => {
    $("#sidebar").classList.toggle("open");
  });

  $("#refresh-current-btn").addEventListener("click", () => loadTab(state.activeTab));

  async function loadTab(tab) {
    try {
      switch (tab) {
        case "dashboard": await loadDashboard(); break;
        case "properties": await loadProperties(); break;
        case "jvm": await loadJvm(); break;
        case "players": await loadPlayers(); break;
        case "worlds": await loadWorlds(); break;
        case "mods": await loadMods(); break;
        case "configs": await loadConfigsList(); break;
        case "console": await loadConsoleAndLogs(); break;
        case "backups": await loadBackups(); break;
      }
    } catch (err) {
      toast(err.message, true);
    }
  }

  // ==================== DASHBOARD ====================

  function updateStatusWidgets(status) {
    const online = !!status.online;
    const dotClass = online ? "dot dot-online" : "dot dot-offline";

    $("#sidebar-status-dot").className = dotClass;
    $("#sidebar-status-text").textContent = online
      ? `Online (${status.onlinePlayers}/${status.maxPlayers})`
      : "Server Offline";

    $("#dash-status-dot").className = dotClass;
    $("#dash-status-text").textContent = online ? "Online" : "Offline";
    $("#dash-status-meta").textContent = online
      ? `Latency: ${status.latencyMs ?? 0} ms`
      : (status.pingError || `No response from ${status.host}:${status.port}`);

    $("#dash-players").textContent = `${status.onlinePlayers} / ${status.maxPlayers}`;
    $("#dash-version").textContent = status.versionName ? `Version: ${status.versionName}` : "Version: --";

    const rconBadgeText = status.rconConnected
      ? "RCON: Connected"
      : status.rconEnabled
        ? "RCON: Unreachable"
        : "RCON: Disabled";
    const rconBadgeClass = status.rconConnected
      ? "badge badge-success"
      : status.rconEnabled
        ? "badge badge-warning"
        : "badge badge-muted";

    $("#dash-rcon-badge").textContent = rconBadgeText;
    $("#dash-rcon-badge").className = rconBadgeClass;
    $("#console-rcon-badge").textContent = rconBadgeText;
    $("#console-rcon-badge").className = rconBadgeClass;

    const playersBox = $("#dash-online-players");
    const onlineCountBadge = $("#dash-online-count-badge");
    if (onlineCountBadge) {
      onlineCountBadge.textContent = `${status.onlinePlayers} / ${status.maxPlayers}`;
      onlineCountBadge.className = online && status.onlinePlayers > 0
        ? "badge badge-success"
        : "badge badge-muted";
    }
    const tabOnlineCount = $("#count-online");
    if (tabOnlineCount) {
      tabOnlineCount.textContent = status.onlinePlayers ?? 0;
    }

    if (!online) {
      playersBox.innerHTML = `<span class="muted">Server is offline.</span>`;
    } else if (status.samplePlayers && status.samplePlayers.length > 0) {
      playersBox.innerHTML = status.samplePlayers
        .map((p) => `<span class="chip" title="${escapeHtml(p.id || p.name)}">${escapeHtml(p.name)}</span>`)
        .join("");
    } else if (status.onlinePlayers > 0) {
      playersBox.innerHTML = `<span class="muted">${status.onlinePlayers} player(s) online (enable RCON to view all player names).</span>`;
    } else {
      playersBox.innerHTML = `<span class="muted">No players currently online.</span>`;
    }
  }

  async function loadDashboard() {
    const [data, control] = await Promise.all([
      api("/api/dashboard"),
      api("/api/server/control").catch(() => null)
    ]);
    updateStatusWidgets(data.status);
    updatePowerControlWidgets(control, !!data.status.online);

    $("#dash-ram").textContent = `${data.minRam || "?"} – ${data.maxRam || "?"}`;
    $("#dash-gameplay").textContent = `${data.gamemode} • ${data.difficulty}`;
    $("#dash-mods").textContent = `${data.enabledModsCount} mods • ${data.backupsCount} backups`;
    $("#dash-storage").textContent = `World: ${formatBytes(data.worldSizeBytes)} • Backups: ${formatBytes(data.backupsSizeBytes)}`;

    $("#dash-dir").textContent = data.serverDirectory;
    $("#dash-address").textContent = `${data.status.host}:${data.status.port}`;
    $("#dash-motd").textContent = stripMcFormatting(data.status.motd || "--");
    $("#dash-eula").textContent = data.eulaAccepted ? "Accepted (true)" : "Not Accepted (false)";
    $("#dash-disk").textContent = data.diskFreeBytes != null
      ? `${formatBytes(data.diskFreeBytes)} free of ${formatBytes(data.diskTotalBytes)}`
      : "Unavailable";

    const secBadge = $("#dash-security-badge");
    if (data.onlineMode) {
      secBadge.textContent = "Online Mode";
      secBadge.className = "badge badge-success";
    } else if (data.whitelistEnabled) {
      secBadge.textContent = "Offline + Whitelist";
      secBadge.className = "badge badge-warning";
    } else {
      secBadge.textContent = "Offline (Open)";
      secBadge.className = "badge badge-danger";
    }

    const warnContainer = $("#dashboard-warnings");
    warnContainer.innerHTML = (data.warnings || [])
      .map((w) => `<div class="alert alert-warning">${escapeHtml(w)}</div>`)
      .join("");

    const activeMods = data.activeMods || [];
    $("#dash-active-mods-count").textContent = activeMods.length;
    const activeModsBox = $("#dash-active-mods-list");
    if (activeMods.length === 0) {
      activeModsBox.innerHTML = `<span class="muted">No active mods currently enabled in <code>mods/</code>.</span>`;
    } else {
      activeModsBox.innerHTML = activeMods
        .map((m) => {
          const ver = m.version ? ` <span style="opacity:0.75;font-weight:500">v${escapeHtml(m.version)}</span>` : "";
          return `<span class="chip" title="${escapeHtml(m.fileName)}">${escapeHtml(m.displayName)}${ver}</span>`;
        })
        .join("");
    }
  }

  $$("[data-quick-cmd]").forEach((btn) => {
    btn.addEventListener("click", async () => {
      const cmd = btn.dataset.quickCmd;
      try {
        const res = await api("/api/rcon/command", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ command: cmd })
        });
        if (res.success) {
          toast(`Executed "${cmd}": ${stripMcFormatting(res.output) || "OK"}`);
        } else {
          toast(res.error || "RCON command failed.", true);
        }
      } catch (err) {
        toast(err.message, true);
      }
    });
  });

  let lastControlStatus = null;
  let lastServerOnline = false;

  function updatePowerControlWidgets(control, serverOnline) {
    if (control !== undefined) lastControlStatus = control;
    if (typeof serverOnline === "boolean") lastServerOnline = serverOnline;

    const badge = $("#dash-power-badge");
    const notice = $("#power-setup-notice");
    if (!badge) return;

    const current = lastControlStatus;
    if (!current) {
      badge.textContent = "Control: --";
      badge.className = "badge badge-muted";
      badge.title = "";
      return;
    }

    if (current.ready) {
      const stateText = current.serviceState;
      const isStaleTransitional = lastServerOnline && (stateText === "activating" || stateText === "inactive" || stateText === "deactivating");
      badge.textContent = (!stateText || isStaleTransitional)
        ? "Control: Ready"
        : `Service: ${stateText}`;
      badge.className = "badge badge-success";
      badge.title = current.message || "Ubuntu systemd control bridge is active.";
      if (notice) notice.classList.add("hidden");
    } else {
      badge.textContent = "Control: Setup Needed";
      badge.className = "badge badge-warning clickable";
      badge.title = "Click to open Ubuntu Power Control Setup";
      if (notice) notice.classList.remove("hidden");
    }
  }

  function openPowerSetupModal(control) {
    const modal = $("#power-setup-modal");
    if (!modal) return;
    const info = control || lastControlStatus;
    const svc = (info && info.serviceName) ? info.serviceName : "minecraft";
    const svcEl = $("#power-setup-service");
    if (svcEl) svcEl.textContent = `${svc}.service`;

    const suffix = svc !== "minecraft" ? ` -s -- --service ${svc}` : "";
    const dockerCmdEl = $("#power-cmd-docker");
    const curlCmdEl = $("#power-cmd-curl");
    if (dockerCmdEl) {
      dockerCmdEl.textContent = `docker exec minecraft-admin cat /app/scripts/install-ubuntu-control.sh | sudo bash${suffix}`;
    }
    if (curlCmdEl) {
      curlCmdEl.textContent = `curl -fsSL http://127.0.0.1:8080/setup/install-ubuntu-control.sh | sudo bash${suffix}`;
    }

    const statusEl = $("#power-setup-modal-status");
    if (statusEl) {
      if (info && info.ready) {
        statusEl.className = "alert alert-success";
        statusEl.textContent = info.message || `Ubuntu systemd control bridge is active for '${svc}.service'.`;
      } else {
        statusEl.className = "alert alert-warning";
        statusEl.textContent = (info && info.message)
          || `Run one of the commands above on your Ubuntu host, then click "Re-check Status".`;
      }
    }

    modal.classList.remove("hidden");
  }

  function closePowerSetupModal() {
    const modal = $("#power-setup-modal");
    if (modal) modal.classList.add("hidden");
  }

  async function recheckPowerControl() {
    const btn = $("#power-setup-recheck-btn");
    if (btn) btn.disabled = true;
    try {
      const control = await api("/api/server/control");
      updatePowerControlWidgets(control);
      openPowerSetupModal(control);
      if (control.ready) {
        toast("Ubuntu systemd control bridge detected! Start / Stop / Restart is now ready.");
      } else {
        toast("Control bridge not detected yet. Make sure you ran the installer on Ubuntu.", true);
      }
    } catch (err) {
      toast(err.message, true);
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  $("#open-power-setup-btn")?.addEventListener("click", () => openPowerSetupModal());
  $("#dash-power-badge")?.addEventListener("click", () => {
    if (!lastControlStatus || !lastControlStatus.ready) {
      openPowerSetupModal();
    }
  });
  $("#power-setup-close-btn")?.addEventListener("click", closePowerSetupModal);
  $("#power-setup-done-btn")?.addEventListener("click", closePowerSetupModal);
  $("#power-setup-recheck-btn")?.addEventListener("click", recheckPowerControl);
  $("#power-setup-modal")?.addEventListener("click", (e) => {
    if (e.target === $("#power-setup-modal")) closePowerSetupModal();
  });

  $$("[data-copy-target]").forEach((btn) => {
    btn.addEventListener("click", async () => {
      const el = document.getElementById(btn.dataset.copyTarget);
      if (!el) return;
      const text = el.textContent.trim();
      try {
        if (navigator.clipboard && navigator.clipboard.writeText) {
          await navigator.clipboard.writeText(text);
        } else {
          const ta = document.createElement("textarea");
          ta.value = text;
          document.body.appendChild(ta);
          ta.select();
          document.execCommand("copy");
          ta.remove();
        }
        const prev = btn.textContent;
        btn.textContent = "Copied!";
        setTimeout(() => { btn.textContent = prev; }, 1600);
        toast("Install command copied to clipboard.");
      } catch {
        toast("Could not copy automatically — please select and copy the command manually.", true);
      }
    });
  });

  let fastPollTimer = null;
  function startFastStatusPolling() {
    if (fastPollTimer) clearInterval(fastPollTimer);
    let ticks = 0;
    fastPollTimer = setInterval(async () => {
      ticks++;
      try {
        const status = await api("/api/status");
        updateStatusWidgets(status);
        if (state.activeTab === "players") {
          await loadOnlinePlayers();
        }
      } catch { /* ignore */ }
      if (ticks >= 10) {
        clearInterval(fastPollTimer);
        fastPollTimer = null;
      }
    }, 3000);
  }

  async function triggerPowerAction(action) {
    if (action === "stop" && !confirm("Stop the Minecraft server? Connected players will be disconnected.")) return;
    if (action === "restart" && !confirm("Restart the Minecraft server? Connected players will be temporarily disconnected.")) return;

    const buttons = $$("[data-power-action]");
    buttons.forEach((b) => { b.disabled = true; });

    try {
      const res = await api(`/api/server/${encodeURIComponent(action)}`, { method: "POST" });
      toast(res.message || `Server ${action} triggered.`, !res.success);
      if (res.success) {
        startFastStatusPolling();
        setTimeout(() => {
          if (state.activeTab === "dashboard") loadDashboard().catch(() => {});
        }, 2000);
      } else if (res.method === "unconfigured") {
        const control = await api("/api/server/control").catch(() => null);
        updatePowerControlWidgets(control);
        openPowerSetupModal(control);
      }
    } catch (err) {
      toast(err.message, true);
    } finally {
      buttons.forEach((b) => { b.disabled = false; });
    }
  }

  $$("[data-power-action]").forEach((btn) => {
    btn.addEventListener("click", () => triggerPowerAction(btn.dataset.powerAction));
  });

  $("#broadcast-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const input = $("#broadcast-input");
    const msg = input.value.trim();
    if (!msg) return;
    try {
      const res = await api("/api/rcon/command", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ command: `say ${msg}` })
      });
      if (res.success) {
        toast("Broadcast message sent.");
        input.value = "";
      } else {
        toast(res.error || "RCON broadcast failed.", true);
      }
    } catch (err) {
      toast(err.message, true);
    }
  });

  $("#dash-backup-btn").addEventListener("click", () => triggerBackup());
  $("#dash-upload-world-btn").addEventListener("click", () => switchTab("worlds"));
  $("#dash-manage-mods-btn").addEventListener("click", () => switchTab("mods"));
  $("#dash-manage-players-btn").addEventListener("click", () => switchTab("players"));
  $("#dash-enable-rcon-btn").addEventListener("click", () => enableRconQuick());
  $("#props-enable-rcon-btn").addEventListener("click", () => enableRconQuick());

  async function enableRconQuick() {
    try {
      const res = await api("/api/properties/enable-rcon", { method: "POST" });
      toast(res.message);
      if (state.activeTab === "properties") await loadProperties();
      else await loadDashboard();
    } catch (err) {
      toast(err.message, true);
    }
  }

  // ==================== SERVER PROPERTIES ====================

  async function loadProperties() {
    const doc = await api("/api/properties");
    state.propsData = { ...(doc.properties || {}) };
    state.propsRaw = doc.rawContent || "";
    $("#props-raw-editor").value = state.propsRaw;
    renderPropertiesVisual();
  }

  function renderPropertiesVisual() {
    const filter = ($("#props-search").value || "").trim().toLowerCase();
    const container = $("#props-visual-container");
    const knownKeys = new Set();
    const sectionsHtml = [];

    for (const group of PROPERTY_GROUPS) {
      const items = [];
      for (const meta of group.keys) {
        knownKeys.add(meta.key);
        const val = state.propsData[meta.key] ?? "";
        if (filter && !meta.key.toLowerCase().includes(filter) && !meta.desc.toLowerCase().includes(filter)) {
          continue;
        }
        items.push(renderPropertyControl(meta.key, val, meta.type, meta.options, meta.desc));
      }
      if (items.length > 0) {
        sectionsHtml.push(`
          <div>
            <h4 class="prop-group-title">${escapeHtml(group.title)}</h4>
            <div class="props-grid">${items.join("")}</div>
          </div>
        `);
      }
    }

    // Extra / remaining properties from server.properties
    const extraItems = [];
    for (const [key, val] of Object.entries(state.propsData).sort((a, b) => a[0].localeCompare(b[0]))) {
      if (knownKeys.has(key)) continue;
      if (filter && !key.toLowerCase().includes(filter)) continue;
      const inferredType = (val === "true" || val === "false") ? "bool" : "text";
      extraItems.push(renderPropertyControl(key, val, inferredType, null, "Additional server property"));
    }

    if (extraItems.length > 0) {
      sectionsHtml.push(`
        <div>
          <h4 class="prop-group-title">Resource Pack &amp; Other Properties</h4>
          <div class="props-grid">${extraItems.join("")}</div>
        </div>
      `);
    }

    container.innerHTML = sectionsHtml.length > 0
      ? sectionsHtml.join("")
      : `<div class="empty-state">No properties match "${escapeHtml(filter)}".</div>`;

    container.querySelectorAll("[data-prop-key]").forEach((el) => {
      const key = el.dataset.propKey;
      const handler = () => {
        state.propsData[key] = el.type === "checkbox" ? String(el.checked) : el.value;
      };
      el.addEventListener("input", handler);
      el.addEventListener("change", handler);
    });
  }

  function renderPropertyControl(key, value, type, options, desc) {
    let controlHtml = "";
    if (type === "bool") {
      const checked = String(value).toLowerCase() === "true" ? "checked" : "";
      controlHtml = `
        <label class="prop-toggle">
          <span class="prop-key">${escapeHtml(key)}</span>
          <input type="checkbox" data-prop-key="${escapeHtml(key)}" ${checked} />
        </label>
        <div class="prop-desc">${escapeHtml(desc)}</div>
      `;
    } else if (type === "select" && options) {
      const opts = options.includes(value) || !value ? options : [value, ...options];
      const optsHtml = opts
        .map((o) => `<option value="${escapeHtml(o)}" ${o === value ? "selected" : ""}>${escapeHtml(o)}</option>`)
        .join("");
      controlHtml = `
        <div class="prop-key">${escapeHtml(key)}</div>
        <select data-prop-key="${escapeHtml(key)}">${optsHtml}</select>
        <div class="prop-desc">${escapeHtml(desc)}</div>
      `;
    } else {
      const inputType = type === "number" ? "number" : type === "password" ? "password" : "text";
      controlHtml = `
        <div class="prop-key">${escapeHtml(key)}</div>
        <input type="${inputType}" data-prop-key="${escapeHtml(key)}" value="${escapeHtml(value)}" />
        <div class="prop-desc">${escapeHtml(desc)}</div>
      `;
    }
    return `<div class="prop-item">${controlHtml}</div>`;
  }

  $("#props-search").addEventListener("input", renderPropertiesVisual);

  $$("[data-props-mode]").forEach((btn) => {
    btn.addEventListener("click", () => {
      state.propsMode = btn.dataset.propsMode;
      $$("[data-props-mode]").forEach((b) => b.classList.toggle("active", b === btn));
      $("#props-visual-container").classList.toggle("hidden", state.propsMode !== "visual");
      $("#props-raw-container").classList.toggle("hidden", state.propsMode !== "raw");
    });
  });

  $("#props-save-btn").addEventListener("click", async () => {
    try {
      const body = state.propsMode === "raw"
        ? { useRaw: true, rawContent: $("#props-raw-editor").value }
        : { useRaw: false, properties: state.propsData };

      const doc = await api("/api/properties", {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body)
      });
      state.propsData = { ...(doc.properties || {}) };
      state.propsRaw = doc.rawContent || "";
      $("#props-raw-editor").value = state.propsRaw;
      renderPropertiesVisual();
      toast("server.properties saved! Restart Minecraft server to apply.");
    } catch (err) {
      toast(err.message, true);
    }
  });

  // ==================== JVM & EULA ====================

  async function loadJvm() {
    const data = await api("/api/jvm");
    $("#jvm-min-ram").value = data.minRam || "4G";
    $("#jvm-max-ram").value = data.maxRam || "6G";
    $("#jvm-raw-editor").value = data.rawContent || "";
    $("#eula-checkbox").checked = !!data.eulaAccepted;
    const badge = $("#eula-status-badge");
    badge.textContent = data.eulaAccepted ? "Accepted" : "Not Accepted";
    badge.className = data.eulaAccepted ? "badge badge-success" : "badge badge-danger";
  }

  $$("[data-ram-preset]").forEach((btn) => {
    btn.addEventListener("click", () => {
      const [min, max] = btn.dataset.ramPreset.split(",");
      $("#jvm-min-ram").value = min;
      $("#jvm-max-ram").value = max;
    });
  });

  $("#jvm-save-ram-btn").addEventListener("click", async () => {
    try {
      const data = await api("/api/jvm", {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          useRaw: false,
          minRam: $("#jvm-min-ram").value.trim(),
          maxRam: $("#jvm-max-ram").value.trim()
        })
      });
      $("#jvm-raw-editor").value = data.rawContent || "";
      toast(`RAM updated to ${data.minRam} – ${data.maxRam}. Restart server to apply.`);
    } catch (err) {
      toast(err.message, true);
    }
  });

  $("#jvm-save-raw-btn").addEventListener("click", async () => {
    try {
      const data = await api("/api/jvm", {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          useRaw: true,
          rawContent: $("#jvm-raw-editor").value
        })
      });
      $("#jvm-min-ram").value = data.minRam;
      $("#jvm-max-ram").value = data.maxRam;
      toast("user_jvm_args.txt saved!");
    } catch (err) {
      toast(err.message, true);
    }
  });

  $("#eula-save-btn").addEventListener("click", async () => {
    try {
      await api("/api/eula", {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ accepted: $("#eula-checkbox").checked })
      });
      await loadJvm();
      toast("eula.txt updated.");
    } catch (err) {
      toast(err.message, true);
    }
  });

  // ==================== PLAYERS ====================

  $$("[data-player-tab]").forEach((btn) => {
    btn.addEventListener("click", () => {
      const t = btn.dataset.playerTab;
      $$("[data-player-tab]").forEach((b) => b.classList.toggle("active", b === btn));
      $$(".player-pane").forEach((p) => p.classList.toggle("active", p.id === `pane-${t}`));
    });
  });

  async function loadPlayers() {
    const [data, onlineData] = await Promise.all([
      api("/api/players"),
      api("/api/players/online")
    ]);
    renderPlayers(data);
    renderOnlinePlayers(onlineData);
  }

  async function loadOnlinePlayers() {
    const onlineData = await api("/api/players/online");
    renderOnlinePlayers(onlineData);
  }

  function renderOnlinePlayers(onlineData) {
    if (!onlineData) return;

    const count = onlineData.onlineCount ?? 0;
    const max = onlineData.maxPlayers ?? 0;
    const players = onlineData.players || [];

    $("#count-online").textContent = count;

    const countBadge = $("#online-players-count-badge");
    countBadge.textContent = `Online: ${count} / ${max}`;
    countBadge.className = onlineData.serverOnline
      ? (count > 0 ? "badge badge-success" : "badge badge-info")
      : "badge badge-danger";

    const srcBadge = $("#online-players-source-badge");
    if (onlineData.source === "rcon") {
      srcBadge.textContent = "Source: RCON (Full List)";
      srcBadge.className = "badge badge-success";
    } else if (onlineData.source === "ping") {
      srcBadge.textContent = "Source: Server Ping";
      srcBadge.className = "badge badge-warning";
    } else {
      srcBadge.textContent = "Server Offline";
      srcBadge.className = "badge badge-muted";
    }

    const container = $("#online-players-table");
    if (!onlineData.serverOnline) {
      container.innerHTML = `<div class="empty-state">Minecraft server is currently offline or unreachable.</div>`;
      return;
    }

    if (players.length === 0) {
      container.innerHTML = count > 0
        ? `<div class="empty-state">${count} player(s) are online, but player names are hidden in Server Ping. Enable RCON to display the full live player list.</div>`
        : `<div class="empty-state">No players are currently online (0 / ${max}).</div>`;
      return;
    }

    container.innerHTML = `<table class="data-table">
      <thead><tr><th>Player</th><th>UUID</th><th>Roles</th><th></th></tr></thead>
      <tbody>
        ${players.map((p) => {
          const roles = [
            p.isOp ? `<span class="badge badge-success">OP Lv.${p.opLevel ?? 4}</span>` : "",
            p.isWhitelisted ? `<span class="badge badge-info">Whitelisted</span>` : ""
          ].filter(Boolean).join(" ") || `<span class="muted">Player</span>`;

          return `
            <tr>
              <td>
                <div style="display:flex;align-items:center;gap:8px">
                  <span class="dot dot-online"></span>
                  <strong>${escapeHtml(p.name)}</strong>
                </div>
              </td>
              <td>${p.uuid ? `<code>${escapeHtml(p.uuid)}</code>` : `<span class="muted">--</span>`}</td>
              <td>${roles}</td>
              <td class="table-actions">
                ${onlineData.rconConnected
                  ? `<button class="btn btn-secondary btn-sm" data-kick-online="${escapeHtml(p.name)}">Kick</button>`
                  : ""}
                ${p.isOp
                  ? `<button class="btn btn-secondary btn-sm" data-deop-online="${escapeHtml(p.name)}">Deop</button>`
                  : `<button class="btn btn-secondary btn-sm" data-op-online="${escapeHtml(p.name)}">Make OP</button>`}
                <button class="btn btn-danger btn-sm" data-ban-online="${escapeHtml(p.name)}">Ban</button>
              </td>
            </tr>`;
        }).join("")}
      </tbody>
    </table>`;

    $$("[data-kick-online]").forEach((b) => b.addEventListener("click", async () => {
      const name = b.dataset.kickOnline;
      const reason = prompt(`Kick "${name}" from the server?\nOptional reason:`, "Kicked by an administrator");
      if (reason === null) return;
      try {
        const res = await api("/api/players/kick", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ name, reason })
        });
        if (res.success) {
          toast(`Kicked ${name}.`);
          setTimeout(() => loadOnlinePlayers().catch(() => {}), 600);
        } else {
          toast(res.error || "Kick failed.", true);
        }
      } catch (err) { toast(err.message, true); }
    }));

    $$("[data-op-online]").forEach((b) => b.addEventListener("click", async () => {
      const name = b.dataset.opOnline;
      if (!confirm(`Grant Operator (Level 4) to "${name}"?`)) return;
      try {
        await api("/api/players/ops", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ name, level: 4, bypassesPlayerLimit: false })
        });
        await loadPlayers();
        toast(`Granted OP to ${name}.`);
      } catch (err) { toast(err.message, true); }
    }));

    $$("[data-deop-online]").forEach((b) => b.addEventListener("click", async () => {
      const name = b.dataset.deopOnline;
      if (!confirm(`Remove Operator from "${name}"?`)) return;
      try {
        await api(`/api/players/ops/${encodeURIComponent(name)}`, { method: "DELETE" });
        await loadPlayers();
        toast(`Removed OP from ${name}.`);
      } catch (err) { toast(err.message, true); }
    }));

    $$("[data-ban-online]").forEach((b) => b.addEventListener("click", async () => {
      const name = b.dataset.banOnline;
      const reason = prompt(`Ban "${name}" from the server?\nOptional reason:`, "Banned by an operator.");
      if (reason === null) return;
      try {
        await api("/api/players/bans", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ name, reason: reason || null })
        });
        await loadPlayers();
        toast(`Banned ${name}.`);
      } catch (err) { toast(err.message, true); }
    }));
  }

  $("#refresh-online-players-btn").addEventListener("click", () => {
    loadOnlinePlayers().catch((err) => toast(err.message, true));
  });

  function renderPlayers(data) {
    $("#count-whitelist").textContent = data.whitelist.length;
    $("#count-ops").textContent = data.ops.length;
    $("#count-bans").textContent = data.bannedPlayers.length;
    $("#count-banips").textContent = data.bannedIps.length;
    $("#players-mode-badge").textContent = `Whitelist: ${data.whitelistEnabled ? "ON" : "OFF"} • ${data.onlineMode ? "Online" : "Offline"} Mode`;

    $("#whitelist-table").innerHTML = data.whitelist.length === 0
      ? `<div class="empty-state">Whitelist is empty.</div>`
      : `<table class="data-table">
          <thead><tr><th>Player</th><th>UUID</th><th></th></tr></thead>
          <tbody>
            ${data.whitelist.map((p) => `
              <tr>
                <td><strong>${escapeHtml(p.name)}</strong></td>
                <td><code>${escapeHtml(p.uuid)}</code></td>
                <td class="table-actions">
                  <button class="btn btn-danger btn-sm" data-rm-whitelist="${escapeHtml(p.name)}">Remove</button>
                </td>
              </tr>`).join("")}
          </tbody>
        </table>`;

    $("#ops-table").innerHTML = data.ops.length === 0
      ? `<div class="empty-state">No operators configured.</div>`
      : `<table class="data-table">
          <thead><tr><th>Player</th><th>Level</th><th>Bypass Limit</th><th>UUID</th><th></th></tr></thead>
          <tbody>
            ${data.ops.map((p) => `
              <tr>
                <td><strong>${escapeHtml(p.name)}</strong></td>
                <td><span class="badge badge-success">Level ${p.level}</span></td>
                <td>${p.bypassesPlayerLimit ? "Yes" : "No"}</td>
                <td><code>${escapeHtml(p.uuid)}</code></td>
                <td class="table-actions">
                  <button class="btn btn-danger btn-sm" data-rm-op="${escapeHtml(p.name)}">Deop</button>
                </td>
              </tr>`).join("")}
          </tbody>
        </table>`;

    $("#bans-table").innerHTML = data.bannedPlayers.length === 0
      ? `<div class="empty-state">No banned players.</div>`
      : `<table class="data-table">
          <thead><tr><th>Player</th><th>Reason</th><th>Created</th><th></th></tr></thead>
          <tbody>
            ${data.bannedPlayers.map((p) => `
              <tr>
                <td><strong>${escapeHtml(p.name)}</strong></td>
                <td>${escapeHtml(p.reason)}</td>
                <td class="muted">${escapeHtml(p.created)}</td>
                <td class="table-actions">
                  <button class="btn btn-secondary btn-sm" data-unban-player="${escapeHtml(p.name)}">Pardon</button>
                </td>
              </tr>`).join("")}
          </tbody>
        </table>`;

    $("#banips-table").innerHTML = data.bannedIps.length === 0
      ? `<div class="empty-state">No banned IPs.</div>`
      : `<table class="data-table">
          <thead><tr><th>IP Address</th><th>Reason</th><th>Created</th><th></th></tr></thead>
          <tbody>
            ${data.bannedIps.map((p) => `
              <tr>
                <td><code>${escapeHtml(p.ip)}</code></td>
                <td>${escapeHtml(p.reason)}</td>
                <td class="muted">${escapeHtml(p.created)}</td>
                <td class="table-actions">
                  <button class="btn btn-secondary btn-sm" data-unban-ip="${escapeHtml(p.ip)}">Unban IP</button>
                </td>
              </tr>`).join("")}
          </tbody>
        </table>`;

    $$("[data-rm-whitelist]").forEach((b) => b.addEventListener("click", async () => {
      const res = await api(`/api/players/whitelist/${encodeURIComponent(b.dataset.rmWhitelist)}`, { method: "DELETE" });
      renderPlayers(res.data);
      toast(`Removed ${b.dataset.rmWhitelist} from whitelist.`);
    }));

    $$("[data-rm-op]").forEach((b) => b.addEventListener("click", async () => {
      const res = await api(`/api/players/ops/${encodeURIComponent(b.dataset.rmOp)}`, { method: "DELETE" });
      renderPlayers(res.data);
      toast(`Removed OP from ${b.dataset.rmOp}.`);
    }));

    $$("[data-unban-player]").forEach((b) => b.addEventListener("click", async () => {
      const res = await api(`/api/players/bans/${encodeURIComponent(b.dataset.unbanPlayer)}`, { method: "DELETE" });
      renderPlayers(res.data);
      toast(`Pardoned ${b.dataset.unbanPlayer}.`);
    }));

    $$("[data-unban-ip]").forEach((b) => b.addEventListener("click", async () => {
      const res = await api(`/api/players/ban-ips/${encodeURIComponent(b.dataset.unbanIp)}`, { method: "DELETE" });
      renderPlayers(res.data);
      toast(`Unbanned IP ${b.dataset.unbanIp}.`);
    }));
  }

  $("#whitelist-add-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const name = $("#whitelist-name").value.trim();
    if (!name) return;
    try {
      const res = await api("/api/players/whitelist", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ name })
      });
      $("#whitelist-name").value = "";
      renderPlayers(res.data);
      toast(`Added ${name} to whitelist.`);
    } catch (err) { toast(err.message, true); }
  });

  $("#ops-add-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const name = $("#ops-name").value.trim();
    if (!name) return;
    try {
      const res = await api("/api/players/ops", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          name,
          level: parseInt($("#ops-level").value, 10),
          bypassesPlayerLimit: $("#ops-bypass").checked
        })
      });
      $("#ops-name").value = "";
      renderPlayers(res.data);
      toast(`Granted OP to ${name}.`);
    } catch (err) { toast(err.message, true); }
  });

  $("#bans-add-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const name = $("#bans-name").value.trim();
    if (!name) return;
    try {
      const res = await api("/api/players/bans", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ name, reason: $("#bans-reason").value.trim() || null })
      });
      $("#bans-name").value = "";
      $("#bans-reason").value = "";
      renderPlayers(res.data);
      toast(`Banned ${name}.`);
    } catch (err) { toast(err.message, true); }
  });

  $("#banips-add-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const ip = $("#banips-ip").value.trim();
    if (!ip) return;
    try {
      const res = await api("/api/players/ban-ips", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ ip, reason: $("#banips-reason").value.trim() || null })
      });
      $("#banips-ip").value = "";
      $("#banips-reason").value = "";
      renderPlayers(res.data);
      toast(`Banned IP ${ip}.`);
    } catch (err) { toast(err.message, true); }
  });

  // ==================== WORLDS ====================

  async function loadWorlds() {
    state.worldsData = await api("/api/worlds");
    renderWorlds();
  }

  function renderWorlds() {
    const data = state.worldsData;
    if (!data) return;

    $("#worlds-active-badge").textContent = `Active: ${data.activeLevelName || "world"}`;
    $("#worlds-limit-hint").textContent = `Max upload size: ${data.maxWorldUploadMb || 1024} MB`;

    const worlds = data.worlds || [];
    $("#worlds-table").innerHTML = worlds.length === 0
      ? `<div class="empty-state">No world folders found yet. Upload a world <code>.zip</code> above or start the Minecraft server once to generate one.</div>`
      : `<table class="data-table">
          <thead><tr><th>World</th><th>Dimensions</th><th>Size</th><th>Modified</th><th></th></tr></thead>
          <tbody>
            ${worlds.map((w) => {
              const dims = [
                w.hasLevelDat ? `<span class="badge badge-success">Overworld</span>` : `<span class="badge badge-warning">No level.dat</span>`,
                w.hasNether ? `<span class="badge badge-muted">Nether</span>` : "",
                w.hasEnd ? `<span class="badge badge-muted">The End</span>` : ""
              ].filter(Boolean).join("");
              return `
                <tr>
                  <td>
                    <div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap">
                      <strong>${escapeHtml(w.name)}</strong>
                      ${w.isActive ? `<span class="badge badge-success">Active (level-name)</span>` : `<span class="badge badge-muted">Inactive</span>`}
                    </div>
                  </td>
                  <td><div class="dim-badges">${dims}</div></td>
                  <td>${formatBytes(w.sizeBytes)}</td>
                  <td class="muted">${formatDate(w.lastModified)}</td>
                  <td class="table-actions">
                    ${w.isActive ? "" : `<button class="btn btn-primary btn-sm" data-activate-world="${escapeHtml(w.name)}">Set Active</button>`}
                    <a class="btn btn-secondary btn-sm" href="/api/worlds/${encodeURIComponent(w.name)}/download">Download .zip</a>
                    ${w.isActive ? "" : `<button class="btn btn-danger btn-sm" data-del-world="${escapeHtml(w.name)}">Delete</button>`}
                  </td>
                </tr>`;
            }).join("")}
          </tbody>
        </table>`;

    $$("[data-activate-world]").forEach((btn) => btn.addEventListener("click", async () => {
      const name = btn.dataset.activateWorld;
      if (!confirm(`Set "${name}" as the active world (level-name) in server.properties?`)) return;
      try {
        await api(`/api/worlds/${encodeURIComponent(name)}/activate`, { method: "POST" });
        await loadWorlds();
        showWorldsRestartBanner(name);
        toast(`Active world set to "${name}". Restart the Minecraft server to load it.`);
      } catch (err) { toast(err.message, true); }
    }));

    $$("[data-del-world]").forEach((btn) => btn.addEventListener("click", async () => {
      const name = btn.dataset.delWorld;
      if (!confirm(`Permanently delete world folder "${name}"? This cannot be undone!`)) return;
      try {
        await api(`/api/worlds/${encodeURIComponent(name)}`, { method: "DELETE" });
        await loadWorlds();
        toast(`Deleted world "${name}".`);
      } catch (err) { toast(err.message, true); }
    }));
  }

  function showWorldsRestartBanner(worldName) {
    const banner = $("#worlds-restart-banner");
    const text = $("#worlds-restart-text");
    if (!banner) return;
    if (text) {
      text.innerHTML = `World <strong>${escapeHtml(worldName)}</strong> is set as active (<code>level-name</code>). <strong>Restart the Minecraft server</strong> for players to load this world.`;
    }
    banner.classList.remove("hidden");
  }

  function setWorldProgress(visible, statusText = "", pct = 0) {
    const box = $("#world-upload-progress");
    box.classList.toggle("hidden", !visible);
    if (visible) {
      $("#world-upload-status").textContent = statusText;
      $("#world-upload-percent").textContent = `${Math.round(pct)}%`;
      $("#world-upload-bar").style.width = `${Math.min(100, Math.max(0, pct))}%`;
    }
  }

  async function uploadWorldZip(file) {
    if (state.worldUploading) {
      toast("A world upload is already in progress.", true);
      return;
    }

    if (!file || !file.name.toLowerCase().endsWith(".zip")) {
      toast("Please select a .zip archive containing your Minecraft world (with level.dat).", true);
      return;
    }

    const targetWorldName = ($("#world-target-name").value || "").trim();
    const activate = $("#world-activate-check").checked;
    const backupExisting = $("#world-backup-check").checked;

    state.worldUploading = true;
    let uploadId = null;

    try {
      setWorldProgress(true, `Initializing upload for ${file.name}...`, 2);
      const init = await api("/api/worlds/upload/init", { method: "POST" });
      uploadId = init.uploadId;
      const chunkSize = init.chunkSizeBytes || (32 * 1024 * 1024);
      const maxBytes = (init.maxWorldUploadMb || 1024) * 1024 * 1024;

      if (file.size > maxBytes) {
        throw new Error(`World archive (${formatBytes(file.size)}) exceeds the ${init.maxWorldUploadMb} MB limit.`);
      }

      let offset = 0;
      while (offset < file.size) {
        const end = Math.min(offset + chunkSize, file.size);
        const chunk = file.slice(offset, end);
        const pct = Math.round((offset / file.size) * 85);
        setWorldProgress(
          true,
          `Uploading ${file.name} (${formatBytes(offset)} / ${formatBytes(file.size)})...`,
          pct
        );

        await api(`/api/worlds/upload/${encodeURIComponent(uploadId)}/chunk`, {
          method: "POST",
          headers: { "Content-Type": "application/octet-stream" },
          body: chunk
        });

        offset = end;
      }

      setWorldProgress(true, "Extracting and verifying world archive (level.dat)...", 92);
      const result = await api(`/api/worlds/upload/${encodeURIComponent(uploadId)}/complete`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          fileName: file.name,
          worldName: targetWorldName || null,
          activate,
          backupExisting
        })
      });

      uploadId = null; // completed & cleaned up server-side
      setWorldProgress(true, "Upload complete!", 100);
      $("#world-target-name").value = "";
      toast(result.message);
      if (result.activated && result.world && result.world.name) {
        showWorldsRestartBanner(result.world.name);
      }
      await loadWorlds();
      setTimeout(() => setWorldProgress(false), 1800);
    } catch (err) {
      if (uploadId) {
        api(`/api/worlds/upload/${encodeURIComponent(uploadId)}`, { method: "DELETE" }).catch(() => {});
      }
      setWorldProgress(false);
      toast(`World upload failed: ${err.message}`, true);
    } finally {
      state.worldUploading = false;
    }
  }

  $("#world-upload-input").addEventListener("change", (e) => {
    if (e.target.files && e.target.files.length > 0) {
      uploadWorldZip(e.target.files[0]);
      e.target.value = "";
    }
  });

  const worldDropzone = $("#world-dropzone");
  worldDropzone.addEventListener("dragover", (e) => {
    e.preventDefault();
    worldDropzone.classList.add("dragover");
  });
  worldDropzone.addEventListener("dragleave", () => worldDropzone.classList.remove("dragover"));
  worldDropzone.addEventListener("drop", (e) => {
    e.preventDefault();
    worldDropzone.classList.remove("dragover");
    if (e.dataTransfer.files && e.dataTransfer.files.length > 0) {
      uploadWorldZip(e.dataTransfer.files[0]);
    }
  });

  // ==================== MODS ====================

  async function loadMods() {
    state.mods = await api("/api/mods");
    renderMods();
  }

  function renderMods() {
    const enabledCount = state.mods.filter((m) => m.enabled).length;
    const disabledCount = state.mods.length - enabledCount;
    $("#mods-count-on").textContent = enabledCount;
    $("#mods-count-all").textContent = state.mods.length;
    $("#mods-count-off").textContent = disabledCount;

    const filter = ($("#mods-search").value || "").trim().toLowerCase();
    const filtered = state.mods.filter((m) => {
      if (state.modsFilter === "enabled" && !m.enabled) return false;
      if (state.modsFilter === "disabled" && m.enabled) return false;
      if (!filter) return true;
      return (
        (m.fileName || "").toLowerCase().includes(filter) ||
        (m.displayName || "").toLowerCase().includes(filter) ||
        (m.modId || "").toLowerCase().includes(filter) ||
        (m.version || "").toLowerCase().includes(filter)
      );
    });

    const emptyMsg = state.modsFilter === "enabled"
      ? `No mods are currently ON in <code>mods/</code>.`
      : state.modsFilter === "disabled"
        ? `No disabled mods in <code>mods/</code>.`
        : `No mods found in <code>mods/</code>.`;

    $("#mods-table").innerHTML = filtered.length === 0
      ? `<div class="empty-state">${emptyMsg}</div>`
      : `<table class="data-table">
          <thead><tr><th>Mod</th><th>Status</th><th>Size</th><th>Modified</th><th></th></tr></thead>
          <tbody>
            ${filtered.map((m) => {
              const metaBadges = [
                m.version ? `<span class="badge badge-info">v${escapeHtml(m.version)}</span>` : "",
                m.loader ? `<span class="badge badge-muted">${escapeHtml(m.loader)}</span>` : "",
                m.modId ? `<code>${escapeHtml(m.modId)}</code>` : ""
              ].filter(Boolean).join("");
              return `
                <tr>
                  <td>
                    <strong>${escapeHtml(m.displayName)}</strong>
                    ${metaBadges ? `<div class="mod-meta-row">${metaBadges}</div>` : ""}
                    <div class="muted" style="font-size:11px;margin-top:2px">${escapeHtml(m.fileName)}</div>
                  </td>
                  <td><span class="badge ${m.enabled ? "badge-success" : "badge-muted"}">${m.enabled ? "ON" : "OFF"}</span></td>
                  <td>${formatBytes(m.sizeBytes)}</td>
                  <td class="muted">${formatDate(m.lastModified)}</td>
                  <td class="table-actions">
                    <button class="btn btn-secondary btn-sm" data-toggle-mod="${escapeHtml(m.fileName)}">${m.enabled ? "Turn OFF" : "Turn ON"}</button>
                    <button class="btn btn-danger btn-sm" data-del-mod="${escapeHtml(m.fileName)}">Delete</button>
                  </td>
                </tr>`;
            }).join("")}
          </tbody>
        </table>`;

    $$("[data-toggle-mod]").forEach((b) => b.addEventListener("click", async () => {
      try {
        await api(`/api/mods/${encodeURIComponent(b.dataset.toggleMod)}/toggle`, { method: "POST" });
        await loadMods();
        toast("Mod status updated. Restart server to apply.");
      } catch (err) { toast(err.message, true); }
    }));

    $$("[data-del-mod]").forEach((b) => b.addEventListener("click", async () => {
      const name = b.dataset.delMod;
      if (!confirm(`Delete mod "${name}" permanently?`)) return;
      try {
        await api(`/api/mods/${encodeURIComponent(name)}`, { method: "DELETE" });
        await loadMods();
        toast(`Deleted ${name}.`);
      } catch (err) { toast(err.message, true); }
    }));
  }

  $$("[data-mods-filter]").forEach((btn) => {
    btn.addEventListener("click", () => {
      state.modsFilter = btn.dataset.modsFilter;
      $$("[data-mods-filter]").forEach((b) => b.classList.toggle("active", b === btn));
      renderMods();
    });
  });

  $("#mods-search").addEventListener("input", renderMods);

  function setModProgress(visible, statusText = "", pct = 0) {
    const box = $("#mod-upload-progress");
    box.classList.toggle("hidden", !visible);
    if (visible) {
      $("#mod-upload-status").textContent = statusText;
      $("#mod-upload-percent").textContent = `${Math.round(pct)}%`;
      $("#mod-upload-bar").style.width = `${Math.min(100, Math.max(0, pct))}%`;
    }
  }

  async function uploadModFiles(fileList) {
    const files = Array.from(fileList || []);
    if (files.length === 0) return;

    let completed = 0;
    for (const file of files) {
      const pct = Math.round((completed / files.length) * 100);
      setModProgress(true, `Uploading ${file.name} (${completed + 1}/${files.length})...`, pct);

      const fd = new FormData();
      fd.append("file", file);

      try {
        if (file.name.toLowerCase().endsWith(".zip")) {
          const res = await api("/api/mods/upload-pack", { method: "POST", body: fd });
          toast(`Extracted ${res.count} mod(s) from ${file.name}.`);
        } else {
          await api("/api/mods/upload", { method: "POST", body: fd });
          toast(`Uploaded ${file.name}.`);
        }
      } catch (err) {
        toast(`Upload failed (${file.name}): ${err.message}`, true);
      }

      completed++;
    }

    setModProgress(true, "Finished uploading mods.", 100);
    await loadMods();
    setTimeout(() => setModProgress(false), 1200);
  }

  $("#mod-upload-input").addEventListener("change", (e) => {
    if (e.target.files && e.target.files.length > 0) {
      uploadModFiles(e.target.files);
      e.target.value = "";
    }
  });

  $("#modpack-upload-input").addEventListener("change", (e) => {
    if (e.target.files && e.target.files.length > 0) {
      uploadModFiles(e.target.files);
      e.target.value = "";
    }
  });

  const dropzone = $("#mod-dropzone");
  dropzone.addEventListener("dragover", (e) => {
    e.preventDefault();
    dropzone.classList.add("dragover");
  });
  dropzone.addEventListener("dragleave", () => dropzone.classList.remove("dragover"));
  dropzone.addEventListener("drop", (e) => {
    e.preventDefault();
    dropzone.classList.remove("dragover");
    if (e.dataTransfer.files && e.dataTransfer.files.length > 0) {
      uploadModFiles(e.dataTransfer.files);
    }
  });

  // ==================== MOD CONFIGS ====================

  async function loadConfigsList() {
    state.configs = await api("/api/configs");
    renderConfigsList();
  }

  function renderConfigsList() {
    const filter = ($("#configs-search").value || "").trim().toLowerCase();
    const list = state.configs.filter((f) => !filter || f.relativePath.toLowerCase().includes(filter));

    $("#configs-list").innerHTML = list.length === 0
      ? `<div class="muted" style="padding:12px;font-size:12px">No config files found in <code>config/</code> yet. Start the Minecraft server once to generate mod configs.</div>`
      : list.map((f) => `
          <button class="file-item ${f.relativePath === state.activeConfigPath ? "active" : ""}" data-cfg-path="${escapeHtml(f.relativePath)}">
            ${escapeHtml(f.relativePath)}
          </button>`).join("");

    $$("[data-cfg-path]").forEach((btn) => btn.addEventListener("click", () => openConfigFile(btn.dataset.cfgPath)));
  }

  $("#configs-search").addEventListener("input", renderConfigsList);

  async function openConfigFile(relPath) {
    try {
      const data = await api(`/api/configs/file?path=${encodeURIComponent(relPath)}`);
      state.activeConfigPath = data.relativePath;
      $("#config-editor-title").textContent = data.relativePath;
      $("#config-editor").value = data.content;
      $("#config-editor").disabled = false;
      $("#config-save-btn").disabled = false;
      renderConfigsList();
    } catch (err) {
      toast(err.message, true);
    }
  }

  $("#config-save-btn").addEventListener("click", async () => {
    if (!state.activeConfigPath) return;
    try {
      await api("/api/configs/file", {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          relativePath: state.activeConfigPath,
          content: $("#config-editor").value
        })
      });
      toast(`Saved config/${state.activeConfigPath}.`);
    } catch (err) {
      toast(err.message, true);
    }
  });

  // ==================== CONSOLE & LOGS ====================

  async function loadConsoleAndLogs() {
    await loadLogs();
  }

  function appendTerminalLine(text, cls = "") {
    const box = $("#rcon-output");
    const div = document.createElement("div");
    div.className = `term-line ${cls}`;
    div.textContent = stripMcFormatting(text);
    box.appendChild(div);
    box.scrollTop = box.scrollHeight;
  }

  async function sendRconCommand(cmd) {
    const clean = (cmd || "").trim();
    if (!clean) return;

    state.rconHistory.unshift(clean);
    state.rconHistory = state.rconHistory.slice(0, 50);
    state.rconHistoryIdx = -1;

    appendTerminalLine(`> ${clean}`, "term-cmd");
    try {
      const res = await api("/api/rcon/command", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ command: clean })
      });
      if (res.success) {
        appendTerminalLine(res.output || "(command succeeded with no output)");
      } else {
        appendTerminalLine(res.error || "RCON error", "term-err");
      }
    } catch (err) {
      appendTerminalLine(err.message, "term-err");
    }
  }

  $("#rcon-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const input = $("#rcon-input");
    const cmd = input.value;
    input.value = "";
    await sendRconCommand(cmd);
  });

  $("#rcon-input").addEventListener("keydown", (e) => {
    if (e.key === "ArrowUp" && state.rconHistory.length > 0) {
      e.preventDefault();
      state.rconHistoryIdx = Math.min(state.rconHistoryIdx + 1, state.rconHistory.length - 1);
      e.target.value = state.rconHistory[state.rconHistoryIdx];
    } else if (e.key === "ArrowDown") {
      e.preventDefault();
      state.rconHistoryIdx = Math.max(state.rconHistoryIdx - 1, -1);
      e.target.value = state.rconHistoryIdx === -1 ? "" : state.rconHistory[state.rconHistoryIdx];
    }
  });

  $$("[data-rcon-preset]").forEach((btn) => {
    btn.addEventListener("click", () => sendRconCommand(btn.dataset.rconPreset));
  });

  async function loadLogs() {
    const selectedFile = $("#logs-file-select").value || "latest.log";
    const data = await api(`/api/logs?file=${encodeURIComponent(selectedFile)}&lines=350`);

    const select = $("#logs-file-select");
    const files = data.availableFiles || [];
    if (files.length === 0) {
      select.innerHTML = `<option value="latest.log">latest.log (not created yet)</option>`;
    } else {
      select.innerHTML = files
        .map((f) => `<option value="${escapeHtml(f.name)}" ${f.name === data.fileName ? "selected" : ""}>${escapeHtml(f.name)} (${formatBytes(f.sizeBytes)})</option>`)
        .join("");
    }

    state.allLogLines = data.lines || [];
    renderLogLines();
  }

  function renderLogLines() {
    const level = $("#logs-level-filter").value;
    const lines = level
      ? state.allLogLines.filter((l) => l.includes(`/${level}]`) || l.includes(`[${level}]`))
      : state.allLogLines;

    const viewer = $("#logs-viewer");
    if (lines.length === 0) {
      viewer.innerHTML = `<div class="muted">No log lines available yet.</div>`;
      return;
    }

    viewer.innerHTML = lines.map((line) => {
      let cls = "";
      if (line.includes("/ERROR]") || line.includes("Exception")) cls = "term-err";
      else if (line.includes("/WARN]")) cls = "term-warn";
      return `<div class="term-line ${cls}">${escapeHtml(line)}</div>`;
    }).join("");
    viewer.scrollTop = viewer.scrollHeight;
  }

  $("#logs-file-select").addEventListener("change", loadLogs);
  $("#logs-level-filter").addEventListener("change", renderLogLines);
  $("#logs-refresh-btn").addEventListener("click", loadLogs);

  $("#logs-auto-refresh").addEventListener("change", (e) => {
    if (state.logsTimer) clearInterval(state.logsTimer);
    state.logsTimer = null;
    if (e.target.checked) {
      state.logsTimer = setInterval(() => {
        if (state.activeTab === "console") loadLogs().catch(() => {});
      }, 5000);
    }
  });

  // ==================== BACKUPS ====================

  async function loadBackups() {
    const backups = await api("/api/backups");
    $("#backups-table").innerHTML = backups.length === 0
      ? `<div class="empty-state">No backups created yet. Click <strong>Create Backup Now</strong> to create one.</div>`
      : `<table class="data-table">
          <thead><tr><th>Archive</th><th>Size</th><th>Created</th><th></th></tr></thead>
          <tbody>
            ${backups.map((b) => `
              <tr>
                <td><code>${escapeHtml(b.fileName)}</code></td>
                <td>${formatBytes(b.sizeBytes)}</td>
                <td class="muted">${formatDate(b.createdAt)}</td>
                <td class="table-actions">
                  <a class="btn btn-secondary btn-sm" href="/api/backups/${encodeURIComponent(b.fileName)}/download">Download</a>
                  <button class="btn btn-danger btn-sm" data-del-backup="${escapeHtml(b.fileName)}">Delete</button>
                </td>
              </tr>`).join("")}
          </tbody>
        </table>`;

    $$("[data-del-backup]").forEach((b) => b.addEventListener("click", async () => {
      const name = b.dataset.delBackup;
      if (!confirm(`Delete backup "${name}" permanently?`)) return;
      try {
        await api(`/api/backups/${encodeURIComponent(name)}`, { method: "DELETE" });
        await loadBackups();
        toast(`Deleted backup ${name}.`);
      } catch (err) { toast(err.message, true); }
    }));
  }

  async function triggerBackup() {
    const btn = $("#create-backup-btn");
    const dashBtn = $("#dash-backup-btn");
    if (btn) btn.disabled = true;
    if (dashBtn) dashBtn.disabled = true;
    toast("Creating backup archive...");

    try {
      const res = await api("/api/backups", { method: "POST" });
      toast(`${res.message} (${formatBytes(res.backup.sizeBytes)})`);
      if (state.activeTab === "backups") await loadBackups();
      if (state.activeTab === "dashboard") await loadDashboard();
    } catch (err) {
      toast(err.message, true);
    } finally {
      if (btn) btn.disabled = false;
      if (dashBtn) dashBtn.disabled = false;
    }
  }

  $("#create-backup-btn").addEventListener("click", triggerBackup);

  // ==================== POLLING TIMERS ====================

  function startTimers() {
    stopTimers();
    state.statusTimer = setInterval(async () => {
      try {
        const status = await api("/api/status");
        updateStatusWidgets(status);
        if (state.activeTab === "players") {
          await loadOnlinePlayers();
        }
      } catch { /* ignore background poll error */ }
    }, 15000);
  }

  function stopTimers() {
    if (state.statusTimer) clearInterval(state.statusTimer);
    if (state.logsTimer) clearInterval(state.logsTimer);
    if (fastPollTimer) clearInterval(fastPollTimer);
    state.statusTimer = null;
    state.logsTimer = null;
    fastPollTimer = null;
  }

  // Boot
  checkAuth();
})();
