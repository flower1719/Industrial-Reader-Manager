// 读码器采集控制台 — 原生 ES6 模块

const MAX_LIVE_LOGS = 500;
const SYNC_INTERVAL_MS = 10000;
const AUTH_TIMEOUT_MS = 10000;
const SESSION_CHECK_MS = 3000;

const CONNECTION_STATE_META = {
  Disabled: { label: "已停用", dot: "dot-disabled" },
  Disconnected: { label: "已断开", dot: "dot-disconnected" },
  Connecting: { label: "连接中", dot: "dot-connecting" },
  Connected: { label: "在线", dot: "dot-connected" },
  Reconnecting: { label: "断开重连", dot: "dot-reconnecting" },
  Faulted: { label: "异常故障", dot: "dot-faulted" }
};

const PROBE_STATUS_META = {
  Success: { label: "连通正常", tone: "ok" },
  DnsFailed: { label: "DNS 解析失败", tone: "error" },
  NetworkUnreachable: { label: "路由/网络不可达", tone: "error" },
  HostUnreachable: { label: "目标主机不可达", tone: "error" },
  ConnectTimeout: { label: "连接超时", tone: "warn" },
  ConnectionRefused: { label: "端口连接被拒", tone: "warn" },
  LocalBindFailed: { label: "出口网卡绑定失败", tone: "error" },
  UnknownError: { label: "未知网络错误", tone: "error" }
};

const TAIL_PRESETS = ["\\r\\n", "\\n", "\\r", ""];

const state = {
  initialized: true,
  authenticated: false,
  expiresAt: null,
  activeView: "devices", // "devices" | "logs" | "database"
  activeLogTab: "live",  // "live" | "history" | "files"
  historyMode: "barcodes", // "barcodes" | "events"

  devices: [],
  protocols: ["Generic.TcpClient"],
  networkInterfaces: [],
  health: null,
  dbConfig: null,
  dbDirty: false,
  dbBusy: false,
  session: 0,
  deviceLoadId: 0,
  healthLoadId: 0,

  // Device layout and filters
  deviceLayout: "list",
  deviceLoadStatus: "loading",
  filterZone: "",
  filterState: "",
  filterSearch: "",

  // Edit / probe / import modal states
  detailDeviceId: null,
  editingDeviceId: null,
  editingLegacyDedup: null,
  probeSingleDeviceId: null,
  importParsedDevices: null,
  confirmHandler: null,
  sqlServerTestResult: null,
  sqlServerTesting: false,

  // SSE & live logs
  sse: null,
  sseFilterDeviceId: "",
  sseStatus: "disconnected", // "connecting" | "connected" | "error" | "disconnected"
  sseReconnectTimer: null,
  sseRetryDelayMs: 1500,
  liveLogs: [],
  livePaused: false,
  livePausedBuffer: [],
  livePausedNewCount: 0,
  liveShowHex: false,

  // History query state
  historyPage: 1,
  historyPageSize: 50,
  historyTotalCount: 0,
  historyLoadedOnce: false,

  // Files state
  filesLoadedOnce: false,

  // Timers & RAF handles
  lockoutTimer: null,
  lockoutRemaining: 0,
  syncTimer: null,
  deviceRenderScheduled: false,
  liveRenderScheduled: false
};

// ==================== Helpers ====================
function $(id) {
  return document.getElementById(id);
}

function observeSize(element, callback) {
  if (typeof ResizeObserver === "function") {
    new ResizeObserver(callback).observe(element);
  } else {
    window.addEventListener("resize", callback);
    callback();
  }
}

function escapeHtml(value) {
  if (value === null || value === undefined) return "";
  return String(value)
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

function normalizeStateKey(raw) {
  if (!raw) return "Disconnected";
  const key = Object.keys(CONNECTION_STATE_META).find(
    (k) => k.toLowerCase() === String(raw).toLowerCase()
  );
  return key || "Disconnected";
}

function getStateMeta(raw) {
  const key = normalizeStateKey(raw);
  return { key, ...CONNECTION_STATE_META[key] };
}

function getProbeMeta(raw) {
  const key = Object.keys(PROBE_STATUS_META).find(
    (k) => k.toLowerCase() === String(raw || "").toLowerCase()
  );
  return key ? { key, ...PROBE_STATUS_META[key] } : { key: "UnknownError", ...PROBE_STATUS_META.UnknownError };
}

function formatDateTime(iso, shortTimeOnly = false) {
  if (!iso) return "-";
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return String(iso);
  const pad = (n, len = 2) => String(n).padStart(len, "0");
  const hh = pad(d.getHours());
  const mm = pad(d.getMinutes());
  const ss = pad(d.getSeconds());
  if (shortTimeOnly) {
    return `${hh}:${mm}:${ss}.${pad(d.getMilliseconds(), 3)}`;
  }
  const yyyy = d.getFullYear();
  const MM = pad(d.getMonth() + 1);
  const dd = pad(d.getDate());
  return `${yyyy}-${MM}-${dd} ${hh}:${mm}:${ss}`;
}

function formatShortTimestamp(iso) {
  if (!iso) return "";
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return "";
  const now = new Date();
  const pad = (n) => String(n).padStart(2, "0");
  const timeStr = `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
  if (
    d.getFullYear() === now.getFullYear() &&
    d.getMonth() === now.getMonth() &&
    d.getDate() === now.getDate()
  ) {
    return timeStr;
  }
  return `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${timeStr}`;
}

function formatBytes(bytes) {
  const n = Number(bytes) || 0;
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
  if (n < 1024 * 1024 * 1024) return `${(n / (1024 * 1024)).toFixed(2)} MB`;
  return `${(n / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

function formatMb(mb) {
  const n = Number(mb);
  if (!Number.isFinite(n)) return "--";
  if (n >= 1024) return `${(n / 1024).toFixed(1)} GB`;
  return `${n.toFixed(0)} MB`;
}

function formatUptime(totalSeconds) {
  const s = Math.max(0, Math.floor(Number(totalSeconds) || 0));
  const days = Math.floor(s / 86400);
  const hours = Math.floor((s % 86400) / 3600);
  const mins = Math.floor((s % 3600) / 60);
  const secs = s % 60;
  const parts = [];
  if (days > 0) parts.push(`${days}天`);
  if (hours > 0 || days > 0) parts.push(`${hours}小时`);
  if (mins > 0 || hours > 0 || days > 0) parts.push(`${mins}分`);
  parts.push(`${secs}秒`);
  return parts.join(" ");
}

function distinctZones() {
  const set = new Set();
  for (const d of state.devices) {
    if (d.networkZone && d.networkZone.trim()) {
      set.add(d.networkZone.trim());
    }
  }
  return Array.from(set).sort((a, b) => a.localeCompare(b, "zh-CN"));
}

// ==================== Toast Notifications ====================
function showToast(message, type = "info", durationMs = 3800) {
  const container = $("toast-container");
  if (!container) return;

  const toast = document.createElement("div");
  toast.className = `toast toast-${type}`;
  toast.innerHTML = `
    <div class="toast-msg">${escapeHtml(message)}</div>
    <button type="button" class="toast-close" aria-label="关闭通知">&times;</button>
  `;

  const close = () => {
    if (toast.parentNode) toast.parentNode.removeChild(toast);
  };

  toast.querySelector(".toast-close").addEventListener("click", close);
  // Keep transient messages away from dialog and database actions.
  while (container.childElementCount >= 2) container.firstElementChild.remove();
  container.appendChild(toast);

  if (durationMs > 0) {
    window.setTimeout(close, durationMs);
  }
}

// ==================== API Layer ====================
class ApiError extends Error {
  constructor(message, status, data) {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.data = data;
  }
}

async function parseResponseBody(res) {
  const ct = res.headers.get("content-type") || "";
  if (ct.includes("application/json")) {
    try {
      return await res.json();
    } catch {
      return null;
    }
  }
  try {
    const txt = await res.text();
    return txt ? { error: txt } : null;
  } catch {
    return null;
  }
}

// The response can stall after the headers arrive. Bound the entire read and
// check wall time on resume, since Android may suspend background timers.
async function requestWithDeadline(url, options, timeoutMs) {
  const controller = typeof AbortController === "function" ? new AbortController() : null;
  if (controller) options.signal = controller.signal;
  const deadline = Date.now() + timeoutMs;
  let timer, checkDeadline;
  const timeout = new Promise((_, reject) => {
    const expire = () => {
      reject(new ApiError("验证请求超时，请检查网络后重试。", 0, null));
      controller?.abort();
    };
    checkDeadline = () => { if (Date.now() >= deadline) expire(); };
    timer = window.setTimeout(expire, timeoutMs);
    window.addEventListener("pageshow", checkDeadline);
    document.addEventListener("visibilitychange", checkDeadline);
  });
  try {
    return await Promise.race([readApiResponse(url, options), timeout]);
  } finally {
    window.clearTimeout(timer);
    window.removeEventListener("pageshow", checkDeadline);
    document.removeEventListener("visibilitychange", checkDeadline);
  }
}

async function readApiResponse(url, options) {
  const res = await fetch(url, options);
  return { res, data: await parseResponseBody(res) };
}

async function apiFetch(url, options = {}) {
  const { method = "GET", body, skipAuthRedirect = false } = options;
  const authRequest = url.startsWith("/api/auth/");
  const timeoutMs = options.timeoutMs ?? (authRequest ? AUTH_TIMEOUT_MS : 0);
  const session = state.session;
  const fetchOptions = {
    method,
    credentials: "same-origin",
    headers: {}
  };
  if (authRequest) fetchOptions.cache = "no-store";

  if (body !== undefined) {
    fetchOptions.headers["Content-Type"] = "application/json";
    fetchOptions.body = JSON.stringify(body);
  }

  let res, data;
  try {
    ({ res, data } = timeoutMs
      ? await requestWithDeadline(url, fetchOptions, timeoutMs)
      : await readApiResponse(url, fetchOptions));
  } catch (err) {
    if (err instanceof ApiError) throw err;
    throw new ApiError("无法连接到采集服务，请确认后端进程正在运行", 0, null);
  }

  if (res.status === 401 && !skipAuthRedirect && session === state.session && state.authenticated) {
    handleUnauthorized("会话已过期或未授权，请重新验证访问密钥");
    throw new ApiError(extractErrorMessage(data, "未授权访问"), 401, data);
  }

  if (!res.ok) {
    throw new ApiError(
      extractErrorMessage(data, `请求失败 (HTTP ${res.status})`),
      res.status,
      data
    );
  }

  return data;
}

function extractErrorMessage(data, fallback) {
  if (!data) return fallback;
  if (typeof data === "string") return data;
  return data.error || data.message || data.detail || data.title || fallback;
}

async function downloadProtectedFile(url, fallbackFileName) {
  let res;
  try {
    res = await fetch(url, { credentials: "same-origin" });
  } catch {
    showToast("网络异常，文件下载失败", "error");
    return;
  }

  if (res.status === 401) {
    handleUnauthorized("会话已过期，请重新验证访问密钥后再下载");
    return;
  }

  if (!res.ok) {
    const data = await parseResponseBody(res);
    showToast(extractErrorMessage(data, `下载失败 (HTTP ${res.status})`), "error");
    return;
  }

  let fileName = fallbackFileName;
  const disp = res.headers.get("content-disposition") || "";
  const utf8Match = /filename\*=UTF-8''([^;]+)/i.exec(disp);
  const asciiMatch = /filename="?([^";]+)"?/i.exec(disp);
  if (utf8Match && utf8Match[1]) {
    try {
      fileName = decodeURIComponent(utf8Match[1]);
    } catch {
      fileName = fallbackFileName;
    }
  } else if (asciiMatch && asciiMatch[1]) {
    fileName = asciiMatch[1];
  }

  const blob = await res.blob();
  const blobUrl = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = blobUrl;
  a.download = fileName;
  document.body.appendChild(a);
  a.click();
  a.remove();
  window.setTimeout(() => URL.revokeObjectURL(blobUrl), 1500);
}

// ==================== Modal Utilities ====================
const modalOrigins = new Map();

function modalControls(el) {
  return [...el.querySelectorAll("input:enabled, select:enabled, button:enabled, textarea:enabled")]
    .filter((control) => control.getClientRects().length && control.tabIndex >= 0);
}

function openModal(id, initialFocus) {
  const el = $(id);
  if (!el || !el.classList.contains("hidden")) return;
  modalOrigins.set(id, document.activeElement);
  $("toast-container").textContent = "";
  el.classList.remove("hidden");
  document.documentElement.classList.add("modal-open");
  document.body.classList.add("modal-open");
  el.querySelector(".modal-body").scrollTop = 0;
  (initialFocus || modalControls(el)[0])?.focus({ preventScroll: true });
}

function closeModal(id) {
  const el = $(id);
  if (!el || el.classList.contains("hidden")) return;
  if (id === "device-modal") hideZoneOptions();
  if (id === "device-detail-modal") {
    state.detailDeviceId = null;
    for (const field of el.querySelectorAll("time, .reader-facts dd, #detail-id, #detail-name")) {
      field.textContent = "";
      field.removeAttribute("datetime");
    }
  }
  el.classList.add("hidden");
  if (id === "change-key-modal") $("change-key-form").reset();
  if (id === "confirm-modal") state.confirmHandler = null;
  const origin = modalOrigins.get(id);
  modalOrigins.delete(id);
  if (!modalOrigins.size) {
    document.documentElement.classList.remove("modal-open");
    document.body.classList.remove("modal-open");
  }
  origin?.focus({ preventScroll: true });
}

function closeAllModals() {
  [...modalOrigins.keys()].reverse().forEach(closeModal);
}

function resetPasswordToggles() {
  document.querySelectorAll("[data-toggle-password]").forEach((btn) => {
    $(btn.dataset.togglePassword).type = "password";
    btn.setAttribute("aria-pressed", "false");
  });
}

function showConfirm({ title, message, okText = "确认", okDanger = true, onConfirm }) {
  $("confirm-modal-title").textContent = title;
  $("confirm-modal-message").textContent = message;
  const okBtn = $("confirm-modal-ok");
  okBtn.textContent = okText;
  okBtn.className = okDanger ? "btn btn-danger" : "btn btn-primary";
  state.confirmHandler = onConfirm;
  openModal("confirm-modal");
}

// ==================== View 1: Auth Gate ====================
function setAuthAlert(message, tone = "danger") {
  const el = $("auth-alert");
  if (!message) {
    el.classList.add("hidden");
    el.textContent = "";
    return;
  }
  el.className = `alert alert-${tone}`;
  el.textContent = message;
  el.classList.remove("hidden");
}

function clearLockoutTimer() {
  if (state.lockoutTimer) {
    window.clearInterval(state.lockoutTimer);
    state.lockoutTimer = null;
  }
  state.lockoutRemaining = 0;
  const input = $("login-key-input");
  const btn = $("login-submit-btn");
  if (input) input.disabled = false;
  if (btn) {
    btn.disabled = false;
    btn.textContent = "验证进入";
  }
}

function startLockoutCountdown(seconds, baseMessage) {
  clearLockoutTimer();
  const until = Date.now() + Math.max(1, Math.ceil(Number(seconds) || 60)) * 1000;
  const input = $("login-key-input");
  const btn = $("login-submit-btn");
  input.disabled = true;
  btn.disabled = true;

  const renderTick = () => {
    state.lockoutRemaining = Math.max(0, Math.ceil((until - Date.now()) / 1000));
    if (state.lockoutRemaining <= 0) {
      clearLockoutTimer();
      setAuthAlert("锁定已解除，可重新输入访问密钥。", "info");
      input.focus();
      return;
    }
    btn.textContent = `已锁定 (${state.lockoutRemaining}s)`;
    setAuthAlert(
      `${baseMessage || "尝试次数过多，IP 已临时锁定"} — 请等待 ${state.lockoutRemaining} 秒后重试`,
      "warn"
    );
  };

  renderTick();
  state.lockoutTimer = window.setInterval(renderTick, 1000);
}

function showAuthGate(initialized, noticeMessage = "") {
  resetPasswordToggles();
  state.initialized = !!initialized;
  state.authenticated = false;
  closeAllModals();
  $("app-shell").classList.add("hidden");
  $("auth-view").classList.remove("hidden");

  const badge = $("auth-mode-badge");
  const initForm = $("auth-init-form");
  const loginForm = $("auth-login-form");

  if (!state.initialized) {
    badge.textContent = "首次初始化";
    badge.classList.add("mode-init");
    initForm.classList.remove("hidden");
    loginForm.classList.add("hidden");
    $("init-key-input").value = "";
    $("init-key-confirm").value = "";
    window.setTimeout(() => $("init-key-input").focus(), 30);
  } else {
    badge.textContent = "密钥验证";
    badge.classList.remove("mode-init");
    initForm.classList.add("hidden");
    loginForm.classList.remove("hidden");
    $("login-key-input").value = "";
    window.setTimeout(() => $("login-key-input").focus(), 30);
  }

  if (noticeMessage) {
    setAuthAlert(noticeMessage, "warn");
  } else {
    setAuthAlert("");
  }

  refreshAuthFooterHealth();
}

async function refreshAuthFooterHealth() {
  const footer = $("auth-health-footer");
  try {
    const h = await apiFetch("/api/health", { skipAuthRedirect: true });
    const dbOk = h.databaseHealthy && (!h.sqlServerEnabled || h.sqlServerHealthy);
    const sqlText = h.sqlServerEnabled ? ` · SQL ${h.sqlServerHealthy ? "正常" : "异常"}` : "";
    footer.innerHTML = `
      <span>
        <span class="status-dot ${dbOk ? "dot-ok" : "dot-error"}" style="margin-right:6px;"></span>
        服务在线 · SQLite ${h.databaseHealthy ? "正常" : "异常"}${sqlText}
      </span>
      <span class="muted">设备在线 ${Number(h.onlineDevices)} / ${Number(h.totalDevices)}</span>
    `;
  } catch {
    footer.innerHTML = `<span class="muted">等待采集服务就绪...</span>`;
  }
}

function handleUnauthorized(message) {
  if (!state.authenticated) return;
  exitAppShell();
  showAuthGate(true, message);
}

// Never repeat the key submission. Even a lost response may have installed
// the HttpOnly session cookie, which only the server can confirm.
async function submitAccessKey(endpoint, key, button) {
  let submissionError;
  try {
    const result = await apiFetch(endpoint, {
      method: "POST", body: { accessKey: key }, skipAuthRedirect: true
    });
    if (result?.authenticated !== true) {
      submissionError = new ApiError("验证响应不完整，请重试。", 0, null);
    }
  } catch (err) {
    if (err.status !== 0) throw err;
    submissionError = err;
  }

  button.textContent = "确认会话…";
  let status;
  try {
    status = await apiFetch("/api/auth/status", {
      skipAuthRedirect: true, timeoutMs: SESSION_CHECK_MS
    });
  } catch (err) {
    throw submissionError || err;
  }
  if (status?.authenticated === true) return status;
  if (submissionError) throw submissionError;
  throw new ApiError("浏览器未保留登录会话，请允许此站点使用 Cookie 后重试。", 0, null);
}

async function handleInitSubmit(e) {
  e.preventDefault();
  const btn = $("init-submit-btn");
  if (btn.disabled) return;
  setAuthAlert("");
  const key = $("init-key-input").value;
  const confirm = $("init-key-confirm").value;

  if (!key || key.length < 6) {
    setAuthAlert("访问密钥至少 6 位", "danger");
    return;
  }
  if (key !== confirm) {
    setAuthAlert("两次输入的密钥不一致", "danger");
    return;
  }

  btn.disabled = true;
  btn.textContent = "初始化中...";
  try {
    const res = await submitAccessKey("/api/auth/init", key, btn);
    state.initialized = true;
    state.authenticated = !!res.authenticated;
    state.expiresAt = res.expiresAt || null;
    showToast("密钥初始化完成", "success");
    await enterAppShell();
  } catch (err) {
    if (err.status === 409) {
      showAuthGate(true, "密钥已初始化，请验证进入");
    } else {
      setAuthAlert(err.message || "初始化失败", "danger");
    }
  } finally {
    btn.disabled = false;
    btn.textContent = "初始化并进入";
  }
}

async function handleLoginSubmit(e) {
  e.preventDefault();
  const btn = $("login-submit-btn");
  if (btn.disabled || state.lockoutRemaining > 0) return;

  setAuthAlert("");
  const key = $("login-key-input").value;
  if (!key) {
    setAuthAlert("请输入访问密钥", "danger");
    $("login-key-input").focus();
    return;
  }

  btn.disabled = true;
  btn.textContent = "验证中...";
  try {
    const res = await submitAccessKey("/api/auth/login", key, btn);
    clearLockoutTimer();
    $("login-key-input").value = "";
    state.authenticated = !!res.authenticated;
    state.expiresAt = res.expiresAt || null;
    await enterAppShell();
  } catch (err) {
    if (err.status === 429) {
      const retryAfter = (err.data && err.data.retryAfterSeconds) || 60;
      startLockoutCountdown(retryAfter, err.message);
    } else if (err.status === 409) {
      showAuthGate(false, "尚未设置访问密钥，请先初始化。");
    } else {
      setAuthAlert(err.message || "密钥错误", "danger");
      if (err.status === 401) $("login-key-input").select();
    }
  } finally {
    if (state.lockoutRemaining <= 0) {
      btn.disabled = false;
      btn.textContent = "验证进入";
    }
  }
}

async function handleLogout() {
  try {
    await apiFetch("/api/auth/logout", { method: "POST", skipAuthRedirect: true });
  } catch (err) {
    if (err.status !== 401) {
      showToast("未能注销会话，请在网络恢复后重试", "error");
      return;
    }
  }
  exitAppShell();
  showAuthGate(true, "");
  showToast("已退出登录", "info");
}

// ==================== App Shell Lifecycle ====================
async function enterAppShell() {
  state.authenticated = true;
  $("auth-init-form").reset();
  $("auth-login-form").reset();
  resetPasswordToggles();
  $("auth-view").classList.add("hidden");
  $("app-shell").classList.remove("hidden");

  switchMainView("devices", false);

  await Promise.allSettled([
    loadDevices(),
    loadProtocols(),
    loadNetworkInterfaces(),
    loadHealth()
  ]);

  if (!state.authenticated) return;
  if (!state.sse) connectSse("");
  startSyncTimer();
}

function exitAppShell() {
  state.authenticated = false;
  state.session++;
  state.deviceLoadId++;
  state.healthLoadId++;
  $("app-shell").classList.add("hidden");
  closeAllModals();
  stopSyncTimer();
  disconnectSse();
  state.devices = [];
  state.deviceLoadStatus = "loading";
  renderDevicesTable();
  $("devices-live-sync-hint").textContent = "";
  renderDeviceKpis();
  state.health = null;
  state.historyLoadedOnce = false;
  state.filesLoadedOnce = false;
  state.dbConfig = null;
  state.dbDirty = false;
  $("database-config-form").reset();
  $("btn-db-test").textContent = "测试连接";
  $("btn-db-save").textContent = "保存并生效";
  $("db-updated-at").textContent = "";
  renderDbTestResultBox(null);
  setDbBusy(false);
  resetPasswordToggles();
}

function startSyncTimer() {
  stopSyncTimer();
  state.syncTimer = window.setInterval(() => {
    if (!state.authenticated) return;
    loadHealth();
    if (state.activeView === "devices") {
      loadDevices({ silent: true });
    }
  }, SYNC_INTERVAL_MS);
}

function stopSyncTimer() {
  if (state.syncTimer) {
    window.clearInterval(state.syncTimer);
    state.syncTimer = null;
  }
}

function switchMainView(viewName, refresh = true) {
  if (state.activeView !== viewName) {
    window.scrollTo(0, 0);
    $("toast-container").textContent = "";
  }
  state.activeView = viewName;
  document.querySelectorAll(".nav-tab").forEach((btn) => {
    btn.classList.toggle("active", btn.dataset.nav === viewName);
    if (btn.dataset.nav === viewName) btn.setAttribute("aria-current", "page");
    else btn.removeAttribute("aria-current");
  });

  $("devices-view").classList.toggle("hidden", viewName !== "devices");
  $("logs-view").classList.toggle("hidden", viewName !== "logs");
  $("database-view").classList.toggle("hidden", viewName !== "database");

  if (viewName === "devices") {
    // Switch SSE back to all-devices so Dashboard receives live updates for every device
    if (state.sseFilterDeviceId !== "") {
      connectSse("");
    }
    if (refresh) loadDevices({ silent: true });
  } else if (viewName === "logs") {
    syncLogViewDropdowns();
    if (state.activeLogTab === "live") {
      const desired = $("live-device-filter").value || "";
      if (!state.sse || state.sseFilterDeviceId !== desired) {
        connectSse(desired);
      }
      renderLiveLogs();
    } else if (state.activeLogTab === "history" && !state.historyLoadedOnce) {
      loadHistoryLogs();
    } else if (state.activeLogTab === "files" && !state.filesLoadedOnce) {
      loadLogFiles();
    }
  } else if (viewName === "database") {
    renderDatabaseStatusCards();
    loadHealth();
    if (!state.dbDirty && !state.dbBusy) loadDatabaseConfig();
  }
}

// ==================== Health ====================
async function loadHealth() {
  const request = ++state.healthLoadId;
  try {
    const h = await apiFetch("/api/health", { skipAuthRedirect: true });
    if (request !== state.healthLoadId) return;
    state.health = h;
    renderHealthPill();
  } catch {
    if (request !== state.healthLoadId) return;
    state.health = null;
    renderHealthPillError();
  }
  if (!$("health-modal").classList.contains("hidden")) renderHealthModal();
  if (state.activeView === "database") renderDatabaseStatusCards();
}

function renderHealthPill() {
  const h = state.health;
  if (!h) return;

  const pill = $("health-pill-btn");
  const dot = $("health-dot");
  const text = $("health-summary-text");

  const dbBad = !h.databaseHealthy;
  const sqlEnabled = !!h.sqlServerEnabled;
  const sqlBad = sqlEnabled && !h.sqlServerHealthy;
  const sqliteFallbackCount = Number(h.pendingFallbackCount || 0);
  const sqlFallbackCount = Number(h.sqlServerPendingFallbackCount || 0);
  const fallbackWarn = sqliteFallbackCount > 0;
  const sqlFallbackWarn = sqlFallbackCount > 0;
  const diskWarn = !!h.diskLowWarning;
  const degraded =
    dbBad ||
    sqlBad ||
    fallbackWarn ||
    sqlFallbackWarn ||
    diskWarn ||
    String(h.status).toLowerCase() !== "healthy";

  pill.classList.remove("health-warn", "health-error");
  dot.classList.remove("dot-ok", "dot-warn", "dot-error");

  if (dbBad || sqlBad) {
    pill.classList.add("health-error");
    dot.classList.add("dot-error");
  } else if (degraded) {
    pill.classList.add("health-warn");
    dot.classList.add("dot-warn");
  } else {
    dot.classList.add("dot-ok");
  }

  const parts = [h.databaseHealthy ? "DB 正常" : "DB 异常"];
  if (sqlEnabled) {
    parts.push(h.sqlServerHealthy ? "SQL 正常" : "SQL 异常");
  }
  parts.push(`磁盘 ${formatMb(h.diskFreeMb)}${diskWarn ? " (不足)" : ""}`);
  const totalFallback = sqliteFallbackCount < 0 || sqlFallbackCount < 0 ? null : sqliteFallbackCount + sqlFallbackCount;
  parts.push(totalFallback === null ? "无法获取待补传数量" : `待补传 ${totalFallback} 条`);
  pill.title = parts.join(" · ");
  text.textContent = dbBad || sqlBad ? "数据库异常" : diskWarn ? "磁盘空间不足"
    : totalFallback ? `待补传 ${totalFallback} 条` : degraded ? "系统告警" : "系统正常";
}

function renderHealthPillError() {
  const pill = $("health-pill-btn");
  const dot = $("health-dot");
  const text = $("health-summary-text");
  pill.classList.remove("health-warn");
  pill.classList.add("health-error");
  dot.className = "status-dot dot-error";
  text.textContent = "健康接口不可达";
  pill.title = text.textContent;
}

function renderSqlServerTestResultHtml() {
  if (state.sqlServerTesting) {
    return `
      <div class="sqlserver-test-card">
        <div class="probe-loading" style="padding:10px;">
          <div class="spinner"></div>
          <span>正在执行 SQL Server 连通性探测...</span>
        </div>
      </div>
    `;
  }

  const r = state.sqlServerTestResult;
  if (!r) return "";

  if (r.error) {
    return `
      <div class="sqlserver-test-card">
        <div class="sqlserver-test-head">
          <strong>SQL Server 连通性测试结果</strong>
          <span class="tag tag-error">请求失败</span>
        </div>
        <div class="text-red">${escapeHtml(r.error)}</div>
      </div>
    `;
  }

  const tagCls = !r.enabled ? "tag-slate" : r.healthy ? "tag-ok" : "tag-error";
  const tagText = !r.enabled ? "未启用" : r.healthy ? "连通正常" : "连接异常";
  const metaParts = [];
  if (r.tableName) metaParts.push(`<span class="tag tag-slate mono">目标表: ${escapeHtml(r.tableName)}</span>`);
  if (r.bulkWriteMode) metaParts.push(`<span class="tag tag-info mono">写入模式: ${escapeHtml(r.bulkWriteMode)}</span>`);
  if (Number.isFinite(Number(r.batchSize))) metaParts.push(`<span class="tag tag-slate mono">批大小: ${Number(r.batchSize)}</span>`);
  if (Number.isFinite(Number(r.batchFlushIntervalMs))) metaParts.push(`<span class="tag tag-slate mono">刷批: ${Number(r.batchFlushIntervalMs)} ms</span>`);
  metaParts.push(`<span class="tag ${Number(r.pendingFallbackCount || 0) > 0 ? "tag-warn" : "tag-slate"} mono">兜底积压: ${Number(r.pendingFallbackCount || 0)} 条</span>`);

  return `
    <div class="sqlserver-test-card">
      <div class="sqlserver-test-head">
        <strong>SQL Server 连通性测试结果</strong>
        <span class="tag ${tagCls}">${tagText}</span>
      </div>
      <div>${escapeHtml(r.message || tagText)}</div>
      <div class="sqlserver-test-meta">${metaParts.join("")}</div>
    </div>
  `;
}

function renderHealthModal() {
  const body = $("health-modal-body");
  const h = state.health;
  if (!h) {
    body.innerHTML = `<div class="empty-cell">暂无健康数据</div>`;
    return;
  }

  const sqlEnabled = !!h.sqlServerEnabled;
  const sqlHealthy = !!h.sqlServerHealthy;
  const sqlBad = sqlEnabled && !sqlHealthy;
  const sqliteFallback = Number(h.pendingFallbackCount || 0);
  const sqlFallback = Number(h.sqlServerPendingFallbackCount || 0);
  const overallOk =
    h.databaseHealthy &&
    !sqlBad &&
    !h.diskLowWarning &&
    sqliteFallback === 0 &&
    sqlFallback === 0 && String(h.status).toLowerCase() === "healthy";

  const bannerCls = !h.databaseHealthy || sqlBad
    ? "probe-banner-error"
    : overallOk
    ? "probe-banner-ok"
    : "probe-banner-warn";

  const sqlStatusHtml = !sqlEnabled
    ? `<span class="muted">未启用</span>`
    : sqlHealthy
    ? `<span class="text-green">在线正常</span>`
    : `<span class="text-red">连接异常</span>`;

  const sqlFallbackHtml = `<span class="${sqlFallback !== 0 ? "text-amber" : "text-green"}">${sqlFallback < 0 ? "未知" : sqlFallback + " 条"}${sqlFallback > 0 && !sqlEnabled ? " · 入库已暂停" : ""}</span>`;

  const sqlDiagCls = !sqlEnabled ? "" : sqlHealthy ? "diag-ok" : "diag-error";

  body.innerHTML = `
    <div class="probe-banner ${bannerCls}">
      <div>
        <div class="probe-banner-title">运行状态：${escapeHtml(h.status || (overallOk ? "Healthy" : "Degraded"))}</div>
        <div style="font-size:12px;margin-top:2px;">启动时间：${escapeHtml(formatDateTime(h.startedAt))}</div>
      </div>
      <div class="probe-rtt mono">${escapeHtml(formatUptime(h.uptimeSeconds))}</div>
    </div>
    <div class="detail-kv-grid">
      <div class="detail-kv">
        <div class="detail-kv-label">SQLite WAL 数据库状态</div>
        <div class="detail-kv-val ${h.databaseHealthy ? "text-green" : "text-red"}">
          ${h.databaseHealthy ? "正常可写" : "异常不可写"}
        </div>
      </div>
      <div class="detail-kv">
        <div class="detail-kv-label">SQLite 本地兜底积压</div>
        <div class="detail-kv-val mono ${sqliteFallback !== 0 ? "text-amber" : "text-green"}">
          ${sqliteFallback < 0 ? "未知" : sqliteFallback + " 条"}
        </div>
      </div>
      <div class="detail-kv">
        <div class="detail-kv-label">SQL Server 批量入库</div>
        <div class="detail-kv-val">${sqlStatusHtml}</div>
      </div>
      <div class="detail-kv">
        <div class="detail-kv-label">SQL Server 兜底积压</div>
        <div class="detail-kv-val mono">${sqlFallbackHtml}</div>
      </div>
      <div class="detail-kv">
        <div class="detail-kv-label">磁盘剩余空间</div>
        <div class="detail-kv-val mono ${h.diskLowWarning ? "text-amber" : ""}">
          ${escapeHtml(formatMb(h.diskFreeMb))}${h.diskLowWarning ? " (低容量告警)" : ""}
        </div>
      </div>
      <div class="detail-kv">
        <div class="detail-kv-label">设备连接概况</div>
        <div class="detail-kv-val mono">
          在线 ${h.onlineDevices} / 总计 ${h.totalDevices} · 异常 ${h.faultedDevices}
        </div>
      </div>
      <div class="detail-kv">
        <div class="detail-kv-label">进程内存</div>
        <div class="detail-kv-val mono">
          工作集 ${Number(h.workingSetMb || 0).toFixed(1)} MB · 堆 ${Number(h.managedHeapMb || 0).toFixed(1)} MB
        </div>
      </div>
      <div class="detail-kv">
        <div class="detail-kv-label">缓存与 OOM 防护</div>
        <div class="detail-kv-val mono">
          去重 ${Number(h.dedupCacheCount || 0)}/${Number(h.dedupCacheCapacity || 0)} · 丢弃日志 ${Number(h.droppedLogCount || 0)} · SSE ${Number(h.activeSseClients || 0)}
        </div>
      </div>
    </div>
    <div class="diag-stack">
      <div class="diag-box ${h.databaseHealthy ? "diag-ok" : "diag-error"}">
        <strong>SQLite 诊断信息：</strong>${escapeHtml(h.databaseMessage || "正常")}
      </div>
      <div class="diag-box ${sqlDiagCls}">
        <strong>SQL Server 诊断信息：</strong>${escapeHtml(h.sqlServerMessage || (sqlEnabled ? "正常" : "未启用"))}
      </div>
    </div>
    ${renderSqlServerTestResultHtml()}
  `;
}

async function handleTestSqlServerConnection() {
  const btn = $("btn-test-sqlserver");
  state.sqlServerTesting = true;
  state.sqlServerTestResult = null;
  btn.disabled = true;
  btn.textContent = "测试中...";
  renderHealthModal();

  try {
    const res = await apiFetch("/api/sqlserver/test-connection", { method: "POST" });
    state.sqlServerTestResult = res;
    if (!res.enabled) {
      showToast(res.message || "SQL Server 批量入库未启用", "info");
    } else if (res.healthy) {
      showToast(res.message || "SQL Server 连通性测试通过", "success");
    } else {
      showToast(res.message || "SQL Server 连通性测试失败", "error");
    }
  } catch (err) {
    state.sqlServerTestResult = { error: err.message || "测试请求执行失败" };
    showToast(err.message || "测试 SQL Server 连通失败", "error");
  } finally {
    state.sqlServerTesting = false;
    btn.disabled = false;
    btn.textContent = "测试 SQL Server 连通";
    renderHealthModal();
    loadHealth();
  }
}

// ==================== View 2: Device Management ====================
async function loadProtocols() {
  try {
    const list = await apiFetch("/api/protocols");
    if (Array.isArray(list) && list.length > 0) {
      state.protocols = list;
    }
  } catch {
    // keep default
  }
}

async function loadNetworkInterfaces() {
  try {
    const list = await apiFetch("/api/network/interfaces");
    if (Array.isArray(list)) {
      state.networkInterfaces = list;
    }
  } catch {
    state.networkInterfaces = [];
  }
}

async function loadDevices({ silent = false } = {}) {
  const request = ++state.deviceLoadId;
  const sync = $("devices-live-sync-hint");
  try {
    const list = await apiFetch("/api/devices");
    if (request !== state.deviceLoadId) return;
    state.devices = Array.isArray(list) ? list : [];
    refreshDeviceDetail();
    state.deviceLoadStatus = "ready";
    sync.className = "muted";
    sync.textContent = `最近同步 ${formatShortTimestamp(Date.now())} · 每 10 秒刷新`;
    updateZoneFilterOptions();
    syncLogViewDropdowns();
    renderDeviceKpis();
    renderDevicesTable();
  } catch (err) {
    if (request !== state.deviceLoadId) return;
    sync.className = "text-amber";
    sync.textContent = "同步失败，数据可能已过期";
    if (!state.devices.length) {
      state.deviceLoadStatus = "failed";
      renderDevicesTable();
    }
    if (!silent) {
      showToast(err.message || "加载设备列表失败", "error");
    }
  }
}

function updateZoneFilterOptions() {
  const zones = distinctZones();

  // Device filter select
  const sel = $("filter-device-zone");
  const prev = sel.value;
  sel.innerHTML = `<option value="">全部区域</option>` +
    zones.map((z) => `<option value="${escapeHtml(z)}">${escapeHtml(z)}</option>`).join("");
  if (zones.includes(prev)) {
    sel.value = prev;
  } else {
    sel.value = "";
    state.filterZone = "";
  }

  // Batch probe zone select
  const probeSel = $("probe-batch-zone");
  const prevProbe = probeSel.value;
  probeSel.innerHTML = `<option value="">全部区域设备</option>` +
    zones.map((z) => `<option value="${escapeHtml(z)}">${escapeHtml(z)}</option>`).join("");
  if (zones.includes(prevProbe)) {
    probeSel.value = prevProbe;
  }
}

function hideZoneOptions() {
  $("dev-zone-options").hidden = true;
  $("dev-zone").removeAttribute("aria-activedescendant");
  $("dev-zone").setAttribute("aria-expanded", "false");
  $("dev-zone-toggle").setAttribute("aria-expanded", "false");
}

function bindZonePicker() {
  const input = $("dev-zone");
  const toggle = $("dev-zone-toggle");
  const list = $("dev-zone-options");
  const picker = input.closest(".zone-picker");
  const body = picker.closest(".modal-body");
  let active = -1;
  let filtered = false;

  function positionList() {
    if (list.hidden) return;
    const field = input.getBoundingClientRect();
    const area = body.getBoundingClientRect();
    if (field.bottom < area.top || field.top > area.bottom) return hideZoneOptions();
    const below = area.bottom - field.bottom;
    const above = field.top - area.top;
    const openAbove = below < Math.min(220, list.scrollHeight + 14) && above > below;
    list.classList.toggle("above", openAbove);
    list.style.maxHeight = Math.max(48, Math.min(208, (openAbove ? above : below) - 12)) + "px";
  }

  function showOptions(filter = false) {
    const current = input.value.trim();
    const query = filter ? current.toLowerCase() : "";
    const zones = distinctZones().filter(zone => zone.toLowerCase().includes(query));
    filtered = !!query;
    active = -1;
    input.removeAttribute("aria-activedescendant");
    if (!zones.length && query) return hideZoneOptions();
    const options = zones.map((zone, index) => {
      const option = document.createElement("div");
      option.id = `dev-zone-option-${index}`;
      option.setAttribute("role", "option");
      option.setAttribute("aria-selected", String(zone === current));
      option.textContent = zone;
      return option;
    });
    list.textContent = "";
    list.append(...options);
    if (!zones.length) {
      const empty = document.createElement("div");
      empty.className = "muted";
      empty.setAttribute("role", "status");
      empty.textContent = "还没有保存过区域，可直接输入新区域或网段。";
      list.append(empty);
    }
    list.hidden = false;
    input.setAttribute("aria-expanded", "true");
    toggle.setAttribute("aria-expanded", "true");
    positionList();
    list.scrollTop = 0;
  }

  function choose(option) {
    input.value = option.textContent;
    hideZoneOptions();
    input.focus({ preventScroll: true });
  }

  toggle.addEventListener("click", () => {
    focusDeviceField(input);
    if (list.hidden || filtered) showOptions();
    else hideZoneOptions();
  });
  input.addEventListener("click", () => {
    if (list.hidden && input.selectionStart === input.selectionEnd) showOptions();
  });
  input.addEventListener("input", () => showOptions(true));
  input.addEventListener("keydown", (e) => {
    if (e.isComposing || e.keyCode === 229) return;
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      if (list.hidden) showOptions();
      const options = list.querySelectorAll('[role="option"]');
      if (!options.length) return;
      options[active]?.classList.remove("active");
      active = e.key === "ArrowDown" ? (active + 1) % options.length
        : (active <= 0 ? options.length : active) - 1;
      const option = options[active];
      option.classList.add("active");
      input.setAttribute("aria-activedescendant", option.id);
      if (option.offsetTop < list.scrollTop) list.scrollTop = option.offsetTop;
      else if (option.offsetTop + option.offsetHeight > list.scrollTop + list.clientHeight) {
        list.scrollTop = option.offsetTop + option.offsetHeight - list.clientHeight;
      }
    } else if (e.key === "Enter" || (!list.hidden && e.key === "Escape")) {
      e.preventDefault();
      if (!list.hidden && e.key === "Enter" && active >= 0) choose(list.children[active]);
      else hideZoneOptions();
    } else if (e.key === "Tab") {
      hideZoneOptions();
    }
  });
  list.addEventListener("mousedown", (e) => {
    if (e.target.closest('[role="option"]')) e.preventDefault();
  });
  list.addEventListener("click", (e) => {
    const option = e.target.closest('[role="option"]');
    if (option) choose(option);
  });
  function closeIfOutside(e) {
    if (!list.hidden && !picker.contains(e.target)) hideZoneOptions();
  }
  document.addEventListener("pointerdown", closeIfOutside, true);
  document.addEventListener("focusin", closeIfOutside);
  body.addEventListener("scroll", positionList, { passive: true });
  observeSize(body, positionList);
}

function renderDeviceKpis() {
  const list = state.devices;
  const total = list.length;
  let enabled = 0;
  let online = 0;
  let connecting = 0;
  let reconnecting = 0;
  let faulted = 0;
  let disconnectedEnabled = 0;
  let totalOk = 0;
  let totalNoRead = 0;
  let ignoringNr = 0;

  for (const d of list) {
    if (d.isEnabled) enabled += 1;
    const st = normalizeStateKey(d.state);
    if (st === "Connected") online += 1;
    else if (st === "Connecting") connecting += 1;
    else if (st === "Reconnecting") reconnecting += 1;
    else if (st === "Faulted") faulted += 1;
    else if (st === "Disconnected" && d.isEnabled) disconnectedEnabled += 1;

    totalOk += Number(d.todayOkCount || 0);
    if (d.ignoreNoRead) ignoringNr++;
    else totalNoRead += Number(d.todayNoReadCount || 0);
  }

  const disabled = total - enabled;
  const abnormal = faulted + reconnecting + disconnectedEnabled;
  const totalBarcodes = totalOk + totalNoRead;
  const onlineRate = enabled > 0 ? `${((online * 100) / enabled).toFixed(1)}%` : "—";
  const readRate = totalBarcodes > 0 ? `读码率 ${((totalOk * 100) / totalBarcodes).toFixed(1)}%` : "暂无读码";

  $("nav-device-count").textContent = String(total);
  $("kpi-total").textContent = String(total);
  $("kpi-total-sub").textContent = `启用 ${enabled} · 停用 ${disabled}`;

  $("kpi-online").textContent = String(online);
  $("kpi-online-sub").textContent = `在线率 ${onlineRate} · 连接中 ${connecting}`;

  const abnormalEl = $("kpi-abnormal");
  abnormalEl.textContent = String(abnormal);
  abnormalEl.className = `kpi-value mono ${faulted > 0 ? "text-red" : abnormal > 0 ? "text-amber" : ""}`;
  $("kpi-abnormal-sub").textContent = `故障 ${faulted} · 重连 ${reconnecting} · 断开 ${disconnectedEnabled}`;

  $("kpi-barcodes").textContent = totalBarcodes.toLocaleString("zh-CN");
  const counts = `OK ${totalOk.toLocaleString("zh-CN")} · NR ${totalNoRead.toLocaleString("zh-CN")}`;
  // An ignored NR is unobserved, so showing an aggregate success rate would be misleading.
  $("kpi-barcodes-sub").textContent = !ignoringNr ? `${counts} · ${readRate}`
    : ignoringNr === total ? "仅统计 OK · 已忽略 NR" : `${counts} · ${ignoringNr} 台忽略 NR`;
}

function getFilteredDevices() {
  const zone = state.filterZone;
  const stFilter = state.filterState;
  const q = state.filterSearch.trim().toLowerCase();

  return state.devices.filter((d) => {
    if (zone && d.networkZone !== zone) return false;
    if (stFilter && normalizeStateKey(d.state) !== stFilter) return false;
    if (q) {
      const hay = [
        d.deviceId,
        d.deviceName,
        d.mainEqpId,
        d.mainEqpName,
        d.traceType,
        d.sliceType,
        d.defaultLotId,
        d.networkZone,
        d.host,
        String(d.port),
        d.localBindIp,
        d.protocolKey,
        d.remark
      ]
        .join(" ")
        .toLowerCase();
      if (!hay.includes(q)) return false;
    }
    return true;
  });
}

function scheduleDeviceTableRender() {
  if (state.deviceRenderScheduled) return;
  state.deviceRenderScheduled = true;
  window.requestAnimationFrame(() => {
    state.deviceRenderScheduled = false;
    renderDeviceKpis();
    refreshDeviceDetail();
    if (state.activeView === "devices") {
      renderDevicesTable();
    }
  });
}

function setupDeviceLayout() {
  const preference = "reader-console-device-layout";
  function select(layout) {
    state.deviceLayout = layout;
    const cards = layout === "cards";
    $("view-list").setAttribute("aria-pressed", String(!cards));
    $("view-cards").setAttribute("aria-pressed", String(cards));
    $("devices-heading").textContent = cards ? "设备卡片" : "设备列表";
    $("devices-list").classList.toggle("hidden", cards);
    $("devices-cards").classList.toggle("hidden", !cards);
    // Only the visible view retains device data and interactive controls.
    $(cards ? "devices-tbody" : "devices-cards").textContent = "";
    renderDevicesTable();
  }
  let initial = "list";
  try { if (localStorage.getItem(preference) === "cards") initial = "cards"; } catch { /* Storage is optional. */ }
  select(initial);
  for (const layout of ["list", "cards"]) {
    $("view-" + layout).addEventListener("click", () => {
      if (state.deviceLayout === layout) return;
      select(layout);
      try { localStorage.setItem(preference, layout); } catch { /* Keep the session choice. */ }
    });
  }
}

function renderDevicesTable() {
  const cards = state.deviceLayout === "cards";
  const container = $(cards ? "devices-cards" : "devices-tbody");
  const filtered = getFilteredDevices();
  const total = state.devices.length;

  $("devices-footer-info").textContent =
    filtered.length === total
      ? `共 ${total} 台设备`
      : `显示 ${filtered.length} / ${total} 台`;

  if (filtered.length === 0) {
    const key = total > 0 ? "filtered" : state.deviceLoadStatus === "ready" ? "empty" : state.deviceLoadStatus;
    if (container.firstElementChild?.dataset.placeholder === key) return;
    const message = key === "loading" ? "正在加载设备…" : key === "failed" ? "未能获取设备列表，请刷新重试" : "";
    const content = message || `
      <div class="device-empty">
        <svg class="scan-card" aria-hidden="true"><use href="#scan-card"/></svg>
        <strong>${total === 0 ? "添加第一台读码器" : "没有符合条件的设备"}</strong>
        ${total === 0 ? '<span>填写设备信息、IP 地址和端口，或导入已有的 JSON 配置文件。</span>'
          : '<button type="button" class="btn btn-default btn-sm" data-action="reset">清除筛选</button>'}
      </div>`;
    container.innerHTML = cards
      ? `<div data-placeholder="${key}" class="empty-cell">${content}</div>`
      : `<tr data-placeholder="${key}"><td colspan="8" class="empty-cell">${content}</td></tr>`;
    return;
  }

  // Keep buttons and keyboard focus stable while barcode events update the row.
  filtered.forEach((d, index) => {
    let row = container.children[index];
    if (!row || row.dataset.id !== d.deviceId) {
      const next = document.createElement(cards ? "article" : "tr");
      if (cards) {
        next.className = "device-card";
        next.setAttribute("aria-label", "设备 " + d.deviceId);
      }
      next.dataset.id = d.deviceId;
      if (row) row.replaceWith(next);
      else container.append(next);
      row = next;
    }
    const signature = JSON.stringify(d);
    if (row.snapshot === signature) return;
    row.snapshot = signature;
    const st = getStateMeta(d.state);
    const ok = Number(d.todayOkCount || 0);
    const nr = Number(d.todayNoReadCount || 0);
    const dup = Number(d.todayDuplicateCount || 0);
    const errs = Number(d.todayErrorCount || 0);
    const totalToday = ok + nr;
    const rate = !d.ignoreNoRead && totalToday > 0 ? Number(d.readRatePercent || 0) : null;
    const rateCls = rate === null || rate >= 98 ? "" : rate >= 90 ? "rate-mid" : "rate-low";

    const lastBarcodeHtml = d.lastBarcode && !(d.ignoreNoRead && d.lastBarcodeIsNoRead)
      ? `
        <span class="barcode-chip mono ${d.lastBarcodeIsNoRead ? "barcode-chip-noread" : ""}" title="${escapeHtml(d.lastBarcode)}">
          ${escapeHtml(d.lastBarcode)}
        </span>
        <div class="barcode-time mono">${escapeHtml(formatShortTimestamp(d.lastReceivedAt))}</div>
      `
      : `<span class="muted">-</span>`;

    const nicHtml = d.localBindIp ? `出口 ${escapeHtml(d.localBindIp)}` : "默认路由";

    const reasonHtml = d.stateReason && st.key !== "Connected" && st.key !== "Disabled"
      ? `<div class="state-reason" title="${escapeHtml(d.stateReason)}">${escapeHtml(d.stateReason)}</div>`
      : "";

    const rateHtml = rate === null
      ? `<span class="muted mono" title="${d.ignoreNoRead ? "已忽略 NR，不计算读码率" : "今日暂无读码记录"}">—</span>`
      : `
        <div class="rate-bar-wrap">
          <span class="mono">${rate.toFixed(1)}%</span>
          <div class="rate-bar"><div class="rate-bar-fill ${rateCls}" style="width:${Math.min(100, Math.max(0, rate))}%"></div></div>
        </div>
      `;

    const mainEqpParts = [d.mainEqpId, d.mainEqpName].filter((v) => v && String(v).trim());
    const mainEqpText = mainEqpParts.join(" · ");
    const traceHtml = d.traceType
      ? `<span class="meta-chip meta-chip-trace mono" title="追踪类型 (TRACE_TYPE)">${escapeHtml(d.traceType)}</span>`
      : "";
    const dedupMinutes = deviceDedupMinutes(d.dedupWindowSeconds, d.dedupWindowMs);
    const dedupHtml = dedupMinutes
      ? `<span class="meta-chip meta-chip-dedup mono" title="本设备独立入库去重时间窗">${dedupMinutes} 分钟去重</span>`
      : "";
    const mainEqpHtml = mainEqpText
      ? `<div class="dev-main-eqp" title="主设备: ${escapeHtml(mainEqpText)}">${escapeHtml(mainEqpText)}</div>`
      : "";

    const id = escapeHtml(d.deviceId);
    const address = `${escapeHtml(d.host)}:${Number(d.port)}`;
    const addressTitle = `${address} · 连接超时 ${Number(d.connectTimeoutMs)}ms · KeepAlive ${Number(d.keepAliveTimeMs)}ms`;
    const zone = escapeHtml(d.networkZone || "默认区域");
    const protocol = escapeHtml(d.protocolKey);
    const detail = `<button type="button" class="device-link" data-action="detail" data-device-id="${id}"
        title="查看 ${id} 详情" aria-label="${id} 查看设备详情">
        <span class="dev-id mono truncate">${id}</span>
        ${cards ? '<span class="device-link-label">详情</span>' : ""}
        <svg class="icon" viewBox="0 0 24 24" aria-hidden="true"><path d="m9 5 7 7-7 7"/></svg>
      </button>`;
    const name = `<div class="dev-name" title="${escapeHtml(d.deviceName + (d.remark ? ` (${d.remark})` : ""))}">${escapeHtml(d.deviceName)}</div>`;
    const status = `<span class="state-pill state-${st.key}" title="${escapeHtml(d.stateReason || st.label)}">
        <span class="status-dot ${st.dot}"></span><span>${escapeHtml(st.label)}</span>
      </span>`;
    const counts = `<strong class="text-green">${ok}</strong><span class="muted"> / </span>${d.ignoreNoRead
      ? '<span class="nr-ignored" title="常驻模式已忽略 NR">忽略</span>'
      : `<strong class="${nr > 0 ? "text-amber" : "muted"}">${nr}</strong>`}`;
    const statsTitle = `今日重复去重 ${dup} · 协议异常 ${errs}`;

    const identity = cards
      ? `<header class="card-identity">${detail}${name}</header>`
      : `<td class="device-info">
          <div class="dev-id-row">${detail}${traceHtml}${dedupHtml}</div>
          ${name}${mainEqpHtml}
        </td>`;
    const data = cards ? `
        ${status}
        <div class="device-card-body">
          ${reasonHtml}
          <div class="card-tags">
            <span class="meta-chip card-zone" title="区域 · ${zone}">${zone}</span>
            ${traceHtml}${dedupHtml}
          </div>
          ${mainEqpHtml}
          <div class="card-target">
            <span class="mono truncate" title="${addressTitle}">${address}</span>
            <span class="mono truncate" title="${protocol}">${protocol}</span>
          </div>
          <div class="card-route truncate" title="${nicHtml}">${nicHtml}</div>
          <div class="card-reading">
            <span class="card-caption">最近条码</span>
            ${lastBarcodeHtml}
          </div>
          <dl class="card-stats">
            <div>
              <dt class="card-caption">今日 OK / NR</dt>
              <dd class="device-count mono" title="${statsTitle}">${counts}</dd>
            </div>
            <div>
              <dt class="card-caption">读码率</dt>
              <dd class="device-rate">${rateHtml}</dd>
            </div>
          </dl>
        </div>
      ` : `
        <td class="device-zone">
          <div class="truncate" title="${zone}">${zone}</div>
          <div class="dev-name mono truncate" title="${protocol}">${protocol}</div>
        </td>
        <td class="device-address">
          <div class="mono truncate" title="${addressTitle}">${address}</div>
          <div class="dev-name mono truncate" title="${nicHtml}">${nicHtml}</div>
        </td>
        <td class="device-status">${status}${reasonHtml}</td>
        <td class="device-barcode">${lastBarcodeHtml}</td>
        <td class="device-count col-right mono" title="${statsTitle}">${counts}</td>
        <td class="device-rate col-right">${rateHtml}</td>
      `;

    // Keep detail and action buttons mounted across live status and barcode updates.
    if (!row.firstElementChild) {
      row.innerHTML = identity;
      const actions = document.createElement(cards ? "footer" : "td");
      actions.className = cards ? "card-actions" : "row-actions col-right";
      actions.innerHTML = `<div class="action-group" role="group" aria-label="${id} 设备操作">
        <button type="button" class="act-btn act-btn-primary" data-action="edit" data-device-id="${id}">编辑</button>
        <button type="button" class="act-btn" data-action="toggle-enable" data-device-id="${id}">${d.isEnabled ? "停用" : "启用"}</button>
        <button type="button" class="act-btn" data-action="reconnect" data-device-id="${id}" ${d.isEnabled ? "" : "disabled"}>重连</button>
        <button type="button" class="act-btn" data-action="probe" data-device-id="${id}">探测</button>
        <button type="button" class="act-btn" data-action="logs" data-device-id="${id}">日志</button>
        <button type="button" class="act-btn act-btn-danger" data-action="delete" data-device-id="${id}">删除</button>
      </div>`;
      row.append(actions);
    } else {
      if (row.identity !== identity) row.firstElementChild.outerHTML = identity;
      if (row.enabled !== d.isEnabled) {
        row.querySelector('[data-action="toggle-enable"]').textContent = d.isEnabled ? "停用" : "启用";
        row.querySelector('[data-action="reconnect"]').disabled = !d.isEnabled;
      }
      const first = row.firstElementChild;
      while (first.nextSibling !== row.lastElementChild) first.nextSibling.remove();
    }
    row.identity = identity;
    row.enabled = d.isEnabled;
    row.lastElementChild.insertAdjacentHTML("beforebegin", data);
  });
  while (container.children.length > filtered.length) container.lastElementChild.remove();
}

function findDevice(deviceId) {
  return state.devices.find((d) => d.deviceId === deviceId) || null;
}

function displayConnectionTime(id, iso, emptyLabel) {
  const el = $(id);
  if (el.dateTime === (iso || "") && el.textContent) return;
  if (!iso) {
    el.removeAttribute("datetime");
    el.textContent = emptyLabel;
    return;
  }
  el.dateTime = iso;
  const [date, clock] = formatDateTime(iso).split(" ");
  const day = document.createElement("span");
  day.textContent = date;
  el.textContent = "";
  el.append(day, " " + clock);
}

function refreshDeviceDetail() {
  if (!state.detailDeviceId) return;
  const d = findDevice(state.detailDeviceId);
  if (!d) {
    closeModal("device-detail-modal");
    showToast("这台设备已被移除", "info");
    return;
  }
  const st = getStateMeta(d.state);
  const retrying = st.key === "Reconnecting";
  const lost = d.isEnabled && st.key !== "Connected" && d.lastDisconnectedAt &&
    Date.parse(d.lastDisconnectedAt) >= Date.parse(d.lastConnectedAt);
  const text = (node, value) => {
    if (node.textContent !== value) node.textContent = value;
  };
  const pill = $("detail-state");
  pill.className = "state-pill state-" + st.key;
  pill.firstElementChild.className = "status-dot " + st.dot;
  text(pill.lastElementChild, retrying ? "重连中" : st.label);
  text($("detail-id"), d.deviceId);
  text($("detail-name"), d.deviceName);
  displayConnectionTime("detail-first-connected-at", d.firstConnectedAt, "暂无记录");
  displayConnectionTime("detail-last-connected-at", d.lastConnectedAt, "暂无记录");
  displayConnectionTime("detail-last-disconnected-at", d.lastDisconnectedAt, "暂无断联记录");
  $("detail-last-disconnected-at").classList.toggle("text-amber", !!lost);
  let note = "断联时间以系统检测到连接中断为准，手动重连和停用不计入。";
  if (retrying) {
    note = lost ? "连接已中断，正在自动重连。重试期间保留本次断联时间。"
      : d.firstConnectedAt ? "正在重新连接设备。" : "尚未连接成功，正在自动重试。";
  } else if (st.key === "Disabled") {
    note = "设备已停用，保留此前的连接记录。";
  }
  text($("detail-connection-note"), note);
  text($("detail-zone"), d.networkZone || "默认区域");
  text($("detail-main"), [d.mainEqpId, d.mainEqpName].filter(Boolean).join(" · ") || "未设置");
  text($("detail-endpoint"), (d.host.includes(":") ? "[" + d.host + "]" : d.host) + ":" + d.port);
  text($("detail-bind"), d.localBindIp || "默认路由");
  text($("detail-trace"), d.traceType || "TrackIn");
  const windowMinutes = deviceDedupMinutes(d.dedupWindowSeconds, d.dedupWindowMs);
  text($("detail-dedup"), windowMinutes ? windowMinutes + " 分钟" : d.dedupWindowSeconds === 0 ? "已关闭" : "跟随全局配置");
  const hasCode = d.lastBarcode && !(d.ignoreNoRead && d.lastBarcodeIsNoRead);
  text($("detail-barcode"), hasCode ? d.lastBarcode : "暂无记录");
  text($("detail-received"), hasCode ? formatDateTime(d.lastReceivedAt) : "—");
}

function openDeviceLogs(deviceId) {
  $("live-device-filter").value = deviceId;
  clearLiveLogs(true);
  switchLogTab("live");
  switchMainView("logs");
}

function upsertDeviceInState(snapshot) {
  if (!snapshot || !snapshot.deviceId) return;
  const idx = state.devices.findIndex((d) => d.deviceId === snapshot.deviceId);
  if (idx >= 0) {
    state.devices[idx] = snapshot;
  } else {
    state.devices.push(snapshot);
  }
  updateZoneFilterOptions();
  syncLogViewDropdowns();
  renderDeviceKpis();
  renderDevicesTable();
}

async function handleDeviceTableAction(e) {
  const btn = e.target.closest("button[data-action]");
  if (!btn || btn.disabled) return;

  const action = btn.dataset.action;
  if (action === "reset") {
    state.filterState = $("filter-device-state").value = "";
    state.filterZone = $("filter-device-zone").value = "";
    state.filterSearch = $("filter-device-search").value = "";
    renderDevicesTable();
    $("filter-device-search").focus();
    return;
  }
  const deviceId = btn.dataset.deviceId;
  const device = findDevice(deviceId);
  if (!device) return;

  if (action === "detail") {
    state.detailDeviceId = deviceId;
    refreshDeviceDetail();
    openModal("device-detail-modal");
  } else if (action === "edit") {
    await openDeviceModal(device);
  } else if (action === "toggle-enable") {
    const endpoint = device.isEnabled ? "disable" : "enable";
    btn.disabled = true;
    try {
      const updated = await apiFetch(`/api/devices/${encodeURIComponent(deviceId)}/${endpoint}`, {
        method: "POST"
      });
      upsertDeviceInState(updated);
      showToast(`设备 ${deviceId} 已${device.isEnabled ? "停用并断开连接" : "启用并拉起连接"}`, "success");
    } catch (err) {
      showToast(err.message || "操作失败", "error");
    } finally {
      btn.disabled = false;
    }
  } else if (action === "reconnect") {
    btn.disabled = true;
    try {
      await apiFetch(`/api/devices/${encodeURIComponent(deviceId)}/reconnect`, {
        method: "POST"
      });
      showToast(`已向设备 ${deviceId} 下发立即重连指令`, "info");
    } catch (err) {
      showToast(err.message || "触发重连失败", "error");
    } finally {
      btn.disabled = false;
    }
  } else if (action === "probe") {
    openSingleProbeModal(device);
  } else if (action === "logs") {
    openDeviceLogs(deviceId);
  } else if (action === "delete") {
    showConfirm({
      title: "删除设备",
      message: `删除设备 ${deviceId}（${device.deviceName}）将立即断开连接并移除台账，历史数据保留。确认删除？`,
      okText: "删除",
      okDanger: true,
      onConfirm: async () => {
        try {
          await apiFetch(`/api/devices/${encodeURIComponent(deviceId)}`, {
            method: "DELETE"
          });
          state.devices = state.devices.filter((d) => d.deviceId !== deviceId);
          updateZoneFilterOptions();
          syncLogViewDropdowns();
          renderDeviceKpis();
          renderDevicesTable();
          showToast(`设备 ${deviceId} 已删除`, "success");
          closeModal("confirm-modal");
        } catch (err) {
          showToast(err.message || "删除设备失败", "error");
        }
      }
    });
  }
}

// ==================== Device Upsert Modal ====================
function populateProtocolSelect(selectedKey) {
  const sel = $("dev-protocol");
  const list = [...state.protocols];
  if (selectedKey && !list.includes(selectedKey)) {
    list.push(selectedKey);
  }
  sel.innerHTML = list
    .map((p) => `<option value="${escapeHtml(p)}">${escapeHtml(p)}</option>`)
    .join("");
  sel.value = selectedKey || list[0] || "Generic.TcpClient";
}

function populateNicSelect(selectedIp) {
  const sel = $("dev-nic-select");
  const customInput = $("dev-nic-custom");
  const nics = [...state.networkInterfaces].sort((a, b) => Number(a.isLoopback) - Number(b.isLoopback));

  const options = [
    `<option value="">系统默认路由（自动）</option>`
  ];

  const knownIps = new Set();
  for (const nic of nics) {
    if (!nic.ipAddress) continue;
    knownIps.add(nic.ipAddress);
    const loopTag = nic.isLoopback ? " [回环]" : "";
    const maskPart = nic.subnetMask ? ` / ${nic.subnetMask}` : "";
    const label = `${nic.ipAddress} — ${nic.interfaceName}${maskPart}${loopTag}`;
    options.push(`<option value="${escapeHtml(nic.ipAddress)}">${escapeHtml(label)}</option>`);
  }
  options.push(`<option value="__CUSTOM__">手动输入本地出口 IP...</option>`);

  sel.innerHTML = options.join("");

  const val = (selectedIp || "").trim();
  if (!val) {
    sel.value = "";
    customInput.value = "";
    customInput.classList.add("hidden");
  } else if (knownIps.has(val)) {
    sel.value = val;
    customInput.value = "";
    customInput.classList.add("hidden");
  } else {
    sel.value = "__CUSTOM__";
    customInput.value = val;
    customInput.classList.remove("hidden");
  }
}

function setTailDelimiterFields(val) {
  const preset = $("dev-tail-preset");
  const custom = $("dev-tail-custom");
  const normalized = val === null || val === undefined ? "\\r\\n" : String(val);

  if (TAIL_PRESETS.includes(normalized)) {
    preset.value = normalized;
    custom.value = "";
    custom.classList.add("hidden");
  } else {
    preset.value = "__CUSTOM__";
    custom.value = normalized;
    custom.classList.remove("hidden");
  }
}

function setDeviceFormAlert(msg) {
  const el = $("device-form-alert");
  if (!msg) {
    el.classList.add("hidden");
    el.textContent = "";
    return;
  }
  el.textContent = msg;
  el.classList.remove("hidden");
}

// Keep focus changes local to the one scrollable area in the dialog.
function focusDeviceField(field) {
  field.focus({ preventScroll: true });
  const body = field.closest(".modal-body");
  const area = body.getBoundingClientRect();
  const rect = field.getBoundingClientRect();
  const bottom = field.id === "dev-dedup-minutes" ? $("dev-dedup-hint").getBoundingClientRect().bottom : rect.bottom;
  if (rect.top < area.top + 32) body.scrollTop += rect.top - area.top - 40;
  else if (bottom > area.bottom - 12) body.scrollTop += bottom - area.bottom + 16;
}

function bindDeviceSections() {
  const body = $("device-form").querySelector(".modal-body");
  const buttons = [...document.querySelectorAll("#device-modal .section-nav button")];
  const sections = buttons.map(button => $(button.getAttribute("aria-controls")));
  const topButton = $("btn-device-top");
  function updateSection() {
    const atEnd = body.scrollTop + body.clientHeight >= body.scrollHeight - 1;
    const heading = document.activeElement;
    const target = heading.classList.contains("form-section-title") ? sections.indexOf(heading.parentElement) : -1;
    // On taller screens the final two headings can share the same scroll limit.
    const active = atEnd && target >= 0 && sections[target].offsetTop >= body.scrollTop - 1 ? target
      : atEnd ? sections.length - 1 : sections.reduce((last, section, i) =>
        section.offsetTop <= body.scrollTop + 48 ? i : last, 0);
    buttons.forEach((button, index) => {
      if (index === active) button.setAttribute("aria-current", "location");
      else button.removeAttribute("aria-current");
    });
    topButton.disabled = body.scrollTop < 1;
  }
  function jump(section) {
    body.scrollTop = section === sections[0] ? 0 : section.offsetTop;
    const heading = section.querySelector(".form-section-title");
    heading.tabIndex = -1;
    heading.focus({ preventScroll: true });
    updateSection();
  }
  buttons.forEach((button, index) => button.addEventListener("click", () => jump(sections[index])));
  topButton.addEventListener("click", () => jump(sections[0]));
  body.addEventListener("scroll", updateSection);
  observeSize(body, () => {
    if (body.clientHeight) updateSection();
  });
}

function updateEnabledSwitchText() {
  $("dev-enabled-label").textContent = $("dev-enabled").checked ? "已启用" : "已停用";
}

function updateNoReadHint() {
  const ignore = $("dev-ignore-noread").checked;
  $("dev-noread-tokens").required = ignore;
  $("dev-noread-required").classList.toggle("hidden", !ignore);
  $("dev-noread-hint").textContent = ignore
    ? "匹配关键字的报文不计数、不记日志、不入库。空载和有板漏读都会被忽略。"
    : "匹配关键字的报文会记为 NR，计入读码率并保存在本地。";
}

// Only the UI uses minutes. Four decimal places round-trip every integer second.
function formatDedupMinutes(seconds) {
  return String(Number((seconds / 60).toFixed(4)));
}

function deviceDedupMinutes(seconds, legacyMs) {
  if (seconds > 0) return formatDedupMinutes(seconds);
  return legacyMs > 0 ? String(Number((legacyMs / 60000).toFixed(7))) : "";
}

function parseDedupMinutes(id, label, allowZero) {
  const el = $(id);
  const minutes = el.valueAsNumber;
  const seconds = Math.round(minutes * 60);
  if (!Number.isFinite(minutes) || minutes < 0 || minutes > 1440 || (!allowZero && minutes === 0)) {
    const range = allowZero ? "0 至 1440" : "大于 0 且不超过 1440";
    return { error: `${label}时长应为 ${range} 分钟。`, el };
  }
  if (minutes > 0 && seconds === 0) {
    return { error: `${label}时长太短，按整秒保存会变为 0。可填 0.0167 分钟（约 1 秒）。`, el };
  }
  return { value: seconds };
}

function updateDedupUi() {
  const mode = $("dev-dedup-mode").value;
  $("dev-dedup-minutes-wrap").classList.toggle("hidden", mode !== "custom");
  const hint = $("dev-dedup-hint");
  hint.textContent = mode === "custom" ? "最多 1440 分钟，支持小数，保存时四舍五入到整秒。"
    : mode === "legacy" ? `沿用旧防抖时长 ${deviceDedupMinutes(0, state.editingLegacyDedup.ms)} 分钟。切换模式并保存后会替换旧设置。`
    : "";
  hint.classList.toggle("hidden", !hint.textContent);
}

function setDedupFields(seconds, ms) {
  // A legacy millisecond window takes precedence over both 0 and -1.
  state.editingLegacyDedup = seconds <= 0 && ms > 0 ? { seconds, ms } : null;
  $("dev-dedup-legacy").hidden = !state.editingLegacyDedup;
  $("dev-dedup-legacy").disabled = !state.editingLegacyDedup;
  $("dev-dedup-mode").value = seconds > 0 ? "custom" : state.editingLegacyDedup ? "legacy" : seconds === 0 ? "off" : "global";
  $("dev-dedup-minutes").value = seconds > 0 ? formatDedupMinutes(seconds) : "1";
  updateDedupUi();
}

async function openDeviceModal(device = null) {
  setDeviceFormAlert("");
  // Refresh NICs & protocols in background before displaying
  await Promise.allSettled([loadProtocols(), loadNetworkInterfaces()]);
  if (!state.authenticated) return;

  const isEdit = !!device;
  state.editingDeviceId = isEdit ? device.deviceId : null;

  $("device-modal-title").textContent = isEdit ? `编辑 · ${device.deviceId}` : "新增设备";
  $("device-submit-btn").textContent = isEdit ? "保存" : "新增";

  const idInput = $("dev-id");
  idInput.value = isEdit ? device.deviceId : "";
  idInput.readOnly = isEdit;

  $("dev-name").value = isEdit ? device.deviceName : "";
  $("dev-main-eqp-id").value = isEdit ? (device.mainEqpId || "") : "";
  $("dev-main-eqp-name").value = isEdit ? (device.mainEqpName || "") : "";
  $("dev-zone").value = isEdit ? device.networkZone : state.filterZone || "";
  populateProtocolSelect(isEdit ? device.protocolKey : "Generic.TcpClient");
  $("dev-enabled").checked = isEdit ? !!device.isEnabled : true;
  updateEnabledSwitchText();
  $("dev-remark").value = isEdit ? (device.remark || "") : "";

  $("dev-host").value = isEdit ? device.host : "";
  $("dev-port").value = isEdit ? device.port : 4321;
  populateNicSelect(isEdit ? device.localBindIp : "");
  $("dev-connect-timeout").value = isEdit ? device.connectTimeoutMs : 5000;
  $("dev-keepalive-time").value = isEdit ? device.keepAliveTimeMs : 15000;
  $("dev-keepalive-intv").value = isEdit ? device.keepAliveIntervalMs : 5000;
  $("dev-max-reconnect").value = isEdit ? device.maxReconnectDelayMs : 10000;

  $("dev-header").value = isEdit ? (device.headerPrefix || "") : "";
  setTailDelimiterFields(isEdit ? device.tailDelimiter : "\\r\\n");
  $("dev-encoding").value = isEdit && device.encodingName ? device.encodingName : "ASCII";
  $("dev-frame-timeout").value = isEdit ? device.frameTimeoutMs : 50;

  const traceType = device?.traceType?.trim() || "TrackIn";
  const traceSelect = $("dev-trace-type");
  const traceHint = $("dev-trace-hint");
  // Never silently turn a legacy custom value into an inbound scan.
  traceSelect.value = [...traceSelect.options].find(o => o.value.toLowerCase() === traceType.toLowerCase())?.value || "";
  traceHint.textContent = traceSelect.value ? "" : `旧值“${traceType}”不在可选范围内，请重新选择。`;
  traceHint.classList.toggle("hidden", !!traceSelect.value);
  $("dev-slice-type").value = isEdit ? (device.sliceType || "") : "";
  $("dev-default-lot-id").value = isEdit ? (device.defaultLotId || "") : "";
  $("dev-noread-tokens").value = isEdit ? (device.noReadTokens ?? "NoRead") : "NoRead,NR";
  $("dev-ignore-noread").checked = isEdit ? !!device.ignoreNoRead : true;
  updateNoReadHint();
  setDedupFields(
    isEdit && Number.isInteger(device.dedupWindowSeconds) ? device.dedupWindowSeconds : -1,
    isEdit ? (device.dedupWindowMs ?? 0) : 0
  );

  openModal("device-modal", isEdit ? $("dev-name") : $("dev-id"));
}

async function handleDeviceFormSubmit(e) {
  e.preventDefault();
  setDeviceFormAlert("");

  const deviceId = $("dev-id").value.trim();
  const deviceName = $("dev-name").value.trim();
  const mainEqpId = $("dev-main-eqp-id").value.trim();
  const mainEqpName = $("dev-main-eqp-name").value.trim();
  const networkZone = $("dev-zone").value.trim() || "默认区域";
  const protocolKey = $("dev-protocol").value || "Generic.TcpClient";
  const host = $("dev-host").value.trim();
  const port = $("dev-port").valueAsNumber;

  const nicSel = $("dev-nic-select").value;
  const localBindIp = nicSel === "__CUSTOM__" ? $("dev-nic-custom").value.trim() : nicSel;

  const tailPreset = $("dev-tail-preset").value;
  const tailDelimiter = tailPreset === "__CUSTOM__" ? $("dev-tail-custom").value : tailPreset;

  const traceType = $("dev-trace-type").value;
  if (traceType !== "TrackIn" && traceType !== "TrackOut") {
    setDeviceFormAlert("追踪类型请选择 TrackIn 或 TrackOut。");
    focusDeviceField($("dev-trace-type"));
    return;
  }
  const sliceType = $("dev-slice-type").value.trim();
  const defaultLotId = $("dev-default-lot-id").value.trim();

  const dedupMode = $("dev-dedup-mode").value;
  let dedupWindowSeconds = -1;
  let dedupWindowMs = 0;

  if (dedupMode === "legacy" && state.editingLegacyDedup) {
    dedupWindowSeconds = state.editingLegacyDedup.seconds;
    dedupWindowMs = state.editingLegacyDedup.ms;
  } else if (dedupMode === "off") {
    dedupWindowSeconds = 0;
  } else if (dedupMode === "custom") {
    const dedup = parseDedupMinutes("dev-dedup-minutes", "自定义入库去重", false);
    if (dedup.error) {
      setDeviceFormAlert(dedup.error);
      focusDeviceField(dedup.el);
      return;
    }
    dedupWindowSeconds = dedup.value;
  }

  for (const field of $("device-form").querySelectorAll('input[type="number"]')) {
    if (!field.getClientRects().length || field.validity.valid) continue;
    const name = field.labels[0]?.textContent.replace("*", "").trim() || "参数";
    setDeviceFormAlert(`${name} 必须为 ${field.min} 至 ${field.max} 之间的整数。`);
    focusDeviceField(field);
    return;
  }

  const payload = {
    deviceId,
    deviceName,
    mainEqpId,
    mainEqpName,
    defaultLotId,
    sliceType,
    traceType,
    networkZone,
    protocolKey,
    host,
    port,
    localBindIp,
    isEnabled: $("dev-enabled").checked,
    connectTimeoutMs: $("dev-connect-timeout").valueAsNumber || 5000,
    headerPrefix: $("dev-header").value || "",
    tailDelimiter,
    encodingName: $("dev-encoding").value || "ASCII",
    noReadTokens: $("dev-noread-tokens").value.trim().replace(/，/g, ","),
    ignoreNoRead: $("dev-ignore-noread").checked,
    frameTimeoutMs: $("dev-frame-timeout").valueAsNumber || 50,
    dedupWindowMs,
    dedupWindowSeconds,
    keepAliveTimeMs: $("dev-keepalive-time").valueAsNumber || 15000,
    keepAliveIntervalMs: $("dev-keepalive-intv").valueAsNumber || 5000,
    maxReconnectDelayMs: $("dev-max-reconnect").valueAsNumber || 10000,
    remark: $("dev-remark").value.trim()
  };

  if (!deviceId) {
    setDeviceFormAlert("请填写设备编号。");
    focusDeviceField($("dev-id"));
    return;
  }
  if (!deviceName) {
    setDeviceFormAlert("请填写设备名称 / 工位。");
    focusDeviceField($("dev-name"));
    return;
  }
  if (!host) {
    setDeviceFormAlert("请填写目标主机 Host（IP 或域名）。");
    focusDeviceField($("dev-host"));
    return;
  }
  if (!Number.isInteger(port) || port < 1 || port > 65535) {
    setDeviceFormAlert("目标端口必须为 1 至 65535 之间的整数。");
    focusDeviceField($("dev-port"));
    return;
  }
  if (payload.ignoreNoRead && !payload.noReadTokens.split(",").some(token => token.trim())) {
    setDeviceFormAlert("开启忽略 NR 时，请填写读码器返回的无码关键字，例如 NoRead,NR。");
    focusDeviceField($("dev-noread-tokens"));
    return;
  }

  const isEdit = !!state.editingDeviceId;
  const btn = $("device-submit-btn");
  btn.disabled = true;
  btn.textContent = "保存中...";

  try {
    const url = isEdit
      ? `/api/devices/${encodeURIComponent(state.editingDeviceId)}`
      : "/api/devices";
    const snapshot = await apiFetch(url, {
      method: isEdit ? "PUT" : "POST",
      body: payload
    });
    upsertDeviceInState(snapshot);
    closeModal("device-modal");
    showToast(isEdit ? `已保存 ${deviceId}` : `已新增 ${deviceId}`, "success");
  } catch (err) {
    setDeviceFormAlert(err.message || "保存失败");
  } finally {
    btn.disabled = false;
    btn.textContent = isEdit ? "保存" : "新增";
  }
}

// ==================== Single & Batch Cross-Subnet Probe ====================
async function openSingleProbeModal(device) {
  state.probeSingleDeviceId = device.deviceId;
  $("probe-single-title").textContent = `连通探测 · ${device.deviceId}`;
  $("probe-single-subtitle").textContent = `${device.networkZone} · ${device.host}:${device.port} · ${device.localBindIp || "默认路由"}`;
  openModal("probe-single-modal");
  await runSingleProbe(device.deviceId);
}

async function runSingleProbe(deviceId) {
  const body = $("probe-single-body");
  const retryBtn = $("btn-probe-single-retry");
  retryBtn.disabled = true;
  body.innerHTML = `
    <div class="probe-loading">
      <div class="spinner"></div>
      <span>探测中...</span>
    </div>
  `;

  try {
    const res = await apiFetch(`/api/devices/${encodeURIComponent(deviceId)}/probe`, {
      method: "POST"
    });
    const meta = getProbeMeta(res.status);
    const bannerCls = `probe-banner-${meta.tone}`;
    const diagCls = `diag-${meta.tone}`;
    body.innerHTML = `
      <div class="probe-banner ${bannerCls}">
        <div>
          <div class="probe-banner-title">${escapeHtml(meta.label)}</div>
          <div class="mono" style="font-size:12px;margin-top:2px;">状态码: ${escapeHtml(res.status)}</div>
        </div>
        <div class="probe-rtt mono">${Number(res.latencyMs || 0)} ms</div>
      </div>
      <div class="detail-kv-grid">
        <div class="detail-kv">
          <div class="detail-kv-label">解析目标端点 (ResolvedEndpoint)</div>
          <div class="detail-kv-val mono">${escapeHtml(res.resolvedEndpoint || "-")}</div>
        </div>
        <div class="detail-kv">
          <div class="detail-kv-label">往返耗时 (RTT)</div>
          <div class="detail-kv-val mono">${Number(res.latencyMs || 0)} ms</div>
        </div>
      </div>
      <div class="diag-box ${diagCls}">
        <strong>诊断结论与排障建议：</strong><br />
        ${escapeHtml(res.diagnosticMessage || "无附加诊断信息")}
      </div>
    `;
  } catch (err) {
    body.innerHTML = `
      <div class="alert alert-danger">${escapeHtml(err.message || "探测请求执行失败")}</div>
    `;
  } finally {
    retryBtn.disabled = false;
  }
}

function openBatchProbeModal() {
  const zoneSel = $("probe-batch-zone");
  if (state.filterZone) {
    zoneSel.value = state.filterZone;
  } else {
    zoneSel.value = "";
  }
  $("probe-batch-summary").innerHTML = "";
  $("probe-batch-tbody").innerHTML = `
    <tr><td colspan="8" class="empty-cell">选择区域后开始探测</td></tr>
  `;
  openModal("probe-batch-modal");
  runBatchProbe();
}

async function runBatchProbe() {
  const zone = $("probe-batch-zone").value || null;
  const btn = $("btn-run-batch-probe");
  const tbody = $("probe-batch-tbody");
  const summary = $("probe-batch-summary");

  btn.disabled = true;
  btn.textContent = "探测中...";
  summary.innerHTML = "";
  tbody.innerHTML = `
    <tr>
      <td colspan="8" class="empty-cell">
        <div class="probe-loading" style="padding:14px;">
          <div class="spinner"></div>
          <span>并发探测中...</span>
        </div>
      </td>
    </tr>
  `;

  try {
    const items = await apiFetch("/api/devices/probe-batch", {
      method: "POST",
      body: { networkZone: zone, deviceIds: null }
    });
    const list = Array.isArray(items) ? items : [];
    if (list.length === 0) {
      tbody.innerHTML = `<tr><td colspan="8" class="empty-cell">当前筛选区域下没有可探测的设备。</td></tr>`;
      return;
    }

    let okCount = 0;
    let totalRtt = 0;
    for (const item of list) {
      if (item.result && String(item.result.status).toLowerCase() === "success") {
        okCount += 1;
        totalRtt += Number(item.result.latencyMs || 0);
      }
    }
    const failCount = list.length - okCount;
    const avgRtt = okCount > 0 ? Math.round(totalRtt / okCount) : null;

    summary.innerHTML = `
      <span class="tag tag-slate mono">总计 ${list.length}</span>
      <span class="tag tag-ok mono">连通 ${okCount}</span>
      <span class="tag ${failCount > 0 ? "tag-error" : "tag-slate"} mono">异常 ${failCount}</span>
      ${avgRtt !== null ? `<span class="tag tag-info mono">平均 RTT ${avgRtt} ms</span>` : ""}
    `;

    tbody.innerHTML = list.map((item) => {
      const r = item.result || {};
      const meta = getProbeMeta(r.status);
      const tagCls = meta.tone === "ok" ? "tag-ok" : meta.tone === "warn" ? "tag-warn" : "tag-error";
      return `
        <tr>
          <td><span class="zone-badge">${escapeHtml(item.networkZone || "默认区域")}</span></td>
          <td>
            <div class="dev-id mono">${escapeHtml(item.deviceId)}</div>
            <div class="dev-name">${escapeHtml(item.deviceName)}</div>
          </td>
          <td class="mono">${escapeHtml(item.host)}:${Number(item.port)}</td>
          <td>${item.localBindIp ? `<span class="nic-chip mono">${escapeHtml(item.localBindIp)}</span>` : `<span class="muted">默认路由</span>`}</td>
          <td><span class="tag ${tagCls}" title="${escapeHtml(r.status || "")}">${escapeHtml(meta.label)}</span></td>
          <td class="col-right mono">${Number(r.latencyMs || 0)} ms</td>
          <td class="mono">${escapeHtml(r.resolvedEndpoint || "-")}</td>
          <td style="max-width:340px;white-space:normal;">${escapeHtml(r.diagnosticMessage || "-")}</td>
        </tr>
      `;
    }).join("");
  } catch (err) {
    tbody.innerHTML = `<tr><td colspan="8" class="empty-cell text-red">${escapeHtml(err.message || "批量探测失败")}</td></tr>`;
  } finally {
    btn.disabled = false;
    btn.textContent = "开始探测";
  }
}

// ==================== Import / Export JSON ====================
function openImportModal() {
  state.importParsedDevices = null;
  $("import-file-input").value = "";
  $("import-overwrite").checked = false;
  $("import-alert").classList.add("hidden");
  $("import-preview").classList.add("hidden");
  $("import-result").classList.add("hidden");
  $("btn-submit-import").disabled = true;
  openModal("import-modal");
}

async function handleImportFileSelected(e) {
  const file = e.target.files && e.target.files[0];
  const alertEl = $("import-alert");
  const previewEl = $("import-preview");
  const resultEl = $("import-result");
  const submitBtn = $("btn-submit-import");

  alertEl.classList.add("hidden");
  previewEl.classList.add("hidden");
  resultEl.classList.add("hidden");
  state.importParsedDevices = null;
  submitBtn.disabled = true;

  if (!file) return;

  try {
    const text = await file.text();
    const parsed = JSON.parse(text);
    const list = Array.isArray(parsed)
      ? parsed
      : parsed && Array.isArray(parsed.devices)
      ? parsed.devices
      : null;

    if (!list || list.length === 0) {
      alertEl.className = "alert alert-danger";
      alertEl.textContent = "JSON 文件格式无效或不包含任何设备条目（需为设备数组或含 devices 数组的对象）。";
      alertEl.classList.remove("hidden");
      return;
    }

    state.importParsedDevices = list;
    previewEl.innerHTML = `已解析文件 <strong class="mono">${escapeHtml(file.name)}</strong>，共检测到 <strong class="mono">${list.length}</strong> 台设备配置，准备导入。`;
    previewEl.classList.remove("hidden");
    submitBtn.disabled = false;
  } catch {
    alertEl.className = "alert alert-danger";
    alertEl.textContent = "无法解析 JSON 文件，请确认文件为合法 UTF-8 JSON 格式。";
    alertEl.classList.remove("hidden");
  }
}

async function handleSubmitImport() {
  if (!state.importParsedDevices || state.importParsedDevices.length === 0) return;
  const btn = $("btn-submit-import");
  const resultEl = $("import-result");
  const alertEl = $("import-alert");

  alertEl.classList.add("hidden");
  btn.disabled = true;
  btn.textContent = "正在导入...";

  try {
    const res = await apiFetch("/api/devices/import", {
      method: "POST",
      body: {
        devices: state.importParsedDevices,
        overwriteExisting: $("import-overwrite").checked
      }
    });

    const errorsHtml =
      Array.isArray(res.errors) && res.errors.length > 0
        ? `<ul class="import-errors">${res.errors.map((err) => `<li>${escapeHtml(err)}</li>`).join("")}</ul>`
        : "";

    resultEl.innerHTML = `
      <div>
        <strong>导入完成：</strong>
        <span class="tag tag-ok mono">新增 ${Number(res.imported || 0)}</span>
        <span class="tag tag-info mono">更新 ${Number(res.updated || 0)}</span>
        <span class="tag ${res.failed > 0 ? "tag-error" : "tag-slate"} mono">失败 ${Number(res.failed || 0)}</span>
      </div>
      ${errorsHtml}
    `;
    resultEl.classList.remove("hidden");
    await loadDevices({ silent: true });
    showToast(`批量导入完成：新增 ${res.imported}、更新 ${res.updated}、失败 ${res.failed}`, res.failed > 0 ? "warn" : "success");
  } catch (err) {
    alertEl.className = "alert alert-danger";
    alertEl.textContent = err.message || "批量导入失败";
    alertEl.classList.remove("hidden");
  } finally {
    btn.disabled = false;
    btn.textContent = "开始导入";
  }
}

// ==================== Change Key Modal ====================
function openChangeKeyModal() {
  $("change-key-form").reset();
  $("change-key-alert").classList.add("hidden");
  openModal("change-key-modal", $("ck-current"));
}

async function handleChangeKeySubmit(e) {
  e.preventDefault();
  const alertEl = $("change-key-alert");
  alertEl.classList.add("hidden");

  const currentKey = $("ck-current").value;
  const newKey = $("ck-new").value;
  const confirmKey = $("ck-confirm").value;

  if (!currentKey) {
    alertEl.textContent = "请输入当前访问密钥。";
    alertEl.classList.remove("hidden");
    return;
  }
  if (!newKey || newKey.length < 6) {
    alertEl.textContent = "新访问密钥长度不能少于 6 位字符。";
    alertEl.classList.remove("hidden");
    return;
  }
  if (newKey !== confirmKey) {
    alertEl.textContent = "两次输入的新访问密钥不一致。";
    alertEl.classList.remove("hidden");
    return;
  }

  const btn = $("ck-submit-btn");
  btn.disabled = true;
  btn.textContent = "提交中...";
  try {
    await apiFetch("/api/auth/key", {
      method: "PUT",
      body: { currentKey, newKey },
      skipAuthRedirect: true
    });
    closeModal("change-key-modal");
    showToast("系统访问密钥已更新", "success");
  } catch (err) {
    if (err.status === 401) {
      // Distinguish expired session vs invalid currentKey
      try {
        const st = await apiFetch("/api/auth/status", { skipAuthRedirect: true });
        if (!st || !st.authenticated) {
          handleUnauthorized("会话已过期，请重新验证访问密钥");
          return;
        }
      } catch {
        // fallback show inline error
      }
    }
    alertEl.textContent = err.message || "修改访问密钥失败";
    alertEl.classList.remove("hidden");
  } finally {
    btn.disabled = false;
    btn.textContent = "确认修改";
  }
}

// ==================== SSE Realtime Stream & Live Updates ====================
let streamVersion = 0;
let historyRequestId = 0;
let filesRequestId = 0;
let pendingLiveRows = 0;

function clearLiveLogs(resume = false) {
  state.liveLogs = [];
  state.livePausedBuffer = [];
  state.livePausedNewCount = 0;
  if (resume) state.livePaused = false;
  updatePauseButtonUi();
  renderLiveLogs();
}

function updateSseStatusUi() {
  const pill = $("live-sse-status");
  const navDot = $("nav-sse-dot");
  if (!pill) return;

  if (state.livePaused && state.sseStatus === "connected") {
    pill.className = "sse-pill sse-paused";
    pill.innerHTML = `<span class="status-dot dot-warn"></span><span>已暂停</span>`;
  } else if (state.sseStatus === "connected") {
    pill.className = "sse-pill sse-connected";
    pill.innerHTML = `<span class="status-dot dot-ok"></span><span>实时在线</span>`;
  } else if (state.sseStatus === "connecting") {
    pill.className = "sse-pill sse-connecting";
    pill.innerHTML = `<span class="status-dot dot-connecting"></span><span>连接中</span>`;
  } else {
    pill.className = "sse-pill sse-error";
    pill.innerHTML = `<span class="status-dot dot-error"></span><span>重连中</span>`;
  }

  if (navDot) {
    navDot.classList.toggle("hidden", state.sseStatus !== "connected");
  }
}

function disconnectSse() {
  streamVersion++;
  if (state.sseReconnectTimer) {
    window.clearTimeout(state.sseReconnectTimer);
    state.sseReconnectTimer = null;
  }
  if (state.sse) {
    state.sse.close();
    state.sse = null;
  }
  state.sseStatus = "disconnected";
  if (!state.authenticated) {
    // Invalidate in-flight responses and remove previous session data from the DOM.
    historyRequestId++;
    filesRequestId++;
    state.sseFilterDeviceId = "";
    $("live-device-filter").value = "";
    clearLiveLogs(true);
    $("history-tbody").textContent = "";
    $("files-tbody").textContent = "";
    state.historyPage = 1;
    state.historyTotalCount = 0;
    updateHistoryPagination();
    $("files-count-info").textContent = "";
  }
  updateSseStatusUi();
}

function connectSse(deviceId = "") {
  disconnectSse();
  if (!state.authenticated || typeof EventSource !== "function") return;

  state.sseFilterDeviceId = deviceId || "";
  state.sseStatus = "connecting";
  updateSseStatusUi();

  const url = state.sseFilterDeviceId
    ? `/api/logs/stream?deviceId=${encodeURIComponent(state.sseFilterDeviceId)}`
    : "/api/logs/stream";

  const es = new EventSource(url);
  const version = streamVersion;
  state.sse = es;

  es.onopen = () => {
    if (state.sse !== es) return;
    state.sseStatus = "connected";
    state.sseRetryDelayMs = 1500;
    updateSseStatusUi();
  };

  es.addEventListener("log", (ev) => {
    if (state.sse !== es || !ev.data) return;
    let payload;
    try {
      payload = JSON.parse(ev.data);
    } catch {
      return;
    }
    handleIncomingSseEvent(payload);
  });

  es.onerror = () => {
    if (state.sse !== es) return;
    es.close();
    state.sse = null;
    state.sseStatus = "error";
    updateSseStatusUi();

    if (!state.authenticated) return;

    // Check auth status so expired sessions cleanly return to Auth Gate instead of looping
    apiFetch("/api/auth/status", { skipAuthRedirect: true })
      .then((st) => {
        if (version !== streamVersion || !state.authenticated) return;
        if (!st || !st.authenticated) {
          handleUnauthorized("登录会话已失效，请重新验证访问密钥");
          return;
        }
        scheduleSseReconnect();
      })
      .catch(() => {
        if (version === streamVersion) scheduleSseReconnect();
      });
  };
}

function scheduleSseReconnect() {
  if (state.sseReconnectTimer || !state.authenticated) return;
  const delay = state.sseRetryDelayMs;
  state.sseRetryDelayMs = Math.min(10000, Math.round(state.sseRetryDelayMs * 1.6));
  state.sseReconnectTimer = window.setTimeout(() => {
    state.sseReconnectTimer = null;
    if (state.authenticated) {
      connectSse(state.sseFilterDeviceId);
    }
  }, delay);
}

function handleIncomingSseEvent(ev) {
  // 1. Live-patch Device Dashboard state in memory
  if (ev.deviceId) {
    const dev = findDevice(ev.deviceId);
    if (dev) {
      const kind = String(ev.kind || "").toUpperCase();
      if (kind === "STATE" && ev.state) {
        dev.state = ev.state;
        dev.stateReason = ev.message || "";
        if (ev.connectionTimes) {
          dev.firstConnectedAt = ev.connectionTimes.firstConnectedAt;
          dev.lastConnectedAt = ev.connectionTimes.lastConnectedAt;
          dev.lastDisconnectedAt = ev.connectionTimes.lastDisconnectedAt;
        }
        scheduleDeviceTableRender();
      } else if (kind === "BARCODE") {
        dev.lastBarcode = ev.barcode || "";
        dev.lastBarcodeIsNoRead = !!ev.isNoRead;
        dev.lastReceivedAt = ev.occurredAt || new Date().toISOString();
        if (ev.isNoRead) {
          dev.todayNoReadCount = Number(dev.todayNoReadCount || 0) + 1;
        } else {
          dev.todayOkCount = Number(dev.todayOkCount || 0) + 1;
        }
        const total = Number(dev.todayOkCount || 0) + Number(dev.todayNoReadCount || 0);
        dev.readRatePercent = total > 0 ? Math.round((dev.todayOkCount * 10000) / total) / 100 : 0;
        scheduleDeviceTableRender();
      }
    }
  }

  // The dashboard subscribes to all devices. Keep its updates out of a filtered log.
  const selectedDevice = $("live-device-filter").value;
  if (selectedDevice && selectedDevice !== ev.deviceId) return;

  // 2. Append to Live Logs or bounded Pause Buffer (strict OOM cap = 500)
  if (state.livePaused) {
    state.livePausedBuffer.push(ev);
    if (state.livePausedBuffer.length > MAX_LIVE_LOGS) {
      state.livePausedBuffer.shift();
    }
    if (state.livePausedNewCount < MAX_LIVE_LOGS) {
      state.livePausedNewCount++;
      updatePauseButtonUi();
    }
    return;
  }

  state.liveLogs.push(ev);
  if (state.liveLogs.length > MAX_LIVE_LOGS) {
    state.liveLogs.splice(0, state.liveLogs.length - MAX_LIVE_LOGS);
  }

  if (state.activeView === "logs" && state.activeLogTab === "live") {
    scheduleLiveLogRender();
  }
}

function updateLiveBufferCounter() {
  const el = $("live-buffer-counter");
  if (el) {
    el.textContent = `${state.liveLogs.length} / ${MAX_LIVE_LOGS}`;
  }
}

function updatePauseButtonUi() {
  const btn = $("btn-live-pause");
  const txt = $("live-pause-text");
  if (!btn || !txt) return;
  if (state.livePaused) {
    btn.classList.add("btn-warning-active");
    txt.textContent = state.livePausedNewCount === MAX_LIVE_LOGS
      ? `恢复（最近 ${MAX_LIVE_LOGS} 条）`
      : state.livePausedNewCount > 0
      ? `恢复 (+${state.livePausedNewCount})`
      : "恢复";
  } else {
    btn.classList.remove("btn-warning-active");
    txt.textContent = "暂停";
  }
  updateSseStatusUi();
}

function scheduleLiveLogRender() {
  pendingLiveRows = Math.min(MAX_LIVE_LOGS, pendingLiveRows + 1);
  if (state.liveRenderScheduled) return;
  state.liveRenderScheduled = true;
  window.requestAnimationFrame(() => {
    state.liveRenderScheduled = false;
    if (pendingLiveRows && state.activeView === "logs" && state.activeLogTab === "live") {
      renderLiveLogs(true);
    }
  });
}

function renderLiveLogRowHtml(ev) {
  const kind = String(ev.kind || "EVENT").toUpperCase();
  const level = String(ev.level || "INFO").toUpperCase();
  let badgeCls = "lb-info";
  let badgeText = level;
  let contentHtml = "";

  if (kind === "BARCODE") {
    if (ev.isNoRead) {
      badgeCls = "lb-noread";
      badgeText = "NoRead";
      contentHtml = `<span class="term-barcode-noread">${escapeHtml(ev.barcode || "NoRead")}</span>`;
    } else {
      badgeCls = "lb-ok";
      badgeText = "OK";
      contentHtml = `<span class="term-barcode">${escapeHtml(ev.barcode || "")}</span>`;
    }
    if (ev.rawPayload && ev.rawPayload !== ev.barcode) {
      contentHtml += `<span class="term-raw">RAW: ${escapeHtml(ev.rawPayload)}</span>`;
    }
    if (state.liveShowHex && ev.rawHex) {
      contentHtml += `<div class="term-hex">HEX: ${escapeHtml(ev.rawHex)}</div>`;
    }
  } else if (kind === "STATE") {
    badgeCls = "lb-state";
    badgeText = "STATE";
    const stLabel = ev.state ? getStateMeta(ev.state).label : "";
    contentHtml = `<span>${stLabel ? `[${escapeHtml(stLabel)}] ` : ""}${escapeHtml(ev.message || "")}</span>`;
  } else {
    if (level === "ERROR") badgeCls = "lb-error";
    else if (level === "WARN") badgeCls = "lb-warn";
    else badgeCls = "lb-info";
    badgeText = level;
    const cat = ev.category ? `[${escapeHtml(ev.category)}] ` : "";
    contentHtml = `<span>${cat}${escapeHtml(ev.message || "")}</span>`;
  }

  const zoneHtml = ev.networkZone
    ? `<div class="term-zone">${escapeHtml(ev.networkZone)}</div>`
    : "";

  return `
    <div class="term-row">
      <div class="term-time">${escapeHtml(formatDateTime(ev.occurredAt, true))}</div>
      <div><span class="log-badge ${badgeCls}">${escapeHtml(badgeText)}</span></div>
      <div class="term-dev" title="${escapeHtml(ev.deviceId || "SYSTEM")}">
        <div>${escapeHtml(ev.deviceId || "SYSTEM")}</div>
        ${zoneHtml}
      </div>
      <div class="term-msg">${contentHtml}</div>
    </div>
  `.trim();
}

function renderLiveLogs(append = false) {
  const body = $("live-log-body");
  const keepRows = append ? state.liveLogs.length - pendingLiveRows : 0;
  pendingLiveRows = 0;
  updateLiveBufferCounter();

  if (state.liveLogs.length === 0) {
    body.innerHTML = `<div class="terminal-empty">等待实时数据...</div>`;
    return;
  }

  // Append only the current frame's new rows and trim expired ones in place.
  if (keepRows > 0 && body.childElementCount >= keepRows) {
    while (body.childElementCount > keepRows) body.firstElementChild.remove();
    body.insertAdjacentHTML("beforeend", state.liveLogs.slice(keepRows).map(renderLiveLogRowHtml).join(""));
  } else {
    body.innerHTML = state.liveLogs.map(renderLiveLogRowHtml).join("");
  }
  if (!state.livePaused) {
    body.scrollTop = body.scrollHeight;
  }
}

// ==================== View 3: Logs Sub-Tabs, History & Files ====================
function syncLogViewDropdowns() {
  const zones = distinctZones();
  const deviceOptions = state.devices
    .map((d) => `<option value="${escapeHtml(d.deviceId)}">${escapeHtml(d.deviceId)} — ${escapeHtml(d.deviceName)}</option>`)
    .join("");

  // Live filter
  const liveSel = $("live-device-filter");
  const prevLive = liveSel.value;
  liveSel.innerHTML = `<option value="">全部设备</option>${deviceOptions}`;
  if (prevLive && findDevice(prevLive)) liveSel.value = prevLive;
  if (prevLive && !liveSel.value) {
    clearLiveLogs(true);
    if (state.sseFilterDeviceId) connectSse("");
  }

  // History zone
  const hzSel = $("hist-zone");
  const prevHz = hzSel.value;
  hzSel.innerHTML = `<option value="">全部区域</option>` +
    zones.map((z) => `<option value="${escapeHtml(z)}">${escapeHtml(z)}</option>`).join("");
  if (zones.includes(prevHz)) hzSel.value = prevHz;

  // History device
  const hdSel = $("hist-device");
  const prevHd = hdSel.value;
  const sysOpt = state.historyMode === "events" ? `<option value="SYSTEM">SYSTEM (系统审计与全局事件)</option>` : "";
  hdSel.innerHTML = `<option value="">全部设备</option>${sysOpt}${deviceOptions}`;
  if (prevHd && ((prevHd === "SYSTEM" && sysOpt) || findDevice(prevHd))) hdSel.value = prevHd;
  if (prevHz !== hzSel.value || prevHd !== hdSel.value) {
    historyRequestId++;
    state.historyPage = 1;
    state.historyLoadedOnce = false;
  }

  // Files device
  const fdSel = $("files-device-filter");
  const prevFd = fdSel.value;
  fdSel.innerHTML = `<option value="">全部归档日志</option><option value="SYSTEM">SYSTEM (系统与审计日志)</option>${deviceOptions}`;
  if (prevFd && (prevFd === "SYSTEM" || findDevice(prevFd))) fdSel.value = prevFd;
  if (prevFd !== fdSel.value) {
    filesRequestId++;
    state.filesLoadedOnce = false;
  }
}

function switchLogTab(tab) {
  state.activeLogTab = tab;
  document.querySelectorAll(".subtab").forEach((btn) => {
    const active = btn.dataset.logTab === tab;
    btn.classList.toggle("active", active);
    btn.setAttribute("aria-selected", active ? "true" : "false");
    btn.tabIndex = active ? 0 : -1;
  });

  $("log-tab-live").classList.toggle("hidden", tab !== "live");
  $("log-tab-history").classList.toggle("hidden", tab !== "history");
  $("log-tab-files").classList.toggle("hidden", tab !== "files");
  if (state.activeView !== "logs") return;

  if (tab === "live") {
    const desired = $("live-device-filter").value || "";
    if (!state.sse || state.sseFilterDeviceId !== desired) {
      connectSse(desired);
    }
    renderLiveLogs();
  } else if (tab === "history") {
    if (!state.historyLoadedOnce) {
      loadHistoryLogs();
    }
  } else if (tab === "files") {
    loadLogFiles();
  }
}

function switchHistoryMode(mode) {
  state.historyMode = mode;
  state.historyPage = 1;
  document.querySelectorAll(".seg-btn").forEach((btn) => {
    btn.classList.toggle("active", btn.dataset.historyMode === mode);
    btn.setAttribute("aria-pressed", String(btn.dataset.historyMode === mode));
  });

  const isBarcodes = mode === "barcodes";
  $("hist-barcode-only").classList.toggle("hidden", !isBarcodes);
  $("hist-event-cat-wrap").classList.toggle("hidden", isBarcodes);
  $("hist-event-lvl-wrap").classList.toggle("hidden", isBarcodes);
  $("hist-keyword").placeholder = isBarcodes
    ? "输入条码内容或原始报文关键词..."
    : "输入事件详情关键词...";

  syncLogViewDropdowns();
  loadHistoryLogs();
}

function buildHistoryQueryParams() {
  const params = new URLSearchParams();
  const zone = $("hist-zone").value;
  const deviceId = $("hist-device").value;
  const keyword = $("hist-keyword").value.trim();
  const fromVal = $("hist-from").value;
  const toVal = $("hist-to").value;

  if (zone) params.set("networkZone", zone);
  if (deviceId) params.set("deviceId", deviceId);
  if (keyword) params.set("keyword", keyword);
  if (fromVal) {
    const d = new Date(fromVal);
    if (!Number.isNaN(d.getTime())) params.set("from", d.toISOString());
  }
  if (toVal) {
    const d = new Date(toVal);
    if (!Number.isNaN(d.getTime())) {
      if (fromVal && new Date(fromVal) > d) throw new Error("结束时间不能早于起始时间");
      // The control selects minutes. SQLite uses an inclusive, seven-digit timestamp.
      const end = toVal.length === 16
        ? d.toISOString().replace(/:00\.000Z$/, ":59.9999999Z")
        : d.toISOString();
      params.set("to", end);
    }
  }

  if (state.historyMode === "barcodes") {
    const nr = $("hist-noread").value;
    if (nr === "true" || nr === "false") params.set("isNoRead", nr);
  } else {
    const cat = $("hist-category").value;
    const lvl = $("hist-level").value;
    if (cat) params.set("category", cat);
    if (lvl) params.set("level", lvl);
  }

  params.set("page", String(state.historyPage));
  params.set("pageSize", String(state.historyPageSize));
  return params;
}

// Use the existing column names as labels when log rows stack on narrow screens.
function labelLogCells(tbody) {
  const headers = tbody.closest("table").tHead.rows[0].cells;
  for (const row of tbody.rows) {
    for (const cell of row.cells) cell.dataset.label = headers[cell.cellIndex].textContent;
  }
}

async function loadHistoryLogs() {
  const requestId = ++historyRequestId;
  state.historyLoadedOnce = false;
  const thead = $("history-thead");
  const tbody = $("history-tbody");
  const isBarcodes = state.historyMode === "barcodes";

  tbody.dataset.mode = state.historyMode;
  thead.innerHTML = isBarcodes
    ? `
      <tr>
        <th style="width: 170px;">采码时间</th>
        <th style="width: 120px;">区域 / 网段</th>
        <th style="width: 150px;">设备编号</th>
        <th style="width: 85px;">结果</th>
        <th style="min-width: 180px;">条码内容</th>
        <th style="min-width: 180px;">原始报文</th>
        <th style="width: 130px;">事件 UUID</th>
      </tr>
    `
    : `
      <tr>
        <th style="width: 170px;">发生时间</th>
        <th style="width: 80px;">级别</th>
        <th style="width: 120px;">分类</th>
        <th style="width: 120px;">区域 / 网段</th>
        <th style="width: 150px;">设备编号</th>
        <th>事件详情</th>
      </tr>
    `;

  const colSpan = isBarcodes ? 7 : 6;
  $("history-page-info").textContent = "查询中…";
  for (const action of ["first", "prev", "next", "last"]) {
    $(`btn-hist-${action}`).disabled = true;
  }
  tbody.innerHTML = `<tr><td colspan="${colSpan}" class="empty-cell">正在查询历史记录...</td></tr>`;

  try {
    const params = buildHistoryQueryParams();
    const endpoint = isBarcodes ? "/api/logs/barcodes" : "/api/logs/events";
    const res = await apiFetch(`${endpoint}?${params.toString()}`);
    if (requestId !== historyRequestId) return;

    const items = Array.isArray(res.items) ? res.items : [];
    state.historyTotalCount = Number(res.totalCount || 0);
    state.historyPage = Number(res.page || state.historyPage);
    state.historyPageSize = Number(res.pageSize || state.historyPageSize);
    const lastPage = Math.max(1, Math.ceil(state.historyTotalCount / state.historyPageSize));
    if (state.historyPage > lastPage) {
      state.historyPage = lastPage;
      return loadHistoryLogs();
    }
    state.historyLoadedOnce = true;
    updateHistoryPagination();

    if (items.length === 0) {
      tbody.innerHTML = `<tr><td colspan="${colSpan}" class="empty-cell">暂无记录</td></tr>`;
      return;
    }

    if (isBarcodes) {
      tbody.innerHTML = items.map((r) => `
        <tr>
          <td class="mono">${escapeHtml(formatDateTime(r.receivedAt))}</td>
          <td><span class="zone-badge">${escapeHtml(r.networkZone || "-")}</span></td>
          <td class="mono" style="font-weight:600;">${escapeHtml(r.deviceId)}</td>
          <td><span class="tag ${r.isNoRead ? "tag-warn" : "tag-ok"}">${r.isNoRead ? "NoRead" : "OK"}</span></td>
          <td class="mono" style="font-weight:600;word-break:break-all;">${escapeHtml(r.barcode)}</td>
          <td class="mono muted" style="word-break:break-all;">${escapeHtml(r.rawPayload)}</td>
          <td class="mono muted" title="${escapeHtml(r.eventUuid)}">${escapeHtml((r.eventUuid || "").slice(0, 12))}</td>
        </tr>
      `).join("");
    } else {
      tbody.innerHTML = items.map((r) => {
        const lvl = String(r.level || "INFO").toUpperCase();
        const lvlCls = lvl === "ERROR" ? "tag-error" : lvl === "WARN" ? "tag-warn" : "tag-info";
        return `
          <tr>
            <td class="mono">${escapeHtml(formatDateTime(r.occurredAt))}</td>
            <td><span class="tag ${lvlCls}">${escapeHtml(lvl)}</span></td>
            <td><span class="tag tag-slate mono">${escapeHtml(r.category || "-")}</span></td>
            <td><span class="zone-badge">${escapeHtml(r.networkZone || "-")}</span></td>
            <td class="mono" style="font-weight:600;">${escapeHtml(r.deviceId)}</td>
            <td style="word-break:break-word;">${escapeHtml(r.message)}</td>
          </tr>
        `;
      }).join("");
    }
    labelLogCells(tbody);
  } catch (err) {
    if (requestId !== historyRequestId) return;
    $("history-page-info").textContent = "查询失败";
    tbody.innerHTML = `<tr><td colspan="${colSpan}" class="empty-cell text-red">${escapeHtml(err.message || "历史查询失败")}</td></tr>`;
  }
}

function updateHistoryPagination() {
  const totalPages = Math.max(1, Math.ceil(state.historyTotalCount / state.historyPageSize));
  $("history-page-info").textContent = `共 ${state.historyTotalCount.toLocaleString("zh-CN")} 条记录 · 第 ${state.historyPage} / ${totalPages} 页`;
  $("btn-hist-first").disabled = state.historyPage <= 1;
  $("btn-hist-prev").disabled = state.historyPage <= 1;
  $("btn-hist-next").disabled = state.historyPage >= totalPages;
  $("btn-hist-last").disabled = state.historyPage >= totalPages;
}

// ==================== Local Log Files ====================
async function loadLogFiles() {
  const requestId = ++filesRequestId;
  state.filesLoadedOnce = false;
  const tbody = $("files-tbody");
  const deviceId = $("files-device-filter").value;
  $("files-count-info").textContent = "加载中…";
  tbody.innerHTML = `<tr><td colspan="6" class="empty-cell">加载中...</td></tr>`;

  try {
    const query = deviceId ? `?deviceId=${encodeURIComponent(deviceId)}` : "";
    const files = await apiFetch(`/api/logs/files${query}`);
    if (requestId !== filesRequestId) return;
    if (!Array.isArray(files)) throw new Error("日志文件清单格式无效");
    state.filesLoadedOnce = true;
    const list = files;
    $("files-count-info").textContent = `共 ${list.length} 个文件`;

    if (list.length === 0) {
      tbody.innerHTML = `<tr><td colspan="6" class="empty-cell">暂无日志文件</td></tr>`;
      return;
    }

    tbody.innerHTML = list.map((f) => `
      <tr>
        <td class="mono">${escapeHtml(f.date)}</td>
        <td class="mono" style="font-weight:600;">${escapeHtml(f.fileName)}</td>
        <td class="mono">${escapeHtml(f.deviceId)}</td>
        <td class="col-right mono">${escapeHtml(formatBytes(f.sizeBytes))}</td>
        <td class="mono muted">${escapeHtml(formatDateTime(f.lastModifiedAt))}</td>
        <td class="col-right">
          <button
            type="button"
            class="act-btn act-btn-primary"
            data-download-date="${escapeHtml(f.date)}"
            data-download-name="${escapeHtml(f.fileName)}"
          >下载 .log</button>
        </td>
      </tr>
    `).join("");
    labelLogCells(tbody);
  } catch (err) {
    if (requestId !== filesRequestId) return;
    $("files-count-info").textContent = "加载失败";
    tbody.innerHTML = `<tr><td colspan="6" class="empty-cell text-red">${escapeHtml(err.message || "获取文件清单失败")}</td></tr>`;
  }
}

// ==================== View 4: Database Configuration ====================
function setDbConfigAlert(msg) {
  const el = $("db-config-alert");
  if (!msg) {
    el.classList.add("hidden");
    el.textContent = "";
    return;
  }
  el.textContent = msg;
  el.classList.remove("hidden");
}

function updateDbEnabledSwitchText() {
  $("db-sql-enabled-label").textContent = $("db-sql-enabled").checked ? "已启用" : "未启用";
}

function updateDbDraftStatus() {
  const status = $("db-edit-status");
  status.textContent = state.dbDirty ? "有未保存的修改" : "";
  status.classList.toggle("hidden", !state.dbDirty);
  const stored = state.dbConfig?.sqlServerUsingCustomConnectionString;
  const custom = $("db-sql-custom-conn");
  const clearing = $("db-sql-clear-custom").checked;
  custom.placeholder = stored && !clearing ? "已保存，留空保留原连接串" : "可选，优先于上方连接参数";
  $("db-custom-hint").textContent = custom.value.trim() || (stored && !clearing)
    ? "连接测试和保存将使用自定义连接串，忽略上方服务器、账号和加密参数。"
    : clearing ? "保存时将清除原连接串，改用上方参数。" : "";
}

function setDbBusy(busy) {
  state.dbBusy = busy;
  const locked = busy || !state.dbConfig;
  $("db-fields").disabled = locked;
  $("btn-db-test").disabled = locked;
  $("btn-db-save").disabled = locked;
  $("btn-db-reload").disabled = busy;
  $("database-config-form").setAttribute("aria-busy", String(busy));
  updateDbDraftStatus();
}

function renderDatabaseStatusCards() {
  const h = state.health;
  const c = state.dbConfig;
  if (!h) {
    for (const key of ["sqlite", "sql", "fallback", "memory"]) {
      const value = $(`db-stat-${key}`);
      const detail = $(`db-stat-${key}-sub`);
      value.textContent = "—";
      value.className = "kpi-value kpi-value-sm muted";
      detail.textContent = "暂时无法获取健康数据";
      detail.removeAttribute("title");
    }
    return;
  }

  // Card 1: Local SQLite
  const sqliteEl = $("db-stat-sqlite");
  const sqliteSub = $("db-stat-sqlite-sub");
  const sqliteOk = !!h.databaseHealthy;
  const mode = (c && c.sqliteJournalMode) || "WAL";
  sqliteEl.textContent = sqliteOk ? `${mode} 正常` : "异常";
  sqliteEl.className = `kpi-value kpi-value-sm mono ${sqliteOk ? "text-green" : "text-red"}`;
  if (c) {
    const sizeText = `${Number(c.sqliteDatabaseSizeMb || 0).toFixed(2)} MB`;
    const pathText = c.sqliteDatabasePath || "";
    const fileName = pathText.split(/[\\/]/).pop();
    sqliteSub.textContent = fileName ? `${sizeText} · ${fileName}` : sizeText;
    sqliteSub.title = pathText;
  } else {
    sqliteSub.textContent = (h && h.databaseMessage) || "--";
  }

  // Card 2: SQL Server Sink
  const sqlEl = $("db-stat-sql");
  const sqlSub = $("db-stat-sql-sub");
  const sqlEnabled = !!h.sqlServerEnabled;
  const sqlHealthy = !!h.sqlServerHealthy;
  if (!sqlEnabled) {
    sqlEl.textContent = "未启用";
    sqlEl.className = "kpi-value kpi-value-sm muted";
  } else if (sqlHealthy) {
    sqlEl.textContent = "在线正常";
    sqlEl.className = "kpi-value kpi-value-sm text-green";
  } else {
    sqlEl.textContent = "连接异常";
    sqlEl.className = "kpi-value kpi-value-sm text-red";
  }
  const tbl = (c && c.sqlServerTableName) || "";
  const msg = sqlEnabled ? h.sqlServerMessage : "";
  const sqlSubText = [tbl, msg].filter(Boolean).join(" · ") || "--";
  sqlSub.textContent = sqlSubText;
  sqlSub.title = sqlSubText;

  // Card 3: Fallback Backlog
  const sqlitePending = Number((h && h.pendingFallbackCount) || 0);
  const sqlPending = Number((h && h.sqlServerPendingFallbackCount) || 0);
  const totalPending = sqlitePending < 0 || sqlPending < 0 ? null : sqlitePending + sqlPending;
  const fbEl = $("db-stat-fallback");
  fbEl.textContent = totalPending === null ? "未知" : `${totalPending} 条`;
  fbEl.className = `kpi-value kpi-value-sm mono ${totalPending !== 0 ? "text-amber" : "text-green"}`;
  $("db-stat-fallback-sub").textContent = `SQLite ${sqlitePending < 0 ? "未知" : sqlitePending} · SQL Server ${sqlPending < 0 ? "未知" : sqlPending}${!sqlEnabled && sqlPending > 0 ? "（暂停）" : ""}`;

  // Card 4: Memory & OOM Guard
  const memEl = $("db-stat-memory");
  const memSub = $("db-stat-memory-sub");
  const ws = Number(h.workingSetMb || 0).toFixed(1);
  const heap = Number(h.managedHeapMb || 0).toFixed(1);
  const dedupCnt = Number(h.dedupCacheCount || 0);
  const dedupCap = Number(h.dedupCacheCapacity || 0);
  const dropped = Number(h.droppedLogCount || 0);
  memEl.innerHTML = `<span>${ws} MB</span> <span class="heap-value">堆 ${heap} MB</span>`;
  memEl.className = "kpi-value kpi-value-sm mono text-accent";
  const subStr = `去重 ${dedupCnt}/${dedupCap} · 丢弃日志 ${dropped}`;
  memSub.textContent = subStr;
  memSub.title = `${subStr} · 活跃 SSE ${Number(h.activeSseClients || 0)}`;
}

function populateDatabaseConfigForm(cfg) {
  if (!cfg) return;
  state.dbConfig = cfg;
  state.dbDirty = false;
  renderDbTestResultBox(null);
  setDbConfigAlert("");

  $("db-sql-enabled").checked = !!cfg.sqlServerEnabled;
  updateDbEnabledSwitchText();

  $("db-sql-host").value = cfg.sqlServerHost || "";
  $("db-sql-database").value = cfg.sqlServerDatabase || "";
  $("db-sql-user").value = cfg.sqlServerUserId || "";

  const pwdInput = $("db-sql-password");
  pwdInput.value = "";
  pwdInput.type = "password";
  document.querySelector('[data-toggle-password="db-sql-password"]').setAttribute("aria-pressed", "false");
  pwdInput.placeholder = cfg.sqlServerHasPassword ? "已保存密码（留空不修改）" : "输入登录密码";
  $("db-sql-clear-pwd").checked = false;
  $("db-sql-clear-pwd-wrap").classList.toggle("hidden", !cfg.sqlServerHasPassword);

  $("db-sql-table").value = cfg.sqlServerTableName || "dbo.PANEL_TRACE";
  $("db-sql-encrypt").value = cfg.sqlServerEncrypt || "Optional";
  $("db-sql-trust-cert").checked = cfg.sqlServerTrustServerCertificate !== false;

  const customInput = $("db-sql-custom-conn");
  customInput.value = "";
  $("db-sql-clear-custom").checked = false;
  $("db-sql-custom-badge").classList.toggle("hidden", !cfg.sqlServerUsingCustomConnectionString);
  $("db-sql-clear-custom-wrap").classList.toggle("hidden", !cfg.sqlServerUsingCustomConnectionString);

  $("db-sql-bulk-mode").value = cfg.sqlServerBulkWriteMode || "SqlBulkCopy";
  $("db-sql-batch-size").value = cfg.sqlServerBatchSize ?? 100;
  $("db-sql-flush-ms").value = cfg.sqlServerBatchFlushIntervalMs ?? 500;
  $("db-sql-timeout").value = cfg.sqlServerCommandTimeoutSeconds ?? 30;
  $("db-global-dedup-min").value = formatDedupMinutes(cfg.globalIngestDedupWindowSeconds ?? 0);
  $("db-sql-dedup-min").value = formatDedupMinutes(cfg.sqlServerDedupWindowSeconds ?? 0);

  $("db-sql-db-dedup").checked = cfg.sqlServerEnableDatabaseDedupCheck !== false;
  $("db-sql-skip-noread").checked = cfg.sqlServerSkipNoRead !== false;
  $("db-sql-utc").checked = !!cfg.sqlServerUseUtcDateTime;
  $("db-sql-auto-create").checked = !!cfg.sqlServerAutoCreateTableIfNotExists;

  $("db-sqlite-retention").value = cfg.sqliteRetentionDays ?? 90;
  $("db-log-retention").value = cfg.logRetentionDays ?? 30;

  $("db-updated-at").textContent = cfg.updatedAt ? `更新于 ${formatDateTime(cfg.updatedAt)}` : "";
}

async function loadDatabaseConfig(manual = false) {
  if (state.dbBusy) return;
  const session = state.session;
  setDbBusy(true);
  setDbConfigAlert("");
  try {
    const cfg = await apiFetch("/api/database/config");
    if (session !== state.session) return;
    populateDatabaseConfigForm(cfg);
    renderDatabaseStatusCards();
    if (manual) showToast("已重新加载当前配置", "info");
  } catch (err) {
    if (session === state.session) setDbConfigAlert(`加载失败，${err.message || "请重试"}`);
  } finally {
    if (session === state.session) setDbBusy(false);
  }
}

function collectDatabaseConfigDraft() {
  const parseRange = (id, label, min, max) => {
    const n = $(id).valueAsNumber;
    if (!Number.isInteger(n) || n < min || n > max) {
      return { error: `${label} 必须为 ${min} 至 ${max} 之间的整数`, el: $(id) };
    }
    return { value: n };
  };

  const batchSize = parseRange("db-sql-batch-size", "单批条数", 1, 2000);
  if (batchSize.error) return batchSize;
  const flushMs = parseRange("db-sql-flush-ms", "攒批刷新间隔", 50, 60000);
  if (flushMs.error) return flushMs;
  const timeoutSec = parseRange("db-sql-timeout", "命令超时", 5, 300);
  if (timeoutSec.error) return timeoutSec;
  const globalDedup = parseDedupMinutes("db-global-dedup-min", "全局入库去重", true);
  if (globalDedup.error) return globalDedup;
  const sqlDedup = parseDedupMinutes("db-sql-dedup-min", "SQL 去重覆盖", true);
  if (sqlDedup.error) return sqlDedup;
  const sqliteRetention = parseRange("db-sqlite-retention", "SQLite 保留天数", 1, 3650);
  if (sqliteRetention.error) return sqliteRetention;
  const logRetention = parseRange("db-log-retention", "本地日志保留天数", 1, 365);
  if (logRetention.error) return logRetention;

  const pwdVal = $("db-sql-password").value;
  const customConnVal = $("db-sql-custom-conn").value.trim();

  return {
    payload: {
      sqlServerEnabled: $("db-sql-enabled").checked,
      sqlServerHost: $("db-sql-host").value.trim(),
      sqlServerDatabase: $("db-sql-database").value.trim(),
      sqlServerUserId: $("db-sql-user").value.trim(),
      sqlServerPassword: pwdVal,
      clearSqlServerPassword: pwdVal.length === 0 && $("db-sql-clear-pwd").checked,
      sqlServerTrustServerCertificate: $("db-sql-trust-cert").checked,
      sqlServerEncrypt: $("db-sql-encrypt").value || "Optional",
      sqlServerCustomConnectionString: customConnVal,
      clearCustomConnectionString: customConnVal.length === 0 && $("db-sql-clear-custom").checked,
      sqlServerTableName: $("db-sql-table").value.trim() || "dbo.PANEL_TRACE",
      sqlServerBulkWriteMode: $("db-sql-bulk-mode").value || "SqlBulkCopy",
      sqlServerBatchSize: batchSize.value,
      sqlServerBatchFlushIntervalMs: flushMs.value,
      sqlServerCommandTimeoutSeconds: timeoutSec.value,
      sqlServerEnableDatabaseDedupCheck: $("db-sql-db-dedup").checked,
      sqlServerDedupWindowSeconds: sqlDedup.value,
      sqlServerSkipNoRead: $("db-sql-skip-noread").checked,
      sqlServerUseUtcDateTime: $("db-sql-utc").checked,
      sqlServerAutoCreateTableIfNotExists: $("db-sql-auto-create").checked,
      globalIngestDedupWindowSeconds: globalDedup.value,
      sqliteRetentionDays: sqliteRetention.value,
      logRetentionDays: logRetention.value
    }
  };
}

function renderDbTestResultBox(result, errorMsg = "") {
  const box = $("db-test-result");
  if (!result && !errorMsg) {
    box.classList.add("hidden");
    box.innerHTML = "";
    return;
  }

  box.classList.remove("hidden");
  if (errorMsg) {
    box.innerHTML = `
      <div class="sqlserver-test-head">
        <strong>连接测试结果</strong>
        <span class="tag tag-error">测试失败</span>
      </div>
      <div class="text-red">${escapeHtml(errorMsg)}</div>
    `;
    return;
  }

  const tagCls = result.healthy ? "tag-ok" : "tag-error";
  const tagText = result.healthy ? "连通正常" : "连接异常";
  const chips = [`<span class="tag tag-slate">批量入库${result.enabled ? "已启用" : "未启用"}</span>`];
  if (result.tableName) chips.push(`<span class="tag tag-slate mono">表: ${escapeHtml(result.tableName)}</span>`);
  if (result.bulkWriteMode) chips.push(`<span class="tag tag-info mono">模式: ${escapeHtml(result.bulkWriteMode)}</span>`);
  if (Number.isFinite(Number(result.batchSize))) chips.push(`<span class="tag tag-slate mono">批大小: ${Number(result.batchSize)}</span>`);
  if (Number.isFinite(Number(result.batchFlushIntervalMs))) chips.push(`<span class="tag tag-slate mono">间隔: ${Number(result.batchFlushIntervalMs)} ms</span>`);
  chips.push(`<span class="tag ${Number(result.pendingFallbackCount || 0) > 0 ? "tag-warn" : "tag-slate"} mono">兜底: ${Number(result.pendingFallbackCount || 0)} 条</span>`);

  box.innerHTML = `
    <div class="sqlserver-test-head">
      <strong>连接测试结果</strong>
      <span class="tag ${tagCls}">${tagText}</span>
    </div>
    <div>${escapeHtml(result.message || tagText)}</div>
    <div class="sqlserver-test-meta">${chips.join("")}</div>
  `;
}

async function handleDatabaseDraftTest() {
  if (state.dbBusy || !state.dbConfig) return;
  const session = state.session;
  setDbConfigAlert("");
  const draft = collectDatabaseConfigDraft();
  if (draft.error) {
    setDbConfigAlert(draft.error);
    if (draft.el) draft.el.focus();
    return;
  }

  const btn = $("btn-db-test");
  setDbBusy(true);
  btn.textContent = "测试中...";
  const box = $("db-test-result");
  box.classList.remove("hidden");
  box.innerHTML = `
    <div class="probe-loading" style="padding:10px;">
      <div class="spinner"></div>
      <span>测试连接中...</span>
    </div>
  `;

  try {
    const res = await apiFetch("/api/database/test", {
      method: "POST",
      body: draft.payload
    });
    if (session !== state.session) return;
    renderDbTestResultBox(res);
  } catch (err) {
    if (session !== state.session) return;
    renderDbTestResultBox(null, err.message || "测试连接失败");
  } finally {
    if (session === state.session) {
      setDbBusy(false);
      btn.textContent = "测试连接";
      if (state.activeView === "database" && !modalOrigins.size) box.scrollIntoView({ block: "nearest" });
    }
  }
}

async function handleDatabaseConfigSave(e) {
  e.preventDefault();
  if (state.dbBusy || !state.dbConfig) return;
  const session = state.session;
  setDbConfigAlert("");
  const draft = collectDatabaseConfigDraft();
  if (draft.error) {
    setDbConfigAlert(draft.error);
    if (draft.el) draft.el.focus();
    return;
  }

  const btn = $("btn-db-save");
  setDbBusy(true);
  btn.textContent = "保存中...";
  try {
    const saved = await apiFetch("/api/database/config", {
      method: "PUT",
      body: draft.payload
    });
    if (session !== state.session) return;
    populateDatabaseConfigForm(saved);
    renderDatabaseStatusCards();
    loadHealth();
    showToast("数据库配置已保存并生效", "success");
  } catch (err) {
    if (session === state.session) setDbConfigAlert(err.message || "保存配置失败");
  } finally {
    if (session === state.session) {
      setDbBusy(false);
      btn.textContent = "保存并生效";
    }
  }
}

async function handleReplayFallback() {
  const btn = $("btn-db-replay-fallback");
  btn.disabled = true;
  btn.textContent = "补传中...";
  try {
    const res = await apiFetch("/api/database/replay-fallback", { method: "POST" });
    const msg = `补传完成：SQLite ${Number(res.sqliteReplayed || 0)} (余 ${Number(res.sqliteRemaining || 0)}) · SQL Server ${Number(res.sqlServerReplayed || 0)} (余 ${Number(res.sqlServerRemaining || 0)})`;
    const hasRemaining = Number(res.sqliteRemaining || 0) > 0 || Number(res.sqlServerRemaining || 0) > 0;
    showToast(msg, hasRemaining ? "warn" : "success", 4800);
    await loadHealth();
    renderDatabaseStatusCards();
  } catch (err) {
    showToast(err.message || "触发兜底补传失败", "error");
  } finally {
    btn.disabled = false;
    btn.textContent = "立即补传";
  }
}

// ==================== Event Bindings ====================
function bindEvents() {
  $("detail-edit").addEventListener("click", () => {
    const device = findDevice(state.detailDeviceId);
    closeModal("device-detail-modal");
    if (device) openDeviceModal(device);
  });
  $("detail-logs").addEventListener("click", () => {
    const id = state.detailDeviceId;
    closeModal("device-detail-modal");
    if (id) openDeviceLogs(id);
  });
  // Release the focused number input before the browser treats a wheel gesture as a step.
  for (const field of document.querySelectorAll('input[type="number"]')) {
    field.addEventListener("wheel", (event) => {
      if (event.deltaY && !event.ctrlKey && document.activeElement === field) field.blur();
    }, { passive: true });
  }

  // Browsers can send a click to the common ancestor of a text drag and its
  // release target. Dismiss only a genuine press and release on the same backdrop.
  let backdropPress = null;
  document.addEventListener("pointerdown", (e) => {
    backdropPress = e.isPrimary && e.button === 0 && e.target.classList.contains("modal-backdrop")
      ? { target: e.target, pointerId: e.pointerId, x: e.clientX, y: e.clientY } : null;
  }, true);
  document.addEventListener("pointercancel", () => { backdropPress = null; }, true);
  document.addEventListener("pointerup", (e) => {
    if (!backdropPress) return;
    const { target, pointerId, x, y } = backdropPress;
    if (pointerId !== e.pointerId || e.target !== target || document.elementFromPoint(e.clientX, e.clientY) !== target ||
        Math.hypot(e.clientX - x, e.clientY - y) > 6) backdropPress = null;
  }, true);
  document.addEventListener("click", (e) => {
    const press = backdropPress;
    backdropPress = null;
    const toggleBtn = e.target.closest("[data-toggle-password]");
    if (toggleBtn) {
      const target = $(toggleBtn.dataset.togglePassword);
      if (target) {
        target.type = target.type === "password" ? "text" : "password";
        toggleBtn.setAttribute("aria-pressed", String(target.type === "text"));
      }
      return;
    }

    const closeBtn = e.target.closest("[data-close-modal]");
    if (closeBtn) {
      closeModal(closeBtn.dataset.closeModal);
      return;
    }

    if (press?.target === e.target && e.target.id === [...modalOrigins.keys()].pop()) {
      closeModal(e.target.id);
    }
  });

  // Trap keyboard navigation in the topmost dialog and restore focus on close.
  document.addEventListener("keydown", (e) => {
    if (!modalOrigins.size || e.defaultPrevented || e.isComposing || e.keyCode === 229) return;
    const id = [...modalOrigins.keys()].pop();
    if (e.key === "Escape") {
      closeModal(id);
    } else if (e.key === "Tab") {
      const controls = modalControls($(id));
      const last = controls[controls.length - 1];
      const boundary = e.shiftKey ? controls[0] : last;
      if (document.activeElement === boundary || !$(id).contains(document.activeElement)) {
        e.preventDefault();
        (e.shiftKey ? last : controls[0])?.focus();
      }
    }
  });

  // Auth forms
  $("auth-init-form").addEventListener("submit", handleInitSubmit);
  $("auth-login-form").addEventListener("submit", handleLoginSubmit);

  // Topbar navigation & actions
  document.querySelectorAll(".nav-tab").forEach((btn) => {
    btn.addEventListener("click", () => switchMainView(btn.dataset.nav));
  });
  $("btn-logout").addEventListener("click", () => {
    if (!state.dbDirty) return handleLogout();
    showConfirm({
      title: "放弃修改并退出？", message: "尚未保存的数据库配置将丢失。", okText: "退出",
      onConfirm: handleLogout
    });
  });
  $("btn-open-change-key").addEventListener("click", openChangeKeyModal);
  $("change-key-form").addEventListener("submit", handleChangeKeySubmit);

  $("health-pill-btn").addEventListener("click", () => {
    state.sqlServerTestResult = null;
    renderHealthModal();
    openModal("health-modal");
    loadHealth();
  });
  $("btn-refresh-health-modal").addEventListener("click", () => loadHealth());
  $("btn-test-sqlserver").addEventListener("click", handleTestSqlServerConnection);

  // Confirm modal
  $("confirm-modal-ok").addEventListener("click", async () => {
    if (typeof state.confirmHandler === "function") {
      const btn = $("confirm-modal-ok");
      btn.disabled = true;
      try {
        await state.confirmHandler();
      } finally {
        btn.disabled = false;
      }
    }
  });

  // Device filters & actions
  setupDeviceLayout();
  $("filter-device-zone").addEventListener("change", (e) => {
    state.filterZone = e.target.value;
    renderDevicesTable();
  });
  $("filter-device-state").addEventListener("change", (e) => {
    state.filterState = e.target.value;
    renderDevicesTable();
  });
  $("filter-device-search").addEventListener("input", (e) => {
    state.filterSearch = e.target.value;
    renderDevicesTable();
  });
  $("btn-refresh-devices").addEventListener("click", () => loadDevices());
  $("btn-add-device").addEventListener("click", () => openDeviceModal(null));
  $("btn-batch-probe").addEventListener("click", openBatchProbeModal);
  $("btn-run-batch-probe").addEventListener("click", runBatchProbe);
  $("btn-probe-single-retry").addEventListener("click", () => {
    if (state.probeSingleDeviceId) runSingleProbe(state.probeSingleDeviceId);
  });
  $("btn-export-devices").addEventListener("click", () => {
    downloadProtectedFile("/api/devices/export", "devices-export.json");
  });
  $("btn-import-devices").addEventListener("click", openImportModal);
  $("import-file-input").addEventListener("change", handleImportFileSelected);
  $("btn-submit-import").addEventListener("click", handleSubmitImport);

  $("devices-tbody").addEventListener("click", handleDeviceTableAction);
  $("devices-cards").addEventListener("click", handleDeviceTableAction);

  // Device modal dynamic controls
  bindDeviceSections();
  bindZonePicker();
  $("dev-trace-type").addEventListener("change", () => {
    $("dev-trace-hint").textContent = "";
    $("dev-trace-hint").classList.add("hidden");
  });
  $("device-form").addEventListener("submit", handleDeviceFormSubmit);
  $("dev-enabled").addEventListener("change", updateEnabledSwitchText);
  $("dev-ignore-noread").addEventListener("change", updateNoReadHint);
  $("dev-nic-select").addEventListener("change", (e) => {
    const custom = $("dev-nic-custom");
    if (e.target.value === "__CUSTOM__") {
      custom.classList.remove("hidden");
      focusDeviceField(custom);
    } else {
      custom.classList.add("hidden");
    }
  });
  $("btn-reload-nics").addEventListener("click", async () => {
    const currentVal = $("dev-nic-select").value === "__CUSTOM__"
      ? $("dev-nic-custom").value.trim()
      : $("dev-nic-select").value;
    await loadNetworkInterfaces();
    populateNicSelect(currentVal);
    showToast(`已检测到 ${state.networkInterfaces.length} 个本机网络接口`, "info");
  });
  $("dev-tail-preset").addEventListener("change", (e) => {
    const custom = $("dev-tail-custom");
    if (e.target.value === "__CUSTOM__") {
      custom.classList.remove("hidden");
      focusDeviceField(custom);
    } else {
      custom.classList.add("hidden");
    }
  });
  $("dev-dedup-mode").addEventListener("change", () => {
    updateDedupUi();
    if ($("dev-dedup-mode").value === "custom") {
      focusDeviceField($("dev-dedup-minutes"));
    }
  });

  // Logs sub-tabs
  const logTabs = Array.from(document.querySelectorAll(".subtab"));
  logTabs.forEach((btn, index) => {
    const panel = $(`log-tab-${btn.dataset.logTab}`);
    btn.tabIndex = btn.dataset.logTab === state.activeLogTab ? 0 : -1;
    if (!btn.id) btn.id = `${panel.id}-button`;
    btn.setAttribute("aria-controls", panel.id);
    panel.setAttribute("role", "tabpanel");
    panel.setAttribute("aria-labelledby", btn.id);
    btn.addEventListener("click", () => switchLogTab(btn.dataset.logTab));
    btn.addEventListener("keydown", (e) => {
      const last = logTabs.length - 1;
      const next = {
        ArrowLeft: index === 0 ? last : index - 1,
        ArrowRight: index === last ? 0 : index + 1,
        Home: 0,
        End: last
      }[e.key];
      if (!Number.isInteger(next)) return;
      e.preventDefault();
      logTabs[next].focus();
      switchLogTab(logTabs[next].dataset.logTab);
    });
  });

  // Live SSE controls
  $("live-device-filter").addEventListener("change", (e) => {
    clearLiveLogs(true);
    connectSse(e.target.value);
  });
  $("btn-live-pause").addEventListener("click", () => {
    state.livePaused = !state.livePaused;
    if (!state.livePaused) {
      if (state.livePausedBuffer.length > 0) {
        state.liveLogs.push(...state.livePausedBuffer);
        if (state.liveLogs.length > MAX_LIVE_LOGS) {
          state.liveLogs.splice(0, state.liveLogs.length - MAX_LIVE_LOGS);
        }
        state.livePausedBuffer = [];
      }
      state.livePausedNewCount = 0;
      renderLiveLogs();
    }
    updatePauseButtonUi();
  });
  $("btn-live-clear").addEventListener("click", () => clearLiveLogs());
  $("live-show-hex").addEventListener("change", (e) => {
    state.liveShowHex = !!e.target.checked;
    renderLiveLogs();
  });

  // History logs controls
  document.querySelectorAll(".seg-btn").forEach((btn) => {
    btn.setAttribute("aria-pressed", String(btn.dataset.historyMode === state.historyMode));
    btn.addEventListener("click", () => switchHistoryMode(btn.dataset.historyMode));
  });
  $("history-filter-form").addEventListener("submit", (e) => {
    e.preventDefault();
    state.historyPage = 1;
    loadHistoryLogs();
  });
  $("btn-hist-reset").addEventListener("click", () => {
    $("hist-zone").value = "";
    $("hist-device").value = "";
    $("hist-noread").value = "";
    $("hist-category").value = "";
    $("hist-level").value = "";
    $("hist-from").value = "";
    $("hist-to").value = "";
    $("hist-keyword").value = "";
    state.historyPage = 1;
    loadHistoryLogs();
  });
  $("hist-page-size").addEventListener("change", (e) => {
    state.historyPageSize = Number.parseInt(e.target.value, 10) || 50;
    state.historyPage = 1;
    loadHistoryLogs();
  });
  $("btn-hist-first").addEventListener("click", () => {
    state.historyPage = 1;
    loadHistoryLogs();
  });
  $("btn-hist-prev").addEventListener("click", () => {
    if (state.historyPage > 1) {
      state.historyPage -= 1;
      loadHistoryLogs();
    }
  });
  $("btn-hist-next").addEventListener("click", () => {
    const totalPages = Math.max(1, Math.ceil(state.historyTotalCount / state.historyPageSize));
    if (state.historyPage < totalPages) {
      state.historyPage += 1;
      loadHistoryLogs();
    }
  });
  $("btn-hist-last").addEventListener("click", () => {
    state.historyPage = Math.max(1, Math.ceil(state.historyTotalCount / state.historyPageSize));
    loadHistoryLogs();
  });

  // Local log files controls
  $("files-device-filter").addEventListener("change", loadLogFiles);
  $("btn-refresh-files").addEventListener("click", loadLogFiles);
  $("files-tbody").addEventListener("click", (e) => {
    const btn = e.target.closest("button[data-download-date]");
    if (!btn) return;
    const date = btn.dataset.downloadDate;
    const name = btn.dataset.downloadName;
    const url = `/api/logs/files/download?date=${encodeURIComponent(date)}&name=${encodeURIComponent(name)}`;
    downloadProtectedFile(url, name);
  });

  // Database config view controls
  $("database-config-form").addEventListener("submit", handleDatabaseConfigSave);
  $("db-sql-enabled").addEventListener("change", updateDbEnabledSwitchText);
  $("db-dedup-help").addEventListener("toggle", ({ currentTarget }) => {
    if (currentTarget.open) currentTarget.scrollIntoView({ block: "nearest" });
  });
  $("db-fields").addEventListener("input", (e) => {
    if (state.dbBusy || !state.dbConfig) return;
    state.dbDirty = true;
    if (e.target.id === "db-sql-password") $("db-sql-clear-pwd").checked = false;
    if (e.target.id === "db-sql-custom-conn") $("db-sql-clear-custom").checked = false;
    if ($("db-sql-clear-pwd").checked) $("db-sql-password").value = "";
    if ($("db-sql-clear-custom").checked) $("db-sql-custom-conn").value = "";
    setDbConfigAlert("");
    renderDbTestResultBox(null);
    updateDbDraftStatus();
  });
  window.addEventListener("beforeunload", (e) => {
    if (!state.dbDirty) return;
    e.preventDefault();
    e.returnValue = true;
  });
  $("btn-db-test").addEventListener("click", handleDatabaseDraftTest);
  $("btn-db-reload").addEventListener("click", () => {
    const reload = () => {
      closeModal("confirm-modal");
      loadHealth();
      return loadDatabaseConfig(true);
    };
    if (!state.dbDirty) return reload();
    showConfirm({
      title: "重新加载数据库配置？", message: "重新加载会放弃当前未保存的修改。",
      okText: "放弃修改并加载", onConfirm: reload
    });
  });
  $("btn-db-replay-fallback").addEventListener("click", handleReplayFallback);
}

// ==================== Offline sky ====================
// The picture is static between resizes. Its seed and backing-store size are bounded,
// independent of the number of readers and the rate of incoming events.
function paintSky(canvas, w, h, login) {
  const ctx = canvas.getContext("2d");
  if (!ctx || !w || !h) return;
  const scale = Math.min(window.devicePixelRatio || 1, 1.5, Math.sqrt(2250000 / (w * h)));
  canvas.width = Math.round(w * scale);
  canvas.height = Math.round(h * scale);
  ctx.setTransform(scale, 0, 0, scale, 0, 0);

  let seed = 6321;
  const random = () => (seed = seed * 16807 % 2147483647) / 2147483647;
  const gauss = () => {
    const u = Math.max(1e-6, random());
    return Math.sqrt(-2 * Math.log(u)) * Math.cos(2 * Math.PI * random());
  };

  const nebula = (x, y, rx, ry, angle, stops) => {
    ctx.save();
    ctx.translate(x, y);
    if (angle) ctx.rotate(angle);
    ctx.scale(rx, ry);
    const g = ctx.createRadialGradient(0, 0, 0, 0, 0, 1);
    for (const [pos, col] of stops) g.addColorStop(pos, col);
    ctx.fillStyle = g;
    ctx.fillRect(-1, -1, 2, 2);
    ctx.restore();
  };

  const star = (x, y, radius, color) => {
    ctx.fillStyle = color;
    ctx.beginPath();
    ctx.arc(x, y, radius, 0, Math.PI * 2);
    ctx.fill();
  };

  const flare = (x, y, size, coreColor, haloColor) => {
    nebula(x, y, size * 1.4, size * 1.4, 0, [
      [0, haloColor],
      [0.45, haloColor.replace(/[\d.]+\)$/, "0.14)")],
      [1, "rgba(255,255,255,0)"]
    ]);
    ctx.save();
    ctx.translate(x, y);
    for (const [rx, ry, alpha] of [
      [size * 1.65, Math.max(0.75, size * 0.11), 0.92],
      [Math.max(0.75, size * 0.11), size * 1.45, 0.92],
      [size * 0.62, Math.max(0.55, size * 0.08), 0.42]
    ]) {
      ctx.save();
      if (alpha < 0.5) ctx.rotate(Math.PI / 4);
      ctx.scale(rx, ry);
      const g = ctx.createRadialGradient(0, 0, 0, 0, 0, 1);
      g.addColorStop(0, `rgba(255,253,248,${alpha})`);
      g.addColorStop(0.35, haloColor);
      g.addColorStop(1, "rgba(255,255,255,0)");
      ctx.fillStyle = g;
      ctx.fillRect(-1, -1, 2, 2);
      ctx.restore();
    }
    ctx.restore();
    star(x, y, Math.max(1.05, size * 0.16), coreColor);
  };

  const horizon = h * (login ? 0.74 : w <= 900 ? 0.69 : 0.59);
  const sun = w * (login ? 0.74 : 0.68);
  const rim = x => horizon + h * (login ? 0.36 : 0.42) * (x / w - 0.62) ** 2;

  // 1. Deep romantic zenith-to-horizon celestial gradient
  const sky = ctx.createLinearGradient(0, 0, 0, horizon * 1.18);
  sky.addColorStop(0, "#05091f");
  sky.addColorStop(0.24, "#0d1b49");
  sky.addColorStop(0.52, "#1f306e");
  sky.addColorStop(0.77, "#4d6bb8");
  sky.addColorStop(0.92, "#a1c0f2");
  sky.addColorStop(1, "#ecd6e7");
  ctx.fillStyle = sky;
  ctx.fillRect(0, 0, w, h);

  // 2. Layered screen-blended romantic nebulae & dawn blush
  ctx.save();
  ctx.globalCompositeOperation = "screen";
  // Upper-left dreamy teal-aqua aurora mist
  nebula(0.14 * w, 0.40 * horizon, 0.38 * w, 0.50 * h, -0.22, [
    [0, "rgba(52,198,244,0.34)"],
    [0.45, "rgba(94,234,212,0.13)"],
    [1, "rgba(52,198,244,0)"]
  ]);
  // Upper-right ethereal violet-orchid nebula
  nebula(0.84 * w, 0.24 * horizon, 0.45 * w, 0.52 * h, 0.24, [
    [0, "rgba(138,84,236,0.42)"],
    [0.48, "rgba(162,102,246,0.17)"],
    [1, "rgba(123,74,226,0)"]
  ]);
  // Galactic-heart soft rose-pink stardust cloud
  nebula(0.52 * w, 0.38 * horizon, 0.36 * w, 0.24 * h, -0.34, [
    [0, "rgba(228,112,174,0.28)"],
    [0.5, "rgba(244,158,202,0.11)"],
    [1, "rgba(224,108,168,0)"]
  ]);
  // Lower-left twilight periwinkle-amethyst glow
  nebula(0.24 * w, 0.78 * horizon, 0.34 * w, 0.32 * h, 0.1, [
    [0, "rgba(110,108,236,0.24)"],
    [0.55, "rgba(92,138,240,0.09)"],
    [1, "rgba(92,138,240,0)"]
  ]);
  // Warm apricot-rose dawn blush blossoming above rising horizon light
  nebula(sun, horizon * 0.96, 0.40 * w, 0.34 * h, 0, [
    [0, "rgba(245,162,188,0.48)"],
    [0.46, "rgba(255,172,152,0.20)"],
    [1, "rgba(245,162,188,0)"]
  ]);
  nebula(sun, horizon * 0.99, 0.24 * w, 0.20 * h, 0, [
    [0, "rgba(255,212,163,0.62)"],
    [0.52, "rgba(255,174,142,0.24)"],
    [1, "rgba(255,212,163,0)"]
  ]);
  ctx.restore();

  // 3. Painterly multi-octave smoothstep FBM Milky Way with dark cosmic dust rift
  const dust = Float32Array.from({ length: 16384 }, random);
  function smoothNoise(x, y) {
    const ix = Math.floor(x), iy = Math.floor(y);
    const dx = x - ix, dy = y - iy;
    const sx = dx * dx * (3 - 2 * dx);
    const sy = dy * dy * (3 - 2 * dy);
    const n00 = ((ix & 127) + ((iy & 127) << 7));
    const n10 = (((ix + 1) & 127) + ((iy & 127) << 7));
    const n01 = ((ix & 127) + (((iy + 1) & 127) << 7));
    const n11 = (((ix + 1) & 127) + (((iy + 1) & 127) << 7));
    const a = dust[n00] * (1 - sx) + dust[n10] * sx;
    const b = dust[n01] * (1 - sx) + dust[n11] * sx;
    return a * (1 - sy) + b * sy;
  }
  const fbm = (x, y) =>
    0.52 * smoothNoise(x, y) +
    0.27 * smoothNoise(x * 2.1 + 17.3, y * 2.1 + 9.7) +
    0.14 * smoothNoise(x * 4.4 + 31.1, y * 4.4 + 23.5) +
    0.07 * smoothNoise(x * 8.9 + 53.7, y * 8.9 + 41.2);

  const mwSpine = u => 0.70 - 0.65 * u + 0.072 * Math.sin(u * 5.2 + 0.35);
  const horizonRatio = horizon / h;

  const cloud = document.createElement("canvas");
  cloud.width = Math.min(720, Math.ceil(w / 2));
  cloud.height = Math.min(340, Math.ceil(h / 2));
  const brush = cloud.getContext("2d");
  const pixels = brush.createImageData(cloud.width, cloud.height);
  for (let y = 0, i = 0; y < cloud.height; y++) {
    const v = y / cloud.height;
    const hFade = Math.max(0, Math.min(1, (horizonRatio - v + 0.10) * 4.8));
    for (let x = 0; x < cloud.width; x++, i += 4) {
      if (hFade <= 0.001) {
        pixels.data[i + 3] = 0;
        continue;
      }
      const u = x / cloud.width;
      const n1 = fbm(u * 6.5, v * 5.2);
      const n2 = fbm(u * 11.5 + 19.4, v * 9.5 + 7.2);
      const dist = v - mwSpine(u) + 0.13 * (n1 - 0.5);
      const arm = Math.exp(-dist * dist * 16);
      const coreBoost = 0.42 + 0.58 * Math.exp(-((u - 0.52) ** 2) * 5.5);
      const core = Math.exp(-dist * dist * 46) * coreBoost;
      // Organic dark cosmic dust lane along the galactic equator
      const riftDist = dist + 0.032 * (n2 - 0.5);
      const rift = 1 - 0.54 * Math.exp(-riftDist * riftDist * 250) * Math.max(0, n2 * 1.18 - 0.14);
      const density = Math.max(0, (arm * (0.34 + 0.88 * n1) + core * (0.58 + 0.72 * n2)) * rift) * hFade;
      const coreMix = Math.min(1, core * 1.35);
      // Warm lavender-rose galactic heart blending into misty ice-blue galactic arms
      const r = 118 + 128 * coreMix + 28 * u;
      const g = 194 - 22 * coreMix + 18 * n2;
      const b = 255 - 18 * coreMix * (1 - u);
      pixels.data[i] = Math.min(255, r);
      pixels.data[i + 1] = Math.min(255, g);
      pixels.data[i + 2] = Math.min(255, b);
      pixels.data[i + 3] = Math.min(255, density * 158);
    }
  }
  brush.putImageData(pixels, 0, 0);
  ctx.save();
  ctx.globalCompositeOperation = "screen";
  ctx.drawImage(cloud, 0, 0, w, h);

  // 4. Delicate layered Aurora Borealis ribbons hovering gracefully above the horizon
  const drawAurora = (pts, colorA, colorB, peakAlpha) => {
    const [x0, y0, cx1, cy1, cx2, cy2, x3, y3] = pts;
    const grad = ctx.createLinearGradient(x0, y0, x3, y3);
    grad.addColorStop(0, "rgba(94,242,230,0)");
    grad.addColorStop(0.26, colorA);
    grad.addColorStop(0.66, colorB);
    grad.addColorStop(1, "rgba(192,132,252,0)");
    ctx.lineCap = "round";
    for (const [lw, mult, dy] of [[44, 0.34, -6], [22, 0.58, 0], [8, 0.85, 3]]) {
      ctx.save();
      ctx.globalAlpha = peakAlpha * mult;
      ctx.strokeStyle = grad;
      ctx.lineWidth = lw;
      ctx.beginPath();
      ctx.moveTo(x0, y0 + dy);
      ctx.bezierCurveTo(cx1, cy1 + dy, cx2, cy2 + dy, x3, y3 + dy);
      ctx.stroke();
      ctx.restore();
    }
  };
  drawAurora(
    [w * 0.04, horizon * 0.78, w * 0.28, horizon * 0.50, w * 0.52, horizon * 0.72, w * 0.76, horizon * 0.42],
    "rgba(94,242,230,0.95)",
    "rgba(128,196,255,0.85)",
    0.15
  );
  drawAurora(
    [w * 0.22, horizon * 0.62, w * 0.48, horizon * 0.34, w * 0.72, horizon * 0.58, w * 0.96, horizon * 0.32],
    "rgba(192,132,252,0.95)",
    "rgba(244,158,210,0.85)",
    0.13
  );
  ctx.restore();

  // 5. Authentic multi-temperature starfield (~45% galactic band cluster, ~55% full sky)
  const palette = [
    { core: "#ffffff", halo: "rgba(218,242,255,0.52)" },   // diamond white
    { core: "#bce8ff", halo: "rgba(130,214,255,0.50)" },   // ice sapphire
    { core: "#ffe7b8", halo: "rgba(255,212,148,0.48)" },   // romantic champagne-gold
    { core: "#ffd4e5", halo: "rgba(255,168,208,0.46)" },   // soft rose-quartz
    { core: "#e4d4ff", halo: "rgba(198,164,255,0.48)" }    // pale lilac
  ];
  const pickTone = () => {
    const r = random();
    if (r < 0.42) return palette[0];
    if (r < 0.68) return palette[1];
    if (r < 0.82) return palette[2];
    if (r < 0.91) return palette[3];
    return palette[4];
  };

  const count = Math.min(2100, Math.floor(w * h / 520));
  const milkyCount = Math.floor(count * 0.45);
  for (let i = 0; i < count; i++) {
    let x, y;
    if (i < milkyCount) {
      const u = random();
      const spread = gauss() * (0.068 + 0.032 * random());
      x = u * w;
      y = (mwSpine(u) + spread) * h;
      if (y < 0 || y > horizon + h * 0.14) continue;
    } else {
      x = random() * w;
      y = random() * (horizon + h * 0.14);
    }
    const edgeFade = Math.max(0.15, Math.min(1, (rim(x) - y + h * 0.08) / (h * 0.22)));
    const tone = pickTone();
    const size = 0.26 + random() ** 5.2 * 1.48;
    ctx.globalAlpha = (0.35 + 0.65 * random()) * edgeFade;
    if (size > 1.32 && y < rim(x) - 10) {
      flare(x, y, size * 5.2, tone.core, tone.halo);
    } else {
      if (size > 0.96) {
        nebula(x, y, size * 3.8, size * 3.8, 0, [
          [0, tone.halo],
          [1, "rgba(255,255,255,0)"]
        ]);
      }
      star(x, y, size, tone.core);
    }
  }
  ctx.globalAlpha = 1;

  // 6. Gossamer-fine romantic constellations (replacing rigid geometric ellipses)
  const constellations = [
    {
      stars: [[0.11, 0.24, 1.85], [0.16, 0.34, 1.45], [0.22, 0.26, 2.0], [0.28, 0.36, 1.5], [0.33, 0.22, 1.75]],
      edges: [[0, 1], [1, 2], [2, 3], [3, 4]]
    },
    {
      stars: [[0.58, 0.17, 1.9], [0.65, 0.26, 2.25], [0.73, 0.19, 1.7], [0.71, 0.35, 1.65], [0.60, 0.39, 1.5], [0.79, 0.28, 1.55]],
      edges: [[0, 1], [1, 2], [1, 3], [3, 4], [2, 5], [3, 5]]
    },
    {
      stars: [[0.38, 0.49, 1.55], [0.43, 0.44, 1.85], [0.48, 0.40, 1.6], [0.45, 0.56, 1.4]],
      edges: [[0, 1], [1, 2], [1, 3]]
    }
  ];
  for (const c of constellations) {
    const pts = c.stars.map(([ux, uy, r]) => [ux * w, uy * horizon, r]);
    ctx.save();
    ctx.lineWidth = 0.65;
    for (const [a, b] of c.edges) {
      const [x1, y1] = pts[a];
      const [x2, y2] = pts[b];
      const g = ctx.createLinearGradient(x1, y1, x2, y2);
      g.addColorStop(0, "rgba(205,232,255,0.06)");
      g.addColorStop(0.25, "rgba(210,236,255,0.24)");
      g.addColorStop(0.75, "rgba(232,212,255,0.22)");
      g.addColorStop(1, "rgba(205,232,255,0.06)");
      ctx.strokeStyle = g;
      ctx.beginPath();
      ctx.moveTo(x1, y1);
      ctx.lineTo(x2, y2);
      ctx.stroke();
    }
    ctx.restore();
    for (let j = 0; j < pts.length; j++) {
      const [px, py, pr] = pts[j];
      const tone = palette[j % 3];
      flare(px, py, pr * 4.8, "#ffffff", tone.halo);
    }
  }

  // 7. Refined luminous dawn horizon arc & atmospheric scattering
  ctx.save();
  ctx.globalCompositeOperation = "screen";
  nebula(sun, rim(sun), 0.36 * w, 0.28 * h, 0, [
    [0, "rgba(255,222,196,0.72)"],
    [0.42, "rgba(245,178,204,0.34)"],
    [1, "rgba(245,178,204,0)"]
  ]);
  ctx.restore();

  ctx.beginPath();
  ctx.moveTo(0, rim(0));
  ctx.quadraticCurveTo(w / 2, 2 * rim(w / 2) - (rim(0) + rim(w)) / 2, w, rim(w));
  for (const [width, color] of [
    [48, "rgba(182,216,255,0.16)"],
    [22, "rgba(255,214,226,0.26)"],
    [10, "rgba(186,238,255,0.58)"],
    [2.6, "rgba(255,251,246,0.96)"]
  ]) {
    ctx.strokeStyle = color;
    ctx.lineWidth = width;
    ctx.stroke();
  }
  ctx.lineTo(w, h);
  ctx.lineTo(0, h);
  ctx.closePath();

  const planet = ctx.createLinearGradient(0, horizon, 0, h);
  if (login) {
    planet.addColorStop(0, "#b6e5ff");
    planet.addColorStop(0.08, "#5889d4");
    planet.addColorStop(0.32, "#243b7d");
    planet.addColorStop(0.68, "#0d1742");
    planet.addColorStop(1, "#050a22");
  } else {
    planet.addColorStop(0, "#c8eaff");
    planet.addColorStop(0.09, "#89b3e8");
    planet.addColorStop(0.38, "#bfd5f5");
    planet.addColorStop(1, "#e7effb");
  }
  ctx.fillStyle = planet;
  ctx.fill();

  // Pearlescent sunrise corona & delicate water/atmosphere shimmer at the horizon apex
  ctx.save();
  ctx.globalCompositeOperation = "screen";
  const sy = rim(sun);
  nebula(sun, sy, 0.19 * w, 0.036 * h, 0, [
    [0, "rgba(255,245,228,0.88)"],
    [0.5, "rgba(255,204,196,0.34)"],
    [1, "rgba(255,204,196,0)"]
  ]);
  nebula(sun, sy, Math.min(130, 0.14 * w), 3.6, 0, [
    [0, "rgba(255,255,255,0.96)"],
    [0.45, "rgba(255,236,204,0.48)"],
    [1, "rgba(255,236,204,0)"]
  ]);
  nebula(sun, sy, 4.5, 28, 0, [
    [0, "rgba(255,255,255,0.90)"],
    [0.5, "rgba(216,238,255,0.34)"],
    [1, "rgba(216,238,255,0)"]
  ]);
  if (login) {
    // Gentle moonlit/dawn shimmer cast across the starry horizon ocean
    nebula(sun, sy + (h - sy) * 0.28, 0.16 * w, (h - sy) * 0.34, 0, [
      [0, "rgba(255,214,196,0.22)"],
      [0.55, "rgba(146,196,255,0.12)"],
      [1, "rgba(146,196,255,0)"]
    ]);
  }
  ctx.restore();
}

function setupTheme() {
  const root = document.documentElement;
  const canvas = $("sky-canvas");
  const button = $("btn-theme");
  const preference = "reader-console-theme";
  const apply = stars => {
    root.dataset.theme = stars ? "stars" : "light";
    button.setAttribute("aria-pressed", String(stars));
    button.title = stars ? "切换为简洁浅色" : "开启星空特效";
  };
  let stars = true;
  try { stars = localStorage.getItem(preference) !== "light"; } catch { /* Private storage is optional. */ }
  apply(stars);
  button.addEventListener("click", () => {
    apply(root.dataset.theme !== "stars");
    try { localStorage.setItem(preference, root.dataset.theme); } catch { /* Keep the session choice. */ }
  });
  let resizeTimer;
  const scene = canvas.parentElement;
  const draw = () => {
    if (!scene.clientWidth) return;
    const login = !$("auth-view").classList.contains("hidden");
    paintSky(canvas, scene.clientWidth, scene.clientHeight, login);
    canvas.dataset.scene = login ? "login" : "dashboard";
  };
  function queueSky() {
    clearTimeout(resizeTimer);
    resizeTimer = setTimeout(draw, 90);
  }
  observeSize(scene, queueSky);
  new MutationObserver(queueSky).observe($("auth-view"), { attributeFilter: ["class"] });
  document.addEventListener("visibilitychange", () => {
    root.classList.toggle("sky-paused", document.hidden);
  });
}

// ==================== Bootstrap ====================
async function bootstrap() {
  bindEvents();
  try {
    const status = await apiFetch("/api/auth/status", { skipAuthRedirect: true });
    state.initialized = !!(status && status.initialized);
    state.authenticated = !!(status && status.authenticated);
    state.expiresAt = (status && status.expiresAt) || null;

    if (state.authenticated) {
      await enterAppShell();
    } else {
      showAuthGate(state.initialized);
    }
  } catch (err) {
    showAuthGate(true, err.message || "无法获取认证状态，请确认后端服务已启动。");
  }
}

bootstrap();
setupTheme();
