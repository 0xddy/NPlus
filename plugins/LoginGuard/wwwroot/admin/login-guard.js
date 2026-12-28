import { ApiError, apiFetch, pluginApi } from "@netpress/editor-sdk";

const BASE_PATH = "/admin/login-guard";

function node(tag, className, text) {
  const el = document.createElement(tag);
  if (className) el.className = className;
  if (text !== undefined && text !== null) el.textContent = String(text);
  return el;
}

function button(label, variant = "", type = "button", size = "") {
  const parts = ["np-btn"];
  if (variant) parts.push(`np-btn--${variant}`);
  if (size) parts.push(`np-btn--${size}`);
  const btn = node("button", parts.join(" "), label);
  btn.type = type;
  btn.dataset.npLabel = label;
  return btn;
}

function setButtonLoading(btn, loading, loadingLabel = "", disabledAfter = false) {
  if (!btn) return;
  const orig = btn.dataset.npLabel ?? btn.textContent ?? "";
  if (loading) {
    if (!btn.classList.contains("is-loading")) {
      const rect = btn.getBoundingClientRect();
      if (rect.width > 0) btn.style.minWidth = `${Math.ceil(rect.width)}px`;
    }
    btn.disabled = true;
    btn.classList.add("is-loading");
    btn.setAttribute("aria-busy", "true");
    const spinner = node("span", "np-spinner");
    spinner.setAttribute("aria-hidden", "true");
    btn.replaceChildren(spinner, document.createTextNode(loadingLabel || orig));
  } else {
    btn.classList.remove("is-loading");
    btn.removeAttribute("aria-busy");
    btn.style.minWidth = "";
    btn.textContent = orig;
    btn.disabled = Boolean(disabledAfter);
  }
}

function badge(text, tone = "") {
  return node("span", tone ? `np-badge np-badge--${tone}` : "np-badge", text);
}

function inlineAlert(text, tone = "info", detail = "", actionEl = null) {
  const box = node("div", `np-inline-alert np-inline-alert--${tone}`);
  const content = node("div", "lg-stack");
  content.style.gap = "4px";
  content.style.flex = "1 1 auto";
  const line = node("div", "lg-row lg-row--between");
  line.append(node("span", "", text));
  if (actionEl) line.append(actionEl);
  content.append(line);
  if (detail) {
    content.append(node("div", "lg-muted", detail));
  }
  box.append(content);
  return box;
}

function emptyState(title, text = "", actionEl = null) {
  const box = node("div", "np-empty np-empty--compact");
  box.append(node("div", "np-empty__title", title));
  if (text) box.append(node("div", "np-empty__text", text));
  if (actionEl) {
    const acts = node("div", "np-empty__actions");
    acts.append(actionEl);
    box.append(acts);
  }
  return box;
}

function npField(labelText, control, { helpText = "", labelAction = null } = {}) {
  const wrap = node("div", "np-field");
  const forId = control.id || control.querySelector?.("input,select,textarea")?.id || "";
  if (labelAction) {
    const head = node("div", "lg-field-head");
    const lbl = node("label", "np-label", labelText);
    if (forId) lbl.htmlFor = forId;
    head.append(lbl, labelAction);
    wrap.append(head);
  } else {
    const lbl = node("label", "np-label", labelText);
    if (forId) lbl.htmlFor = forId;
    wrap.append(lbl);
  }
  wrap.append(control);
  if (helpText) wrap.append(node("p", "np-help", helpText));
  return wrap;
}

function npCheckControl(id, labelText, checked) {
  const lbl = node("label", "np-check");
  const input = checkInput(id, checked);
  const text = node("span", "np-check__text", labelText);
  lbl.append(input, text);
  return { wrap: lbl, input };
}

function npSwitchControl(id, labelText, checked) {
  const lbl = node("label", "np-switch");
  const input = checkInput(id, checked);
  input.className = "np-switch__input";
  lbl.append(input, node("span", "np-switch__track"), node("span", "", labelText));
  return { wrap: lbl, input };
}

function unitNumberInput(id, value, min, max, unit, step = "1") {
  const group = node("div", "np-input-group lg-unit-group");
  const input = node("input", "np-input lg-unit-input");
  input.type = "number";
  if (id) input.id = id;
  input.min = String(min);
  input.max = String(max);
  input.step = String(step);
  input.value = String(value);
  group.append(input, node("span", "np-input-group__addon", unit));
  return { group, input };
}

function contentCard(title, bodyNodes, { headerBadges = [], desc = "", flush = false, actions = [] } = {}) {
  const section = node("section", "np-card");
  if (title || actions.length > 0 || headerBadges.length > 0) {
    const head = node("div", "np-card__head");
    const titleEl = title ? node("h2", "np-card__title", title) : null;
    if (titleEl && actions.length > 0 && headerBadges.length > 0) {
      const badgeWrap = node("span", "lg-head-badges");
      badgeWrap.append(...headerBadges);
      titleEl.append(badgeWrap);
    }
    if (titleEl) head.append(titleEl);
    if (actions.length > 0) {
      const right = node("div", "lg-head-actions");
      right.append(...actions);
      head.append(right);
    } else if (headerBadges.length > 0) {
      const right = node("div", "lg-head-badges");
      right.append(...headerBadges);
      head.append(right);
    }
    if (desc) head.append(node("p", "np-card__desc", desc));
    section.append(head);
  }
  const body = node("div", flush ? "np-card__body np-card__body--flush" : "np-card__body");
  body.append(...bodyNodes);
  section.append(body);
  return section;
}

function settingsCard(title, disabled, rows, headerBadges = []) {
  const section = node("section", "np-card");
  const head = node("div", "np-card__head");
  head.append(node("h2", "np-card__title", title));
  if (headerBadges.length > 0) {
    const wrap = node("div", "lg-head-badges");
    wrap.append(...headerBadges);
    head.append(wrap);
  }
  const body = node("div", "np-card__body");
  const fs = node("fieldset", "np-fieldset np-settings");
  fs.disabled = Boolean(disabled);
  fs.append(...rows);
  body.append(fs);
  section.append(head, body);
  return section;
}

function switchRow(labelText, input, helpText) {
  const row = node("div", "np-settings__row");
  const label = node("label", "np-settings__label", labelText);
  label.htmlFor = input.id;
  const ctrl = node("div", "np-settings__control");
  const wrap = node("label", "np-switch");
  input.className = "np-switch__input";
  wrap.append(input, node("span", "np-switch__track"));
  ctrl.append(wrap);
  if (helpText) ctrl.append(node("p", "np-help", helpText));
  row.append(label, ctrl);
  return row;
}

function controlRow(labelText, control, helpText = "") {
  const row = node("div", "np-settings__row");
  const label = node("label", "np-settings__label", labelText);
  const forId = control.id || control.querySelector?.("input,select,textarea")?.id;
  if (forId) label.htmlFor = forId;
  const ctrl = node("div", "np-settings__control");
  ctrl.append(control);
  if (helpText) ctrl.append(node("p", "np-help", helpText));
  row.append(label, ctrl);
  return row;
}

function checkInput(id, checked) {
  const el = node("input");
  el.type = "checkbox";
  if (id) el.id = id;
  el.checked = Boolean(checked);
  return el;
}

function numberInput(id, value, min, max, step = "1") {
  const el = node("input", "np-input lg-number");
  el.type = "number";
  if (id) el.id = id;
  el.min = String(min);
  el.max = String(max);
  el.step = String(step);
  el.value = String(value);
  return el;
}

function selectControl(id, value, options, extraClass = "") {
  const sel = node("select", extraClass ? `np-select ${extraClass}` : "np-select");
  if (id) sel.id = id;
  for (const [val, label] of options) {
    const opt = node("option", "", label);
    opt.value = val;
    if (String(value) === String(val)) opt.selected = true;
    sel.append(opt);
  }
  return sel;
}

function createSaveBar(saveLabel, canSave) {
  const bar = node("div", "np-savebar");
  const status = node("span", "np-savebar__status");
  const actions = node("div", "np-savebar__actions");
  const saveBtn = button(saveLabel, "primary", "submit");
  saveBtn.disabled = !canSave;
  actions.append(saveBtn);
  bar.append(status, actions);
  return {
    bar,
    saveBtn,
    setDirty() {
      if (!canSave) return;
      status.className = "np-savebar__status";
      status.replaceChildren(node("span", "np-unsaved-dot"), document.createTextNode("有未保存的更改"));
    },
    setSaving() {
      setButtonLoading(saveBtn, true, "保存中…");
      status.replaceChildren();
    },
    setSaved(text) {
      setButtonLoading(saveBtn, false, "", !canSave);
      status.className = "np-savebar__status";
      status.textContent = text || "已保存";
    },
    setError(text) {
      setButtonLoading(saveBtn, false, "", !canSave);
      status.className = "np-savebar__status np-danger-text";
      status.textContent = text || "保存失败";
    },
  };
}

function formatDateTime(iso, locale) {
  if (!iso) return "—";
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? String(iso) : d.toLocaleString(locale || undefined);
}

function formatTimeRange(startIso, endIso, locale) {
  const start = formatDateTime(startIso, locale);
  const end = formatDateTime(endIso, locale);
  return start === end ? start : `${start} ~ ${end}`;
}

function formatDateShort(iso, locale) {
  if (!iso) return "—";
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? String(iso) : d.toLocaleDateString(locale || undefined);
}

function formatDateTimeCompact(iso, locale) {
  if (!iso) return "";
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return String(iso);
  return d.toLocaleString(locale || undefined, {
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
  });
}

function slotShortName(slot) {
  switch (slot) {
    case "global-city": return "国际定位库";
    case "cn-precision": return "中国高精度库";
    case "asn": return "网络属性库（ASN）";
    default: return slot;
  }
}

function slotSummaryLine(s, locale) {
  if (!s.enabled) return "已停用";
  const parts = [];
  if (s.loaded) {
    if (s.databaseType) parts.push(s.databaseType);
    if (s.fileSizeBytes) parts.push(formatBytes(s.fileSizeBytes));
  } else {
    parts.push("尚未加载");
  }

  if (s.mode === "remote") {
    parts.push(s.autoUpdate ? `每 ${s.updateIntervalDays || 7} 天自动更新` : "远程手动更新");
  } else if (s.mode === "managed") {
    parts.push("手动上传");
  } else {
    parts.push("本地文件");
  }

  if (s.lastSyncAt && s.lastSyncStatus !== "failed") {
    parts.push(`更新于 ${formatDateTimeCompact(s.lastSyncAt, locale)}`);
  }
  return parts.join(" · ");
}

function formatBytes(bytes) {
  if (!bytes && bytes !== 0) return "—";
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
}

function presetLabel(preset) {
  switch (preset) {
    case "relaxed": return "宽松";
    case "strict": return "严格";
    case "custom": return "自定义";
    default: return "均衡（默认）";
  }
}

function riskBadge(level, score, isWhitelisted) {
  if (isWhitelisted) return badge("白名单", "info");
  switch (level) {
    case "high":
      return badge(`高风险 ${score}`, "danger");
    case "medium":
      return badge(`中风险 ${score}`, "warning");
    case "watch":
      return badge(`观察 ${score}`, "info");
    default:
      return badge(`正常 ${score}`);
  }
}

function networkBadge(netType) {
  switch (netType) {
    case "hosting":
      return badge("机房/代理", "warning");
    case "mobile":
      return badge("移动网", "info");
    case "residential":
      return badge("家宽", "success");
    default:
      return badge("未知网络");
  }
}

function syncStatusBadge(status) {
  switch (status) {
    case "ok":
      return badge("已更新", "success");
    case "unchanged":
      return badge("已是最新", "info");
    case "failed":
      return badge("同步失败", "danger");
    default:
      return null;
  }
}

function actionLabel(action) {
  switch (action) {
    case "lock": return "手动锁定";
    case "unlock": return "手动解锁";
    case "dismiss": return "标记正常";
    case "whitelist_add": return "加入白名单";
    case "whitelist_remove": return "移出白名单";
    default: return action || "—";
  }
}

function slotShortTitle(slot) {
  switch (slot) {
    case "global-city": return "国际库";
    case "cn-precision": return "中国库";
    case "asn": return "ASN 库";
    default: return slot;
  }
}

function slotTitle(slot) {
  switch (slot) {
    case "global-city": return "国际定位库（Global City）";
    case "cn-precision": return "中国高精度库（GeoCN / 纯真）";
    case "asn": return "网络属性库（ASN）";
    default: return slot;
  }
}

function slotFormatOptions(slot) {
  if (slot === "global-city") {
    return [["geoip2-city", "MaxMind GeoLite2-City"]];
  }
  if (slot === "cn-precision") {
    return [
      ["geocn", "GeoCN (division_code / 明文)"],
      ["flat-cn", "纯真 CZDB 转扁平 MMDB (flat-cn)"],
      ["geoip2-city", "标准 GeoIP2 City 格式"],
    ];
  }
  return [["geoip2-asn", "MaxMind GeoLite2-ASN"]];
}

function isBenignUnloadedHint(msg) {
  return Boolean(msg && msg.startsWith("尚未"));
}

const activeDialogs = new Set();

function afterDialogPaint(fn) {
  if (
    typeof requestAnimationFrame === "function" &&
    (typeof document === "undefined" || document.visibilityState !== "hidden")
  ) {
    requestAnimationFrame(() => setTimeout(fn, 0));
  } else {
    setTimeout(fn, 0);
  }
}

function closeAllDialogs() {
  for (const dismiss of [...activeDialogs]) {
    dismiss();
  }
}

function combineSignals(primary, secondary) {
  if (!secondary) return primary;
  if (!primary) return secondary;
  if (typeof AbortSignal !== "undefined" && typeof AbortSignal.any === "function") {
    return AbortSignal.any([primary, secondary]);
  }
  const merged = new AbortController();
  if (primary.aborted || secondary.aborted) {
    merged.abort();
    return merged.signal;
  }
  const onAbort = () => {
    primary.removeEventListener("abort", onAbort);
    secondary.removeEventListener("abort", onAbort);
    merged.abort();
  };
  primary.addEventListener("abort", onAbort, { once: true });
  secondary.addEventListener("abort", onAbort, { once: true });
  return merged.signal;
}

function openActionDialog(mountRoot, { title, description, fields = [], confirmLabel, confirmVariant = "primary", onConfirm }) {
  const previous = typeof document !== "undefined" ? document.activeElement : null;
  const dialog = node("dialog", "np-dialog np-dialog--sm");
  let busy = false;
  let closed = false;
  let cleanupScheduled = false;
  let backdropPressed = false;

  const restoreFocus = () => {
    if (previous?.isConnected && !(typeof document !== "undefined" && document.querySelector?.("dialog[open]"))) {
      try {
        previous.focus?.({ preventScroll: true });
      } catch {
        previous.focus?.();
      }
    }
  };

  const schedulePostClose = () => {
    if (cleanupScheduled) return;
    cleanupScheduled = true;
    afterDialogPaint(() => {
      dialog.remove();
      restoreFocus();
    });
  };

  const close = ({ force = false } = {}) => {
    if (closed || (!force && busy)) return;
    closed = true;
    activeDialogs.delete(dismissHandler);
    if (dialog.open) dialog.close();
    schedulePostClose();
  };

  const dismissHandler = () => close({ force: true });
  activeDialogs.add(dismissHandler);

  dialog.addEventListener("pointerdown", (e) => {
    backdropPressed = e.target === dialog;
  });
  dialog.addEventListener("click", (e) => {
    if (backdropPressed && e.target === dialog) close();
    backdropPressed = false;
  });
  dialog.addEventListener("cancel", (e) => {
    if (busy) e.preventDefault();
  });

  const head = node("div", "np-dialog__head");
  const titles = node("div", "np-dialog__titles");
  titles.append(node("h2", "np-dialog__title", title));
  const closeBtn = node("button", "np-icon-btn", "×");
  closeBtn.type = "button";
  closeBtn.setAttribute("aria-label", "关闭");
  closeBtn.addEventListener("click", () => close());
  head.append(titles, closeBtn);

  const body = node("div", "np-dialog__body");
  if (description) body.append(node("p", "lg-dialog-desc", description));
  for (const f of fields) body.append(f);

  const errHost = node("div");
  body.append(errHost);

  const foot = node("div", "np-dialog__foot");
  const cancelBtn = button("取消", "ghost");
  const okBtn = button(confirmLabel, confirmVariant);

  cancelBtn.addEventListener("click", () => close());
  okBtn.addEventListener("click", async () => {
    if (busy || closed) return;
    busy = true;
    errHost.replaceChildren();
    setButtonLoading(okBtn, true, "处理中…");
    cancelBtn.disabled = true;
    closeBtn.disabled = true;
    try {
      await onConfirm();
      if (closed) return;
      busy = false;
      close();
    } catch (err) {
      if (closed) return;
      busy = false;
      errHost.replaceChildren(inlineAlert(err?.message || "操作失败", "danger"));
    } finally {
      busy = false;
      if (!closed) {
        setButtonLoading(okBtn, false);
        cancelBtn.disabled = false;
        closeBtn.disabled = false;
      }
    }
  });

  dialog.addEventListener(
    "close",
    () => {
      if (!closed) {
        closed = true;
        activeDialogs.delete(dismissHandler);
      }
      schedulePostClose();
    },
    { once: true }
  );

  foot.append(cancelBtn, okBtn);
  dialog.append(head, body, foot);
  ((typeof document !== "undefined" && document.body) || mountRoot).append(dialog);
  dialog.showModal();
}

function tabFromLocation() {
  const pathname = window.location.pathname.replace(/\/+$/, "");
  if (pathname === `${BASE_PATH}/risks` || pathname === `${BASE_PATH}/users`) return "risks";
  if (pathname === `${BASE_PATH}/mmdb`) return "mmdb";
  if (pathname === `${BASE_PATH}/settings`) return "settings";
  if (pathname === `${BASE_PATH}/reviews`) return "reviews";
  return "overview";
}

function userIdFromLocation() {
  const pathname = window.location.pathname.replace(/\/+$/, "");
  if (pathname !== `${BASE_PATH}/users`) return null;
  const raw = new URLSearchParams(window.location.search).get("userId");
  const parsed = Number(raw);
  return Number.isInteger(parsed) && parsed > 0 ? parsed : null;
}

export default function mount(el, ctx) {
  const controller = new AbortController();
  const { signal } = controller;
  const apiBase = pluginApi(ctx, ctx.page);
  const locale = ctx.locale || undefined;
  const caps = new Set(ctx.user?.capabilities || []);
  const canManage = caps.has("login-guard:manage");

  async function request(path, method = "GET", body = undefined, customSignal = undefined) {
    if (!apiBase) throw new ApiError("登录监测接口暂不可用。", 0);
    if (method !== "GET" && (!ctx.csrf?.header || !ctx.csrf.token)) {
      throw new ApiError("安全令牌缺失，请刷新页面后重试。", 0);
    }
    const opts = { method, signal: combineSignals(signal, customSignal) };
    if (body !== undefined) opts.body = body;
    return apiFetch(ctx, `${apiBase}${path}`, opts);
  }

  async function uploadFile(path, file, extraFields = {}, customSignal = undefined) {
    if (!apiBase) throw new Error("登录监测接口暂不可用。");
    if (!ctx.csrf?.header || !ctx.csrf.token) {
      throw new Error("安全令牌缺失，请刷新页面后重试。");
    }
    const form = new FormData();
    form.append("file", file, file.name);
    for (const [k, v] of Object.entries(extraFields)) {
      if (v !== undefined && v !== null) form.append(k, String(v));
    }
    const res = await fetch(`${apiBase}${path}`, {
      method: "POST",
      credentials: "same-origin",
      headers: { [ctx.csrf.header]: ctx.csrf.token },
      body: form,
      signal: combineSignals(signal, customSignal),
    });
    const text = await res.text();
    let payload = null;
    try {
      payload = text ? JSON.parse(text) : null;
    } catch {
      payload = null;
    }
    if (!res.ok) {
      throw new Error(payload?.detail || payload?.title || `上传失败（HTTP ${res.status}）`);
    }
    return payload;
  }

  const root = node("div", "np-admin-page lg-admin");
  const noticeHost = node("div", "lg-stack");

  const tabs = node("nav", "np-tabs np-tabs--line");
  tabs.setAttribute("role", "tablist");
  tabs.setAttribute("aria-label", "登录监测分区");

  const tabSpecs = [
    ["overview", "", "概览"],
    ["risks", "/risks", "风险用户"],
    ["mmdb", "/mmdb", "IP 数据库与诊断"],
    ...(canManage ? [["settings", "/settings", "策略与通知"]] : []),
    ["reviews", "/reviews", "处置记录"],
  ];

  const resolveAllowedTab = (rawTab) => (!canManage && rawTab === "settings" ? "overview" : rawTab);

  const tabDefs = [];
  const panels = {};
  const panelHost = node("div", "lg-panels");
  let risksCountEl = null;

  for (const [key, suffix, label] of tabSpecs) {
    const link = node("a", "np-tabs__item");
    link.href = BASE_PATH + suffix;
    link.dataset.enhanceNav = "false";
    link.setAttribute("role", "tab");
    link.append(document.createTextNode(label));
    if (key === "risks") {
      risksCountEl = node("span", "np-tabs__count");
      risksCountEl.hidden = true;
      link.append(risksCountEl);
    }
    link.addEventListener("click", (e) => {
      if (e.defaultPrevented || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || e.button !== 0) return;
      e.preventDefault();
      navigate(key, null, true);
    }, { signal });
    tabs.append(link);

    const panel = node("div", "lg-panel");
    panel.hidden = true;
    panels[key] = panel;
    panelHost.append(panel);
    tabDefs.push({ key, suffix, el: link });
  }

  root.append(tabs, noticeHost, panelHost);
  el.replaceChildren(root);

  const state = {
    activeTab: resolveAllowedTab(tabFromLocation()),
    selectedUserId: userIdFromLocation(),
    overview: null,
    topRisks: null,
    queue: null,
    queueFilter: { level: "", whitelisted: "false", search: "", sort: "score", page: 1, pageSize: 20 },
    userDetail: null,
    userEvents: null,
    eventFilter: { type: "", hideHosting: false, jumpOnly: false, page: 1 },
    mmdb: null,
    lookupResult: null,
    settings: null,
    reviews: null,
    reviewsPage: 1,
    reviewsPageSize: 20,
  };

  function showNotice(text, tone = "info", detail = "") {
    noticeHost.replaceChildren(inlineAlert(text, tone, detail));
  }

  function updateRisksTabCount(overview) {
    if (!risksCountEl || !overview) return;
    const pending = (overview.highCount || 0) + (overview.mediumCount || 0) + (overview.watchCount || 0);
    if (pending > 0) {
      risksCountEl.textContent = String(pending);
      risksCountEl.hidden = false;
    } else {
      risksCountEl.hidden = true;
    }
  }

  function syncTabs() {
    for (const { key, el: tabEl } of tabDefs) {
      const selected = key === state.activeTab;
      tabEl.classList.toggle("is-current", selected);
      tabEl.setAttribute("aria-selected", selected ? "true" : "false");
      if (selected) tabEl.setAttribute("aria-current", "page");
      else tabEl.removeAttribute("aria-current");
      panels[key].hidden = !selected;
    }
  }

  function navigate(tabKey, userId = null, pushHistory = true) {
    const resolvedTab = resolveAllowedTab(tabKey);
    state.activeTab = resolvedTab;
    if (resolvedTab === "risks") {
      state.selectedUserId = userId && userId > 0 ? userId : null;
      if (state.selectedUserId) {
        state.eventFilter.page = 1;
      }
    } else {
      state.selectedUserId = null;
    }
    noticeHost.replaceChildren();
    if (pushHistory) {
      const def = tabDefs.find((d) => d.key === resolvedTab);
      const url = resolvedTab === "risks" && state.selectedUserId
        ? `${BASE_PATH}/users?userId=${state.selectedUserId}`
        : `${BASE_PATH}${def ? def.suffix : ""}`;
      window.history.pushState({ lgTab: resolvedTab, userId: state.selectedUserId }, "", url);
    }
    syncTabs();
    loadActiveTab();
  }

  function openRisksWithFilter(patch) {
    state.queueFilter = {
      ...state.queueFilter,
      search: "",
      page: 1,
      ...patch,
    };
    navigate("risks", null, true);
  }

  window.addEventListener("np:app-popstate", () => {
    if (signal.aborted || !root.isConnected) return;
    state.activeTab = resolveAllowedTab(tabFromLocation());
    state.selectedUserId = userIdFromLocation();
    syncTabs();
    loadActiveTab();
  }, { signal });

  function showLoading(panel) {
    panel.replaceChildren(inlineAlert("加载中…", "info"));
  }

  function loadActiveTab() {
    if (state.activeTab === "overview") return loadOverview();
    if (state.activeTab === "risks") {
      return state.selectedUserId ? loadUserDetail() : loadRisksList();
    }
    if (state.activeTab === "mmdb") return loadMmdb();
    if (state.activeTab === "settings") return loadSettings();
    return loadReviews();
  }

  // ========== 1. 概览（纯指标、运行状态与重点关注预览，不含分页列表） ==========
  async function loadOverview() {
    if (!state.overview) showLoading(panels.overview);
    try {
      const [overview, topRisks] = await Promise.all([
        request("/overview"),
        request("/risks?whitelisted=false&sort=score&page=1&pageSize=5"),
      ]);
      state.overview = overview;
      state.topRisks = topRisks;
      updateRisksTabCount(overview);
      renderOverview();
    } catch (err) {
      if (!signal.aborted) showNotice("加载登录监测概览失败。", "danger", err?.message || "");
    }
  }

  function renderOverview() {
    const o = state.overview;
    const top = state.topRisks;
    if (!o || !top) return;

    const nodes = [];

    if (o.proxyHealth && !o.proxyHealth.healthy && o.proxyHealth.warning) {
      nodes.push(inlineAlert(o.proxyHealth.warning, "danger"));
    }

    const anyMmdbLoaded = (o.mmdbSlots || []).some((s) => s.loaded);
    if (!anyMmdbLoaded) {
      const gotoMmdb = button("前往拉取 / 配置数据库", "", "button", "sm");
      gotoMmdb.addEventListener("click", () => navigate("mmdb", null, true));
      nodes.push(inlineAlert(
        "当前尚未加载任何 IP 归属地数据库，请前往「IP 数据库与诊断」一键拉取远程库或上传 .mmdb 文件。",
        "warning",
        "",
        gotoMmdb,
      ));
    }

    // 4 张可点击 KPI 卡片：点击直达「风险用户」对应筛选视图
    const kpis = node("div", "np-kpi-grid");
    const kpiData = [
      ["高风险待审", String(o.highCount), "风险分 ≥ 85（不含白名单）", { level: "high", whitelisted: "false", sort: "score" }],
      ["中风险", String(o.mediumCount), "风险分 65 ~ 84", { level: "medium", whitelisted: "false", sort: "score" }],
      ["观察中", String(o.watchCount), "风险分 40 ~ 64", { level: "watch", whitelisted: "false", sort: "score" }],
      ["近 24 小时采集", String(o.eventsLast24h), `白名单 ${o.whitelistedCount} · 队列淘汰 ${o.queueDropped}`, { level: "all", whitelisted: "all", sort: "active" }],
    ];
    for (const [label, val, sub, filterPatch] of kpiData) {
      const box = node("button", "np-kpi lg-kpi-btn");
      box.type = "button";
      box.append(
        node("span", "np-kpi__label", label),
        node("span", "np-kpi__value lg-num", val),
        node("span", "np-kpi__sub", sub),
      );
      box.addEventListener("click", () => openRisksWithFilter(filterPatch));
      kpis.append(box);
    }
    nodes.push(kpis);

    // 重点待核查预览（仅 Top 5，无筛选分页干扰）
    const openAllRisksBtn = button("查看全部风险用户", "", "button", "sm");
    openAllRisksBtn.addEventListener("click", () => openRisksWithFilter({ level: "", whitelisted: "false", sort: "score" }));

    const topNodes = [];
    if (top.items.length === 0) {
      const viewAllUsersBtn = button("查看全部已记录用户", "", "button", "sm");
      viewAllUsersBtn.addEventListener("click", () => openRisksWithFilter({ level: "all", whitelisted: "all", sort: "active" }));
      topNodes.push(emptyState(
        "当前暂无待核查的风险账号。",
        "所有已监测账号均处于正常评分范围，本插件不会自动封禁或拦截任何用户。",
        viewAllUsersBtn,
      ));
    } else {
      const wrap = node("div", "np-table-wrap");
      const table = node("table", "np-table");
      const thead = node("thead");
      const htr = node("tr");
      for (const h of ["用户", "风险评分", "核心命中摘要", "最近活跃", "操作"]) {
        htr.append(node("th", "", h));
      }
      thead.append(htr);

      const tbody = node("tbody");
      for (const item of top.items) {
        const tr = node("tr");
        const userTd = node("td");
        const userLink = node("a", "np-cell-title", `${item.displayName} (@${item.userName})`);
        userLink.href = `${BASE_PATH}/users?userId=${item.userId}`;
        userLink.dataset.enhanceNav = "false";
        userLink.addEventListener("click", (e) => {
          e.preventDefault();
          navigate("risks", item.userId, true);
        });
        userTd.append(userLink, node("div", "lg-muted lg-mono", `ID ${item.userId}`));

        const scoreTd = node("td", "lg-num");
        scoreTd.append(riskBadge(item.riskLevel, item.riskScore, item.isWhitelisted));

        const reasonTd = node("td", "lg-table-cell-wrap", item.summaryReason || "—");

        const lastTd = node("td");
        lastTd.append(
          node("div", "", item.lastRegion || "—"),
          node("div", "lg-muted lg-mono", `${item.lastIp || "—"} · ${formatDateTime(item.lastActiveAt, locale)}`),
        );

        const actTd = node("td");
        const viewBtn = button("核查证据", "primary", "button", "sm");
        viewBtn.addEventListener("click", () => navigate("risks", item.userId, true));
        actTd.append(viewBtn);

        tr.append(userTd, scoreTd, reasonTd, lastTd, actTd);
        tbody.append(tr);
      }
      table.append(thead, tbody);
      wrap.append(table);
      topNodes.push(wrap);
    }

    nodes.push(contentCard("待核查重点账号", topNodes, {
      desc: top.total > 5 ? `按风险分展示前 5 条（共 ${top.total} 条待审），完整筛选与分页请前往「风险用户」。` : "按风险分展示最需优先关注的账号。",
      actions: [openAllRisksBtn],
    }));

    // 运行状态总览
    const statusDl = node("dl", "np-dl lg-overview-dl");
    const addStatusRow = (label, contentNode) => {
      statusDl.append(node("dt", "", label));
      const dd = node("dd");
      if (typeof contentNode === "string") dd.textContent = contentNode;
      else dd.append(contentNode);
      statusDl.append(dd);
    };

    const monitorWrap = node("div", "lg-row");
    monitorWrap.append(
      o.enabled ? badge("监测运行中", "success") : badge("已暂停监测", "warning"),
      node("span", "lg-muted", `策略预设：${presetLabel(o.preset)}`),
    );
    if (canManage) {
      const goSettingsLink = button("调整策略", "link", "button", "xs");
      goSettingsLink.addEventListener("click", () => navigate("settings", null, true));
      monitorWrap.append(goSettingsLink);
    }
    addStatusRow("监测与策略", monitorWrap);

    const dbWrap = node("div", "lg-row");
    for (const slot of o.mmdbSlots || []) {
      const tone = !slot.enabled ? "" : slot.loaded ? "success" : "warning";
      const stateText = !slot.enabled ? "已停用" : slot.loaded ? "已加载" : "未就绪";
      dbWrap.append(badge(`${slotShortTitle(slot.slot)} · ${stateText}`, tone));
    }
    const goMmdbLink = button("管理数据库", "link", "button", "xs");
    goMmdbLink.addEventListener("click", () => navigate("mmdb", null, true));
    dbWrap.append(goMmdbLink);
    addStatusRow("IP 归属地库", dbWrap);

    const proxyWrap = node("div", "lg-row");
    if (o.proxyHealth && !o.proxyHealth.healthy) {
      proxyWrap.append(badge("配置异常", "danger"), node("span", "lg-muted", o.proxyHealth.warning || "请检查反代真实 IP 配置"));
    } else {
      const sampleCount = o.proxyHealth?.sampleCount || 0;
      const ratio = Math.round((o.proxyHealth?.privateIpRatio || 0) * 100);
      proxyWrap.append(
        badge("正常", "success"),
        node("span", "lg-muted lg-num", sampleCount > 0 ? `近期采样 ${sampleCount} 条，私网占比 ${ratio}%` : "等待足够采样后持续检测"),
      );
    }
    addStatusRow("反代真实 IP", proxyWrap);

    addStatusRow(
      "异步采样通道",
      node("span", "lg-mono", `累计入队 ${o.queueEnqueued} · 待落库 ${o.queuePending} · 队列淘汰 ${o.queueDropped}`),
    );

    const refreshOverviewBtn = button("刷新", "ghost", "button", "sm");
    refreshOverviewBtn.addEventListener("click", () => loadOverview());
    nodes.push(contentCard("运行状态", [statusDl], { actions: [refreshOverviewBtn] }));

    panels.overview.replaceChildren(...nodes);
  }

  // ========== 2. 风险用户（独立列表 + 完整分页 + 点击下钻用户证据链） ==========
  let risksListSeq = 0;
  let risksListAbort = null;
  let userDetailSeq = 0;
  let userDetailAbort = null;

  async function loadRisksList() {
    if (userDetailAbort) {
      userDetailAbort.abort();
      userDetailAbort = null;
    }
    if (risksListAbort) {
      risksListAbort.abort();
      risksListAbort = null;
    }

    const seq = ++risksListSeq;
    const reqAbort = new AbortController();
    risksListAbort = reqAbort;
    const onParentAbort = () => reqAbort.abort();
    signal.addEventListener("abort", onParentAbort, { once: true });

    if (!state.queue) showLoading(panels.risks);
    try {
      const params = new URLSearchParams();
      if (state.queueFilter.level) params.set("level", state.queueFilter.level);
      if (state.queueFilter.whitelisted) params.set("whitelisted", state.queueFilter.whitelisted);
      if (state.queueFilter.search) params.set("search", state.queueFilter.search);
      if (state.queueFilter.sort) params.set("sort", state.queueFilter.sort);
      params.set("page", String(state.queueFilter.page));
      params.set("pageSize", String(state.queueFilter.pageSize));

      const queue = await request(`/risks?${params.toString()}`, "GET", undefined, reqAbort.signal);
      if (seq !== risksListSeq || state.activeTab !== "risks" || state.selectedUserId || reqAbort.signal.aborted) {
        return;
      }

      if (queue.total > 0 && queue.items.length === 0 && queue.totalPages > 0 && state.queueFilter.page > queue.totalPages) {
        state.queueFilter.page = queue.totalPages;
        return loadRisksList();
      }

      state.queue = queue;
      renderRisksList();
    } catch (err) {
      if (seq === risksListSeq && !reqAbort.signal.aborted && !signal.aborted) {
        showNotice("加载风险用户列表失败。", "danger", err?.message || "");
      }
    } finally {
      signal.removeEventListener("abort", onParentAbort);
      if (risksListAbort === reqAbort) risksListAbort = null;
    }
  }

  function renderRisksList() {
    const q = state.queue;
    if (!q) return;

    const filterForm = node("form", "np-toolbar lg-toolbar");
    const levelSel = selectControl("lg-q-level", state.queueFilter.level, [
      ["", "风险分 ≥ 40（默认待审）"],
      ["high", "仅高风险 (≥ 85)"],
      ["medium-plus", "中风险及以上 (≥ 65)"],
      ["medium", "仅中风险 (65 ~ 84)"],
      ["watch", "仅观察 (40 ~ 64)"],
      ["all", "全部已记录用户"],
    ], "np-select--auto np-select--sm");
    const wlSel = selectControl("lg-q-wl", state.queueFilter.whitelisted, [
      ["false", "不含白名单"],
      ["true", "仅看白名单"],
      ["all", "全部"],
    ], "np-select--auto np-select--sm");
    const sortSel = selectControl("lg-q-sort", state.queueFilter.sort, [
      ["score", "按风险分倒序"],
      ["active", "按最近活跃倒序"],
      ["devices", "按近 7 天设备数倒序"],
    ], "np-select--auto np-select--sm");
    const searchInput = node("input", "np-input np-input--sm lg-toolbar__search");
    searchInput.type = "search";
    searchInput.placeholder = "用户名 / 邮箱 / IP / 用户 ID / 归属地…";
    searchInput.value = state.queueFilter.search;
    const searchBtn = button("搜索", "primary", "submit", "sm");
    const refreshBtn = button("刷新", "ghost", "button", "sm");
    refreshBtn.addEventListener("click", () => loadRisksList());

    const applyFilter = () => {
      state.queueFilter = {
        ...state.queueFilter,
        level: levelSel.value,
        whitelisted: wlSel.value,
        sort: sortSel.value,
        search: searchInput.value.trim(),
        page: 1,
      };
      loadRisksList();
    };
    levelSel.addEventListener("change", applyFilter);
    wlSel.addEventListener("change", applyFilter);
    sortSel.addEventListener("change", applyFilter);
    filterForm.addEventListener("submit", (e) => {
      e.preventDefault();
      applyFilter();
    });
    filterForm.append(levelSel, wlSel, sortSel, searchInput, searchBtn, refreshBtn);

    const tableNodes = [filterForm];

    if (q.items.length === 0) {
      let emptyAction = null;
      const rawSearch = state.queueFilter.search;
      const isDefaultPending = state.queueFilter.level === "" && state.queueFilter.whitelisted === "false" && !rawSearch;
      if (/^\d+$/.test(rawSearch) && Number(rawSearch) > 0) {
        const directUid = Number(rawSearch);
        emptyAction = button(`直接查看用户 #${directUid} 的登录轨迹`, "primary", "button", "sm");
        emptyAction.addEventListener("click", () => navigate("risks", directUid, true));
      } else if (isDefaultPending) {
        emptyAction = button("查看全部已记录用户", "", "button", "sm");
        emptyAction.addEventListener("click", () => {
          state.queueFilter.level = "all";
          state.queueFilter.whitelisted = "all";
          state.queueFilter.page = 1;
          loadRisksList();
        });
      }
      tableNodes.push(emptyState(
        isDefaultPending ? "暂无待核查的风险账号" : "当前筛选条件下暂无匹配账号",
        "",
        emptyAction,
      ));
    } else {
      const wrap = node("div", "np-table-wrap");
      const table = node("table", "np-table");
      const thead = node("thead");
      const htr = node("tr");
      for (const h of ["用户", "账号状态", "风险评分", "核心命中摘要", "近 7 天活跃", "最近活跃", "操作"]) {
        htr.append(node("th", "", h));
      }
      thead.append(htr);

      const tbody = node("tbody");
      for (const item of q.items) {
        const tr = node("tr");

        const userTd = node("td");
        const userLink = node("a", "np-cell-title", `${item.displayName} (@${item.userName})`);
        userLink.href = `${BASE_PATH}/users?userId=${item.userId}`;
        userLink.dataset.enhanceNav = "false";
        userLink.addEventListener("click", (e) => {
          e.preventDefault();
          navigate("risks", item.userId, true);
        });
        userTd.append(userLink, node("div", "lg-muted lg-mono", `ID ${item.userId}`));

        const statusTd = node("td");
        statusTd.append(item.isLockedOut ? badge("已锁定", "danger") : badge("正常", "success"));

        const scoreTd = node("td", "lg-num");
        scoreTd.append(riskBadge(item.riskLevel, item.riskScore, item.isWhitelisted));

        const reasonTd = node("td", "lg-table-cell-wrap");
        reasonTd.append(node("div", "", item.summaryReason || "—"));
        if (item.homeRegion) {
          reasonTd.append(node("div", "lg-muted", `历史常驻：${item.homeRegion}`));
        }

        const activeTd = node("td", "lg-num");
        activeTd.append(node("div", "", `${item.recentProvinces} 省 / ${item.recentDevices} 设备`));
        if (item.recentConcurrentHits > 0) {
          activeTd.append(node("div", "lg-muted", `并发命中 ${item.recentConcurrentHits} 次`));
        }

        const lastTd = node("td");
        lastTd.append(
          node("div", "", item.lastRegion || "—"),
          node("div", "lg-muted lg-mono", `${item.lastIp || "—"} · ${formatDateTime(item.lastActiveAt, locale)}`),
        );

        const actTd = node("td");
        const actRow = node("div", "lg-row");
        const viewBtn = button("核查证据", "primary", "button", "sm");
        viewBtn.addEventListener("click", () => navigate("risks", item.userId, true));
        actRow.append(viewBtn);

        if (canManage && !item.isWhitelisted && item.riskScore > 0) {
          const dismissBtn = button("忽略", "", "button", "sm");
          dismissBtn.addEventListener("click", () => openDismissDialog(item.userId, item.userName, () => loadRisksList()));
          actRow.append(dismissBtn);
        }

        actTd.append(actRow);
        tr.append(userTd, statusTd, scoreTd, reasonTd, activeTd, lastTd, actTd);
        tbody.append(tr);
      }

      table.append(thead, tbody);
      wrap.append(table);
      tableNodes.push(wrap);

      tableNodes.push(buildPager(
        q.page,
        Math.max(1, q.totalPages),
        q.total,
        (nextPage) => {
          state.queueFilter.page = nextPage;
          loadRisksList();
        },
        {
          pageSize: state.queueFilter.pageSize,
          onPageSizeChange: (nextSize) => {
            state.queueFilter.pageSize = nextSize;
            state.queueFilter.page = 1;
            loadRisksList();
          },
        },
      ));
    }

    panels.risks.replaceChildren(contentCard("风险用户列表", tableNodes, {
      desc: "仅用于管理员人工核查与溯源，本插件不会自动封禁或拦截任何用户。",
    }));
  }

  // ========== 2b. 用户证据链详情（位于「风险用户」分区下钻视图） ==========
  async function loadUserDetail() {
    if (risksListAbort) {
      risksListAbort.abort();
      risksListAbort = null;
    }
    if (userDetailAbort) {
      userDetailAbort.abort();
      userDetailAbort = null;
    }

    const targetUserId = state.selectedUserId;
    if (!targetUserId) {
      return loadRisksList();
    }

    const seq = ++userDetailSeq;
    const reqAbort = new AbortController();
    userDetailAbort = reqAbort;
    const onParentAbort = () => reqAbort.abort();
    signal.addEventListener("abort", onParentAbort, { once: true });

    showLoading(panels.risks);
    try {
      const evParams = new URLSearchParams();
      if (state.eventFilter.type) evParams.set("type", state.eventFilter.type);
      if (state.eventFilter.hideHosting) evParams.set("hideHosting", "true");
      if (state.eventFilter.jumpOnly) evParams.set("jumpOnly", "true");
      evParams.set("page", String(state.eventFilter.page));
      evParams.set("pageSize", "30");

      const [detail, events] = await Promise.all([
        request(`/users/${targetUserId}`, "GET", undefined, reqAbort.signal),
        request(`/users/${targetUserId}/events?${evParams.toString()}`, "GET", undefined, reqAbort.signal),
      ]);
      if (seq !== userDetailSeq || state.activeTab !== "risks" || state.selectedUserId !== targetUserId || reqAbort.signal.aborted) {
        return;
      }

      if (events.total > 0 && events.items.length === 0 && events.totalPages > 0 && state.eventFilter.page > events.totalPages) {
        state.eventFilter.page = events.totalPages;
        return loadUserDetail();
      }

      state.userDetail = detail;
      state.userEvents = events;
      renderUserDetail();
    } catch (err) {
      if (seq === userDetailSeq && !reqAbort.signal.aborted && !signal.aborted) {
        showNotice("加载用户证据链失败。", "danger", err?.message || "");
      }
    } finally {
      signal.removeEventListener("abort", onParentAbort);
      if (userDetailAbort === reqAbort) userDetailAbort = null;
    }
  }

  function renderUserDetail() {
    const d = state.userDetail;
    const ev = state.userEvents;
    if (!d || !ev) return;

    const nodes = [];

    const backBar = node("div", "lg-back-bar");
    const backBtn = button("← 返回风险用户列表", "ghost", "button", "sm");
    backBtn.addEventListener("click", () => navigate("risks", null, true));
    backBar.append(backBtn);
    nodes.push(backBar);

    const actionBtns = [];
    if (canManage) {
      const recalcBtn = button("立即重算", "", "button", "sm");
      recalcBtn.addEventListener("click", async () => {
        setButtonLoading(recalcBtn, true, "重算中…");
        try {
          const res = await request(`/users/${d.userId}/recalculate`, "POST", {});
          showNotice(res.message || "已完成重算。", "success");
          await loadUserDetail();
        } catch (err) {
          showNotice("重算失败。", "danger", err?.message || "");
        } finally {
          setButtonLoading(recalcBtn, false);
        }
      });
      actionBtns.push(recalcBtn);

      const dismissBtn = button("标记正常", "", "button", "sm");
      dismissBtn.addEventListener("click", () => openDismissDialog(d.userId, d.userName, () => loadUserDetail()));
      actionBtns.push(dismissBtn);

      const wlBtn = button(d.isWhitelisted ? "移出白名单" : "加入白名单", "", "button", "sm");
      wlBtn.addEventListener("click", () => openWhitelistDialog(d.userId, d.userName, !d.isWhitelisted, () => loadUserDetail()));
      actionBtns.push(wlBtn);

      if (d.isLockedOut) {
        const unlockBtn = button("手动解锁", "primary", "button", "sm");
        unlockBtn.disabled = !d.canUnlockTarget;
        if (!d.canUnlockTarget && d.lockDisabledReason) unlockBtn.title = d.lockDisabledReason;
        unlockBtn.addEventListener("click", () => openUnlockDialog(d.userId, d.userName, () => loadUserDetail()));
        actionBtns.push(unlockBtn);
      } else {
        const lockBtn = button("手动锁定", "danger", "button", "sm");
        lockBtn.disabled = !d.canLockTarget;
        if (d.lockDisabledReason) lockBtn.title = d.lockDisabledReason;
        lockBtn.addEventListener("click", () => openLockDialog(d.userId, d.userName, () => loadUserDetail()));
        actionBtns.push(lockBtn);
      }
    }

    const headBadges = [
      riskBadge(d.riskLevel, d.riskScore, d.isWhitelisted),
      d.isLockedOut ? badge("已锁定", "danger") : badge("账号正常", "success"),
    ];
    if (d.roles?.length) headBadges.push(badge(d.roles.join(", ")));

    const metaList = node("div", "lg-stack");
    const infoRow = node("div", "lg-user-meta");
    infoRow.append(
      node("span", "", `用户 ID：${d.userId}`),
      node("span", "", `邮箱：${d.email || "—"}`),
      node("span", "", `历史常驻：${d.homeRegion || "样本不足"}`),
      node("span", "lg-num", `近 7 天：${d.recentProvinces} 省 / ${d.recentRegions} 城 / ${d.recentDevices} 设备`),
    );
    metaList.append(infoRow);

    if (d.summaryReason) {
      metaList.append(inlineAlert(`命中摘要：${d.summaryReason}`, d.riskScore >= 85 ? "danger" : d.riskScore >= 65 ? "warning" : "info"));
    }
    if (d.lockDisabledReason && canManage) {
      metaList.append(node("div", "lg-muted", `锁定说明：${d.lockDisabledReason}`));
    }
    if (d.riskResetAt) {
      metaList.append(node("div", "lg-muted", `上次人工核查水位线：${formatDateTime(d.riskResetAt, locale)}${d.reviewNote ? `（备注：${d.reviewNote}）` : ""}`));
    }

    nodes.push(contentCard(`${d.displayName} (@${d.userName})`, [metaList], {
      headerBadges: headBadges,
      actions: actionBtns,
    }));

    // 评分拆解与铁证对照
    const evNodes = [];
    if (d.evidence?.geoSuspendedByProxyWarning) {
      evNodes.push(inlineAlert("反代 IP 配置异常，当前地域类维度评分已暂停。", "warning"));
    }
    const dims = d.evidence?.dimensions || [];
    if (dims.length === 0) {
      evNodes.push(emptyState("当前有效窗口内暂无命中风险维度。"));
    } else {
      for (const dim of dims) {
        const block = node("div", "lg-dim-block");
        const meter = node("div", "np-meter");
        const pct = dim.maxScore > 0 ? Math.min(100, Math.round((dim.score / dim.maxScore) * 100)) : 0;
        const mTrack = node("div", "np-meter__track");
        const mBar = node("div", pct >= 70 ? "np-meter__bar np-meter__bar--warn" : "np-meter__bar");
        mBar.style.width = `${pct}%`;
        mTrack.append(mBar);
        meter.append(
          node("span", "", dim.title || dim.key),
          mTrack,
          node("span", "np-meter__val", `${dim.score} / ${dim.maxScore}`),
        );
        block.append(meter);
        if (dim.summary) {
          block.append(node("div", "lg-muted", dim.summary));
        }

        for (const pair of dim.evidencePairs || []) {
          const grid = node("div", "lg-pair-grid");
          const meta = node("div", "lg-pair-meta");
          meta.append(badge(`间隔 ${pair.gapMinutes} 分钟`, "warning"));
          if (pair.distanceKm !== null && pair.distanceKm !== undefined) {
            meta.append(badge(`跨距约 ${pair.distanceKm} km`, "danger"));
          }
          grid.append(
            meta,
            node("div", "", `记录 A (#${pair.leftEventId})：${pair.leftLabel}`),
            node("div", "", `记录 B (#${pair.rightEventId})：${pair.rightLabel}`),
          );
          block.append(grid);
        }
        evNodes.push(block);
      }
    }
    nodes.push(contentCard("风险评分拆解与命中证据", evNodes));

    // 设备矩阵
    const devNodes = [];
    if (!d.devices || d.devices.length === 0) {
      devNodes.push(emptyState("近 30 天暂无设备记录。"));
    } else {
      const wrap = node("div", "np-table-wrap");
      const table = node("table", "np-table");
      const thead = node("thead");
      const htr = node("tr");
      for (const h of ["设备标识", "认证 / 终端", "关联地域", "IP 数 / 次数", "网络标记", "活跃时段"]) {
        htr.append(node("th", "", h));
      }
      thead.append(htr);
      const tbody = node("tbody");
      for (const dev of d.devices) {
        const tr = node("tr");
        tr.append(
          node("td", "lg-mono", dev.deviceId.length > 14 ? `${dev.deviceId.slice(0, 14)}…` : dev.deviceId),
          node("td", "", `${dev.authMethod === "token" ? "[令牌] " : ""}${dev.uaFamily}`),
          node("td", "lg-table-cell-wrap", (dev.regions || []).join("、") || "—"),
          node("td", "lg-num", `${dev.distinctIpCount} IP / ${dev.eventCount} 次`),
        );
        const flagTd = node("td");
        flagTd.append(dev.hasHostingIp ? badge("含机房/代理", "warning") : badge("常规网络", "success"));
        tr.append(flagTd);
        tr.append(node("td", "lg-muted lg-num", formatTimeRange(dev.firstSeenAt, dev.lastSeenAt, locale)));
        tbody.append(tr);
      }
      table.append(thead, tbody);
      wrap.append(table);
      devNodes.push(wrap);
    }
    nodes.push(contentCard("设备矩阵（近 30 天，区分单人代理与多人共享）", devNodes));

    // 地域分布
    if (d.regions && d.regions.length > 0) {
      const wrap = node("div", "np-table-wrap");
      const table = node("table", "np-table");
      const thead = node("thead");
      const htr = node("tr");
      for (const h of ["地域", "活跃次数", "登录次数", "设备数", "网络特征", "最近活跃"]) {
        htr.append(node("th", "", h));
      }
      thead.append(htr);
      const tbody = node("tbody");
      for (const r of d.regions) {
        const tr = node("tr");
        tr.append(
          node("td", "", r.region),
          node("td", "lg-num", String(r.eventCount)),
          node("td", "lg-num", String(r.loginCount)),
          node("td", "lg-num", String(r.deviceCount)),
        );
        const netTd = node("td");
        const netRow = node("div", "lg-row");
        if (r.hasHosting) netRow.append(badge("机房/代理", "warning"));
        if (r.hasMobile) netRow.append(badge("移动网", "info"));
        if (!r.hasHosting && !r.hasMobile) netRow.append(badge("常规"));
        netTd.append(netRow);
        tr.append(netTd, node("td", "lg-muted lg-num", formatDateTime(r.lastSeenAt, locale)));
        tbody.append(tr);
      }
      table.append(thead, tbody);
      wrap.append(table);
      nodes.push(contentCard("地域与网络分布（近 30 天）", [wrap]));
    }

    // 登录与活跃时间线（即时筛选）
    const tlFilter = node("div", "np-toolbar lg-toolbar");
    const typeSel = selectControl("lg-ev-type", state.eventFilter.type, [
      ["", "全部事件"],
      ["login", "仅登录事件"],
      ["sample", "仅活跃采样"],
    ], "np-select--auto np-select--sm");
    const hideHosting = npCheckControl("lg-ev-hide-hosting", "隐藏机房/代理 IP", state.eventFilter.hideHosting);
    const jumpOnly = npCheckControl("lg-ev-jump-only", "仅看跨省跳变", state.eventFilter.jumpOnly);

    const applyTimelineFilter = () => {
      state.eventFilter = {
        type: typeSel.value,
        hideHosting: hideHosting.input.checked,
        jumpOnly: jumpOnly.input.checked,
        page: 1,
      };
      loadUserDetail();
    };
    typeSel.addEventListener("change", applyTimelineFilter);
    hideHosting.input.addEventListener("change", applyTimelineFilter);
    jumpOnly.input.addEventListener("change", applyTimelineFilter);
    tlFilter.append(typeSel, hideHosting.wrap, jumpOnly.wrap);

    const tlNodes = [tlFilter];
    if (ev.items.length === 0) {
      tlNodes.push(emptyState("当前筛选下暂无流水记录。"));
    } else {
      const wrap = node("div", "np-table-wrap");
      const table = node("table", "np-table");
      const thead = node("thead");
      const htr = node("tr");
      for (const h of ["时间", "类型", "IP 与归属地", "运营商 / ASN", "终端与设备", "跳变标注"]) {
        htr.append(node("th", "", h));
      }
      thead.append(htr);
      const tbody = node("tbody");
      for (const item of ev.items) {
        const tr = node("tr", item.isCrossProvinceJump ? "is-warn" : "");
        tr.append(node("td", "lg-num", formatDateTime(item.occurredAt, locale)));

        const typeTd = node("td");
        typeTd.append(item.eventType === "login" ? badge("登录", "info") : badge("活跃"));
        if (item.authMethod === "token") {
          typeTd.append(node("div", "lg-muted", "令牌"));
        }
        tr.append(typeTd);

        const locTd = node("td");
        locTd.append(
          node("div", "", `${item.region}${item.district ? `·${item.district}` : ""}`),
          node("div", "lg-muted lg-mono", item.ip || "—"),
        );
        tr.append(locTd);

        const ispTd = node("td");
        const ispRow = node("div", "lg-row");
        ispRow.append(networkBadge(item.networkType));
        if (item.isp) ispRow.append(node("span", "", item.isp));
        ispTd.append(ispRow);
        if (item.asn) {
          ispTd.append(node("div", "lg-muted lg-mono", `AS${item.asn} ${item.asnOrg || ""}`));
        }
        tr.append(ispTd);

        const devTd = node("td");
        devTd.append(
          node("div", "", item.uaFamily || "—"),
          node("div", "lg-muted lg-mono", item.deviceId ? (item.deviceId.length > 12 ? `${item.deviceId.slice(0, 12)}…` : item.deviceId) : "—"),
        );
        tr.append(devTd);

        const jumpTd = node("td", "lg-num");
        if (item.isCrossProvinceJump) {
          const text = item.distanceKmFromPrev != null
            ? `跨省 · 间隔 ${item.gapMinutesFromPrev ?? 0} 分钟 · ${item.distanceKmFromPrev} km`
            : `跨省 · 间隔 ${item.gapMinutesFromPrev ?? 0} 分钟`;
          jumpTd.append(badge(text, "warning"));
        } else {
          jumpTd.textContent = "—";
        }
        tr.append(jumpTd);
        tbody.append(tr);
      }
      table.append(thead, tbody);
      wrap.append(table);
      tlNodes.push(wrap);

      if (ev.totalPages > 1) {
        tlNodes.push(buildPager(ev.page, ev.totalPages, ev.total, (nextPage) => {
          state.eventFilter.page = nextPage;
          loadUserDetail();
        }));
      }
    }

    nodes.push(contentCard("登录与活跃时间线", tlNodes));
    panels.risks.replaceChildren(...nodes);
  }

  // ========== 3. IP 数据库与诊断沙盒 ==========
  async function loadMmdb() {
    if (!state.mmdb) showLoading(panels.mmdb);
    try {
      state.mmdb = await request("/mmdb");
      renderMmdb();
    } catch (err) {
      if (!signal.aborted) showNotice("加载 IP 数据库状态失败。", "danger", err?.message || "");
    }
  }

  function renderMmdb() {
    const m = state.mmdb;
    if (!m) return;

    const nodes = [];

    const syncAllBtn = button("更新全部", "primary", "button", "sm");
    syncAllBtn.disabled = !canManage;
    syncAllBtn.addEventListener("click", async () => {
      setButtonLoading(syncAllBtn, true, "更新中…");
      try {
        const res = await request("/mmdb/sync-all", "POST", {});
        state.mmdb = res.overview;
        showNotice(res.message || "已完成远程数据库同步。", res.failedCount > 0 ? "warning" : "success");
        renderMmdb();
      } catch (err) {
        showNotice("批量同步远程数据库失败。", "danger", err?.message || "");
      } finally {
        setButtonLoading(syncAllBtn, false, "", !canManage);
      }
    });

    const list = node("ul", "lg-mmdb-list");
    for (const s of m.slots) {
      const li = node("li", "lg-mmdb-item");

      const row = node("div", "lg-mmdb-item__row");

      const main = node("div", "lg-mmdb-item__main");
      const titleRow = node("div", "lg-mmdb-title-row");
      const statusBadge = !s.enabled
        ? badge("已停用")
        : s.loaded
          ? badge("已加载", "success")
          : badge("未就绪", "warning");
      titleRow.append(node("span", "lg-mmdb-item__title", slotShortName(s.slot)), statusBadge);
      if (s.lastSyncStatus === "failed") {
        titleRow.append(badge("同步失败", "danger"));
      }

      main.append(titleRow, node("div", "lg-mmdb-item__meta", slotSummaryLine(s, locale)));

      const errorText = s.lastSyncStatus === "failed" && s.lastSyncMessage
        ? s.lastSyncMessage
        : (s.lastError && !isBenignUnloadedHint(s.lastError) ? s.lastError : "");
      if (errorText) {
        main.append(node("div", "lg-mmdb-item__error", errorText));
      }

      const actions = node("div", "lg-mmdb-actions");
      if (canManage && s.enabled && s.mode === "remote") {
        const quickSyncBtn = button(s.loaded ? "更新" : "立即拉取", s.loaded ? "ghost" : "primary", "button", "sm");
        quickSyncBtn.addEventListener("click", async () => {
          setButtonLoading(quickSyncBtn, true, "拉取中…");
          try {
            const res = await request(`/mmdb/${s.slot}/sync`, "POST", { force: false });
            showNotice(`${slotShortName(s.slot)}：${res.message || "同步完成。"}`, res.changed ? "success" : "info");
            await loadMmdb();
          } catch (err) {
            showNotice(`${slotShortName(s.slot)} 拉取失败，已保留原有数据库。`, "danger", err?.message || "");
            await loadMmdb();
          } finally {
            setButtonLoading(quickSyncBtn, false, "", !canManage);
          }
        });
        actions.append(quickSyncBtn);
      } else if (canManage && s.enabled && s.mode === "path") {
        const quickReloadBtn = button("重载", "ghost", "button", "sm");
        quickReloadBtn.addEventListener("click", async () => {
          setButtonLoading(quickReloadBtn, true, "重载中…");
          try {
            await request(`/mmdb/${s.slot}/reload`, "POST", {});
            showNotice(`${slotShortName(s.slot)} 已重新加载。`, "success");
            await loadMmdb();
          } catch (err) {
            showNotice("重新加载失败。", "danger", err?.message || "");
          } finally {
            setButtonLoading(quickReloadBtn, false, "", !canManage);
          }
        });
        actions.append(quickReloadBtn);
      }

      const cfgBtn = button("配置", "", "button", "sm");
      cfgBtn.addEventListener("click", () => openMmdbSlotDialog(s));
      actions.append(cfgBtn);

      row.append(main, actions);
      li.append(row);
      list.append(li);
    }

    nodes.push(contentCard("IP 归属地数据库", [list], {
      flush: true,
      actions: [syncAllBtn],
    }));

    // IP 归属地测试
    const lookupForm = node("form", "lg-inline-bar");
    const ipLbl = node("label", "np-sr", "待解析 IP 地址");
    ipLbl.htmlFor = "lg-lookup-ip";
    const ipInput = node("input", "np-input lg-mono lg-grow-input");
    ipInput.id = "lg-lookup-ip";
    ipInput.type = "text";
    ipInput.placeholder = "输入 IPv4 或 IPv6 地址，留空测试当前 IP";
    const testBtn = button("解析测试", "primary", "submit");
    const myIpBtn = button("测当前 IP", "ghost");

    const resultHost = node("div", "lg-stack");

    const runLookup = async (ipValue) => {
      setButtonLoading(testBtn, true, "解析中…");
      try {
        const res = await request("/mmdb/lookup", "POST", { ip: ipValue });
        state.lookupResult = res;
        renderLookupResult(resultHost, res);
      } catch (err) {
        resultHost.replaceChildren(inlineAlert(err?.message || "解析失败", "danger"));
      } finally {
        setButtonLoading(testBtn, false);
      }
    };

    lookupForm.addEventListener("submit", (e) => {
      e.preventDefault();
      runLookup(ipInput.value.trim());
    });
    myIpBtn.addEventListener("click", () => {
      ipInput.value = "";
      runLookup("");
    });

    lookupForm.append(ipLbl, ipInput, testBtn, myIpBtn);
    if (state.lookupResult) {
      renderLookupResult(resultHost, state.lookupResult);
    }

    nodes.push(contentCard("IP 归属地测试", [lookupForm, resultHost]));

    panels.mmdb.replaceChildren(...nodes);
  }

  function openMmdbSlotDialog(s) {
    const previous = typeof document !== "undefined" ? document.activeElement : null;
    const dialog = node("dialog", "np-dialog lg-mmdb-dialog");
    let busy = false;
    let closed = false;
    let cleanupScheduled = false;
    let backdropPressed = false;
    let activeAbort = null;

    const restoreFocus = () => {
      if (previous?.isConnected && !(typeof document !== "undefined" && document.querySelector?.("dialog[open]"))) {
        try {
          previous.focus?.({ preventScroll: true });
        } catch {
          previous.focus?.();
        }
      }
    };

    const schedulePostClose = () => {
      if (cleanupScheduled) return;
      cleanupScheduled = true;
      afterDialogPaint(() => {
        if (activeAbort) {
          activeAbort.abort();
          activeAbort = null;
        }
        dialog.remove();
        restoreFocus();
      });
    };

    const close = () => {
      if (closed) return;
      closed = true;
      activeDialogs.delete(close);
      if (dialog.open) dialog.close();
      schedulePostClose();
    };

    activeDialogs.add(close);

    dialog.addEventListener("pointerdown", (e) => {
      backdropPressed = e.target === dialog;
    });
    dialog.addEventListener("click", (e) => {
      if (backdropPressed && e.target === dialog) close();
      backdropPressed = false;
    });

    const head = node("div", "np-dialog__head");
    const titles = node("div", "np-dialog__titles");
    titles.append(node("h2", "np-dialog__title", `配置${slotShortName(s.slot)}`));
    if (s.loaded) {
      const subParts = [s.databaseType || "MMDB", formatBytes(s.fileSizeBytes)];
      if (s.buildDate) subParts.push(`构建于 ${formatDateShort(s.buildDate, locale)}`);
      titles.append(node("span", "np-dialog__sub lg-num", subParts.join(" · ")));
    }
    const closeBtn = node("button", "np-icon-btn", "×");
    closeBtn.type = "button";
    closeBtn.setAttribute("aria-label", "关闭");
    closeBtn.addEventListener("click", () => close());
    head.append(titles, closeBtn);

    const body = node("div", "np-dialog__body");
    const fs = node("fieldset", "np-fieldset np-fields");
    fs.disabled = !canManage;

    const enabledSw = npSwitchControl(`lg-dlg-en-${s.slot}`, "启用该数据库槽位", s.enabled);

    const fmtOptions = slotFormatOptions(s.slot);
    const hasMultiFormat = fmtOptions.length > 1;
    const formatSel = hasMultiFormat ? selectControl(`lg-dlg-fmt-${s.slot}`, s.format, fmtOptions) : null;
    const getFormatValue = () => (formatSel ? formatSel.value : s.format);

    const modeSel = selectControl(`lg-dlg-mode-${s.slot}`, s.mode, [
      ["remote", "远程地址（定期自动更新）"],
      ["managed", "手动上传 (.mmdb)"],
      ["path", "服务器本地绝对路径"],
    ]);

    // 1) 远程地址模式
    const remoteUrlInput = node("input", "np-input lg-mono");
    remoteUrlInput.id = `lg-dlg-url-${s.slot}`;
    remoteUrlInput.type = "url";
    remoteUrlInput.placeholder = s.defaultRemoteUrl || "https://example.com/database.mmdb";
    remoteUrlInput.value = s.remoteUrl || "";

    const resetUrlBtn = s.defaultRemoteUrl ? button("恢复默认地址", "link", "button", "xs") : null;
    const syncResetVis = () => {
      if (resetUrlBtn) resetUrlBtn.hidden = remoteUrlInput.value.trim() === s.defaultRemoteUrl;
    };
    remoteUrlInput.addEventListener("input", syncResetVis);
    if (resetUrlBtn) {
      resetUrlBtn.addEventListener("click", () => {
        remoteUrlInput.value = s.defaultRemoteUrl;
        syncResetVis();
        remoteUrlInput.focus();
      });
    }
    syncResetVis();

    const remoteUrlField = npField("远程下载地址", remoteUrlInput, {
      helpText: "支持直链或镜像地址，拉取后自动校验 .mmdb 格式并热重载。",
      labelAction: resetUrlBtn,
    });

    const autoSw = npSwitchControl(`lg-dlg-auto-${s.slot}`, "定期自动更新", s.autoUpdate);
    const intervalGroup = node("div", "np-input-group lg-interval-group");
    const intervalInput = node("input", "np-input np-input--sm lg-interval-input");
    intervalInput.id = `lg-dlg-iv-${s.slot}`;
    intervalInput.type = "number";
    intervalInput.min = "1";
    intervalInput.max = "90";
    intervalInput.value = String(s.updateIntervalDays || 7);
    intervalInput.setAttribute("aria-label", "自动更新周期（天）");
    intervalGroup.append(
      node("span", "np-input-group__addon", "每"),
      intervalInput,
      node("span", "np-input-group__addon", "天"),
    );

    const syncIntervalState = () => {
      intervalInput.disabled = !autoSw.input.checked;
    };
    autoSw.input.addEventListener("change", syncIntervalState);
    syncIntervalState();

    const cycleWrap = node("div", "lg-remote-cycle");
    cycleWrap.append(autoSw.wrap, intervalGroup);
    const remoteCycleField = node("div", "np-field");
    remoteCycleField.append(cycleWrap, node("p", "np-help", "每日定时检查到期槽位，命中 304 时自动跳过重复下载。"));

    // 2) 手动上传模式
    let selectedFile = null;
    const fileInput = node("input", "np-sr np-dropzone__input");
    fileInput.id = `lg-dlg-file-${s.slot}`;
    fileInput.type = "file";
    fileInput.accept = ".mmdb";

    const dropLead = node("p", "lg-dropzone__lead", "拖放 .mmdb 文件至此，或点击选择文件");
    const pickLabel = node("label", "np-btn np-btn--sm", "选择文件");
    pickLabel.htmlFor = fileInput.id;
    if (!canManage) pickLabel.setAttribute("aria-disabled", "true");
    const clearFileBtn = button("清除", "ghost", "button", "sm");
    clearFileBtn.hidden = true;
    const dropBtnRow = node("div", "lg-row");
    dropBtnRow.append(pickLabel, clearFileBtn);

    const dropHint = node(
      "p",
      "lg-dropzone__hint",
      s.managedFileName ? `当前托管文件：${s.managedFileName}` : "支持最大 200 MB · 上传后自动校验并热重载",
    );

    const dropzone = node("div", "np-dropzone lg-dropzone");
    dropzone.append(dropLead, fileInput, dropBtnRow, dropHint);
    const uploadField = npField("上传数据库文件", dropzone);

    // 3) 本地路径模式
    const extPathInput = node("input", "np-input lg-mono");
    extPathInput.id = `lg-dlg-path-${s.slot}`;
    extPathInput.type = "text";
    extPathInput.placeholder = "/data/geo/GeoLite2-City.mmdb";
    extPathInput.value = s.externalPath || "";
    const pathField = npField("本地文件路径", extPathInput, {
      helpText: "填写服务器磁盘上的 .mmdb 绝对路径；插件卸载时不会删除外部文件。",
    });

    const errHost = node("div");

    fs.append(enabledSw.wrap);
    if (formatSel) fs.append(npField("数据格式", formatSel));
    fs.append(
      npField("供给模式", modeSel),
      remoteUrlField,
      remoteCycleField,
      uploadField,
      pathField,
    );

    body.append(fs);
    if (s.loaded && s.sampleCheckSummary) {
      body.append(node("p", "lg-mmdb-dialog__note", `最近抽检：${s.sampleCheckSummary}`));
    }
    if (s.lastError && !isBenignUnloadedHint(s.lastError)) {
      body.append(inlineAlert(s.lastError, "danger"));
    }
    body.append(errHost);

    // 底部操作栏（左侧次要重载，右侧取消 / 保存 / 主动作）
    const foot = node("div", "np-dialog__foot");
    const cancelBtn = button("取消", "ghost");
    const saveBtn = button("保存配置");
    saveBtn.disabled = !canManage;
    const syncBtn = button("保存并拉取", "primary");
    syncBtn.disabled = !canManage;
    const uploadBtn = button("上传并加载", "primary");
    uploadBtn.disabled = true;

    const showReload = Boolean(canManage && (s.loaded || s.managedFileName || s.mode === "path"));
    let reloadBtn = null;
    if (showReload) {
      const footStart = node("div", "np-dialog__foot-start");
      reloadBtn = button("重新加载", "ghost", "button", "sm");
      footStart.append(reloadBtn);
      foot.append(footStart);
    }

    const syncActionButtons = () => {
      const slotEnabled = enabledSw.input.checked;
      fs.disabled = !canManage || busy;
      cancelBtn.disabled = false;
      closeBtn.disabled = false;
      saveBtn.disabled = !canManage || busy;
      syncBtn.disabled = !canManage || busy || !slotEnabled;
      uploadBtn.disabled = !canManage || busy || !slotEnabled || !selectedFile;
      if (reloadBtn) reloadBtn.disabled = !canManage || busy || !slotEnabled;
      if (!canManage || busy) {
        pickLabel.setAttribute("aria-disabled", "true");
      } else {
        pickLabel.removeAttribute("aria-disabled");
      }

      if (modeSel.value === "path" && slotEnabled) {
        saveBtn.className = "np-btn np-btn--primary";
        saveBtn.textContent = "保存并加载";
        saveBtn.dataset.npLabel = "保存并加载";
      } else {
        saveBtn.className = "np-btn";
        saveBtn.textContent = "保存配置";
        saveBtn.dataset.npLabel = "保存配置";
      }
    };

    const setBusy = (nextBusy) => {
      busy = Boolean(nextBusy);
      syncActionButtons();
    };

    const setPickedFile = (file) => {
      if (busy) return;
      selectedFile = file || null;
      if (selectedFile) {
        dropLead.textContent = `${selectedFile.name}（${formatBytes(selectedFile.size)}）`;
        dropLead.classList.add("is-selected");
        pickLabel.textContent = "重新选择";
        clearFileBtn.hidden = false;
      } else {
        dropLead.textContent = "拖放 .mmdb 文件至此，或点击选择文件";
        dropLead.classList.remove("is-selected");
        pickLabel.textContent = "选择文件";
        clearFileBtn.hidden = true;
        fileInput.value = "";
      }
      syncActionButtons();
    };

    fileInput.addEventListener("change", () => setPickedFile(fileInput.files?.[0] || null));
    clearFileBtn.addEventListener("click", () => setPickedFile(null));
    dropzone.addEventListener("dragover", (e) => {
      if (!canManage || busy) return;
      e.preventDefault();
      dropzone.classList.add("is-over");
    });
    dropzone.addEventListener("dragleave", (e) => {
      if (!dropzone.contains(e.relatedTarget)) dropzone.classList.remove("is-over");
    });
    dropzone.addEventListener("drop", (e) => {
      e.preventDefault();
      dropzone.classList.remove("is-over");
      if (!canManage || busy) return;
      const dropped = e.dataTransfer?.files?.[0];
      if (dropped) setPickedFile(dropped);
    });

    const syncModeVis = () => {
      const mode = modeSel.value;
      remoteUrlField.hidden = mode !== "remote";
      remoteCycleField.hidden = mode !== "remote";
      uploadField.hidden = mode !== "managed";
      pathField.hidden = mode !== "path";

      syncBtn.hidden = mode !== "remote";
      uploadBtn.hidden = mode !== "managed";
      syncActionButtons();
    };
    modeSel.addEventListener("change", syncModeVis);
    enabledSw.input.addEventListener("change", syncActionButtons);
    syncModeVis();

    cancelBtn.addEventListener("click", () => close());

    saveBtn.addEventListener("click", async () => {
      if (busy || closed || !canManage) return;
      errHost.replaceChildren();
      const reqAbort = new AbortController();
      activeAbort = reqAbort;
      setBusy(true);
      setButtonLoading(saveBtn, true, "保存中…");
      try {
        await request(
          `/mmdb/${s.slot}`,
          "PUT",
          {
            enabled: enabledSw.input.checked,
            mode: modeSel.value,
            format: getFormatValue(),
            externalPath: extPathInput.value.trim(),
            remoteUrl: remoteUrlInput.value.trim(),
            autoUpdate: autoSw.input.checked,
            updateIntervalDays: Number(intervalInput.value) || 7,
          },
          reqAbort.signal
        );
        if (closed || reqAbort.signal.aborted) return;
        busy = false;
        close();
        showNotice(`${slotShortName(s.slot)} 配置已更新。`, "success");
        void loadMmdb();
      } catch (err) {
        if (closed || reqAbort.signal.aborted) return;
        errHost.replaceChildren(inlineAlert(err?.message || "保存配置失败。", "danger"));
      } finally {
        if (activeAbort === reqAbort) activeAbort = null;
        if (!closed) {
          setButtonLoading(saveBtn, false);
          setBusy(false);
        }
      }
    });

    syncBtn.addEventListener("click", async () => {
      if (busy || closed || !canManage || !enabledSw.input.checked) return;
      const url = remoteUrlInput.value.trim();
      if (!url) {
        errHost.replaceChildren(inlineAlert("请先填写有效的远程数据库下载地址。", "warning"));
        remoteUrlInput.focus();
        return;
      }
      errHost.replaceChildren();
      const reqAbort = new AbortController();
      activeAbort = reqAbort;
      setBusy(true);
      setButtonLoading(syncBtn, true, "拉取校验中…");
      try {
        const res = await request(
          `/mmdb/${s.slot}/sync`,
          "POST",
          {
            remoteUrl: url,
            format: getFormatValue(),
            autoUpdate: autoSw.input.checked,
            updateIntervalDays: Number(intervalInput.value) || 7,
            force: false,
          },
          reqAbort.signal
        );
        if (closed || reqAbort.signal.aborted) return;
        busy = false;
        close();
        showNotice(`${slotShortName(s.slot)}：${res.message || "同步完成。"}`, res.changed ? "success" : "info");
        void loadMmdb();
      } catch (err) {
        if (closed || reqAbort.signal.aborted) return;
        errHost.replaceChildren(inlineAlert(err?.message || "远程拉取失败，已保留原有数据库。", "danger"));
      } finally {
        if (activeAbort === reqAbort) activeAbort = null;
        if (!closed) {
          setButtonLoading(syncBtn, false);
          setBusy(false);
        }
      }
    });

    uploadBtn.addEventListener("click", async () => {
      if (busy || closed || !canManage || !enabledSw.input.checked) return;
      if (!selectedFile) {
        errHost.replaceChildren(inlineAlert("请先选择要上传的 .mmdb 文件。", "warning"));
        return;
      }
      errHost.replaceChildren();
      const reqAbort = new AbortController();
      activeAbort = reqAbort;
      setBusy(true);
      setButtonLoading(uploadBtn, true, "上传校验中…");
      try {
        await uploadFile(`/mmdb/${s.slot}/upload`, selectedFile, { format: getFormatValue() }, reqAbort.signal);
        if (closed || reqAbort.signal.aborted) return;
        busy = false;
        close();
        showNotice(`${slotShortName(s.slot)} 上传并热重载成功。`, "success");
        void loadMmdb();
      } catch (err) {
        if (closed || reqAbort.signal.aborted) return;
        errHost.replaceChildren(inlineAlert(err?.message || "上传或校验失败，已保留原有数据库。", "danger"));
      } finally {
        if (activeAbort === reqAbort) activeAbort = null;
        if (!closed) {
          setButtonLoading(uploadBtn, false);
          setBusy(false);
        }
      }
    });

    if (reloadBtn) {
      reloadBtn.addEventListener("click", async () => {
        if (busy || closed || !canManage || !enabledSw.input.checked) return;
        errHost.replaceChildren();
        const reqAbort = new AbortController();
        activeAbort = reqAbort;
        setBusy(true);
        setButtonLoading(reloadBtn, true, "重载中…");
        try {
          await request(`/mmdb/${s.slot}/reload`, "POST", {}, reqAbort.signal);
          if (closed || reqAbort.signal.aborted) return;
          busy = false;
          close();
          showNotice(`${slotShortName(s.slot)} 已重新加载。`, "success");
          void loadMmdb();
        } catch (err) {
          if (closed || reqAbort.signal.aborted) return;
          errHost.replaceChildren(inlineAlert(err?.message || "重新加载失败。", "danger"));
        } finally {
          if (activeAbort === reqAbort) activeAbort = null;
          if (!closed) {
            setButtonLoading(reloadBtn, false);
            setBusy(false);
          }
        }
      });
    }

    dialog.addEventListener(
      "close",
      () => {
        if (!closed) {
          closed = true;
          activeDialogs.delete(close);
        }
        schedulePostClose();
      },
      { once: true }
    );

    foot.append(cancelBtn, saveBtn, syncBtn, uploadBtn);
    dialog.append(head, body, foot);
    ((typeof document !== "undefined" && document.body) || root).append(dialog);
    dialog.showModal();
  }

  function renderLookupResult(host, res) {
    const l = res.lookup;
    const p = res.proxyHealth;
    const out = [];

    if (p && !p.healthy && p.warning) {
      out.push(inlineAlert(p.warning, "danger"));
    } else if (p) {
      out.push(inlineAlert(`反代真实 IP 自检正常（最近采样 ${p.sampleCount} 条，私网占比 ${Math.round(p.privateIpRatio * 100)}%）。`, "success"));
    }

    const dl = node("dl", "np-dl lg-lookup-dl");
    const rows = [
      ["查询地址", l.queryIp],
      ["融合归属地", `${l.displayRegion}（${l.merged.countryCode || "—"}）`],
      ["运营商 / ASN", `${l.merged.isp || "—"} / ${l.merged.asn ? `AS${l.merged.asn} ${l.merged.asnOrg}` : "—"}`],
      ["网络属性", l.merged.networkType],
      ["坐标", Number.isFinite(l.merged.latitude) && Number.isFinite(l.merged.longitude) ? `${l.merged.latitude.toFixed(4)}, ${l.merged.longitude.toFixed(4)}` : "—"],
      ["槽位 1 (国际库)", l.globalCity.hit ? `${l.globalCity.countryCode} ${l.globalCity.province} ${l.globalCity.city}` : "未命中"],
      ["槽位 2 (中国库)", l.cnPrecision.hit ? `${l.cnPrecision.province} ${l.cnPrecision.city} ${l.cnPrecision.district} (${l.cnPrecision.isp || "—"})` : "未命中"],
      ["槽位 3 (ASN 库)", l.asn.hit ? `AS${l.asn.asn || "—"} ${l.asn.asnOrg || ""}` : "未命中"],
    ];
    for (const [k, v] of rows) {
      dl.append(node("dt", "", k), node("dd", "lg-mono", v));
    }
    out.push(dl);
    host.replaceChildren(...out);
  }

  // ========== 4. 策略与通知设置 ==========
  async function loadSettings() {
    if (!state.settings) showLoading(panels.settings);
    try {
      state.settings = await request("/settings");
      renderSettings();
    } catch (err) {
      if (!signal.aborted) showNotice("加载策略设置失败。", "danger", err?.message || "");
    }
  }

  function renderSettings() {
    const s = state.settings;
    if (!s) return;

    const form = node("form", "lg-form");
    const saveBar = createSaveBar("保存设置", canManage);

    const enabledCk = checkInput("lg-s-enabled", s.enabled);
    const presetSel = selectControl("lg-s-preset", s.preset, [
      ["relaxed", "宽松（适合多代理/跨境社区）"],
      ["balanced", "均衡（默认推荐）"],
      ["strict", "严格（适合高价值内容站）"],
      ["custom", "自定义"],
    ]);

    const sampleField = unitNumberInput("lg-s-sample", s.sampleIntervalMinutes, 5, 60, "分钟");
    const retentionField = unitNumberInput("lg-s-retention", s.retentionDays, 35, 365, "天");
    const concWinField = unitNumberInput("lg-s-conc", s.concurrentWindowMinutes, 5, 120, "分钟");
    const devWatchInput = numberInput("lg-s-dev-w", s.deviceThresholdWatch, 2, 30);
    const devMedInput = numberInput("lg-s-dev-m", s.deviceThresholdMedium, 3, 40);
    const devHighInput = numberInput("lg-s-dev-h", s.deviceThresholdHigh, 4, 50);
    const proxyWeightInput = numberInput("lg-s-proxy-w", s.proxyJumpWeight, 0, 1, "0.1");
    const excludeTokenCk = checkInput("lg-s-token", s.excludeTokenTraffic);

    const presetBoundInputs = [
      sampleField.input,
      concWinField.input,
      devWatchInput,
      devMedInput,
      devHighInput,
      proxyWeightInput,
    ];
    for (const inp of presetBoundInputs) {
      inp.addEventListener("input", () => {
        if (presetSel.value !== "custom") presetSel.value = "custom";
      });
    }

    presetSel.addEventListener("change", () => {
      if (presetSel.value === "relaxed") {
        sampleField.input.value = "15";
        concWinField.input.value = "20";
        devWatchInput.value = "6";
        devMedInput.value = "7";
        devHighInput.value = "8";
        proxyWeightInput.value = "0";
      } else if (presetSel.value === "balanced") {
        sampleField.input.value = "10";
        concWinField.input.value = "30";
        devWatchInput.value = "4";
        devMedInput.value = "5";
        devHighInput.value = "6";
        proxyWeightInput.value = "0.2";
      } else if (presetSel.value === "strict") {
        sampleField.input.value = "5";
        concWinField.input.value = "45";
        devWatchInput.value = "3";
        devMedInput.value = "4";
        devHighInput.value = "5";
        proxyWeightInput.value = "0.5";
      }
    });

    const devGroup = node("div", "lg-thresholds");
    devGroup.append(
      npField("轻度 (+8)", devWatchInput),
      npField("中度 (+16)", devMedInput),
      npField("重度 (+25)", devHighInput),
    );

    const customAsnArea = node("textarea", "np-textarea lg-mono");
    customAsnArea.id = "lg-s-asns";
    customAsnArea.rows = 3;
    customAsnArea.placeholder = "每行一个纯数字 ASN，例如 13335";
    customAsnArea.value = (s.customHostingAsns || []).join("\n");

    const dirInput = node("input", "np-input lg-mono lg-wide-input");
    dirInput.id = "lg-s-dir";
    dirInput.type = "text";
    dirInput.value = s.managedStorageDirectory || "";

    const accessSel = selectControl("lg-s-access", s.mmdbAccessMode, [
      ["memory-mapped", "内存映射（默认低内存占用）"],
      ["memory", "整库载入内存"],
    ]);

    const mailCk = checkInput("lg-s-mail-en", s.alertEmailEnabled);
    const mailToInput = node("input", "np-input lg-wide-input");
    mailToInput.id = "lg-s-mail-to";
    mailToInput.type = "text";
    mailToInput.placeholder = "admin@example.com（多个用英文逗号分隔）";
    mailToInput.value = s.alertEmailRecipients || "";
    const cooldownField = unitNumberInput("lg-s-mail-cd", s.alertCooldownHours, 1, 72, "小时");

    const mailToRow = controlRow("告警收件邮箱", mailToInput, "多个收件人用英文逗号分隔。");
    const cooldownRow = controlRow("同账号提醒冷却", cooldownField.group, "冷却期内不对同一高风险账号重复发送告警邮件。");
    const syncMailVis = () => {
      mailToRow.hidden = !mailCk.checked;
      cooldownRow.hidden = !mailCk.checked;
    };
    mailCk.addEventListener("change", syncMailVis);
    syncMailVis();

    const card1 = settingsCard("采集与评分策略", !canManage, [
      switchRow("启用登录异常监测", enabledCk, "关闭后将停止记录新事件，历史轨迹仍可查阅。"),
      controlRow("风险灵敏度预设", presetSel, "切换预设会自动填充下方推荐参数；手动调整后自动切换为「自定义」。"),
      controlRow("活跃采样间隔", sampleField.group, "同一用户、设备与 IP 在该固定窗口内仅记录一次活跃采样（5 ~ 60 分钟）。"),
      controlRow("流水保留周期", retentionField.group, "每日自动清理超期流水，至少保留 35 天以支撑 30 天历史常驻地基线。"),
      controlRow("并发多活判定窗口", concWinField.group, "在该时间窗内跨省且跨设备非机房活跃即记入并发多活。"),
      controlRow("近 7 天多设备阈值", devGroup, "独立浏览器设备数达到对应阈值时累加风险分。"),
      controlRow("机房/代理跳变权重", proxyWeightInput, "0 ~ 1：0 表示完全忽略机房或跨境代理跳变，0.2 为均衡降权。"),
      switchRow("令牌请求不计入设备评分", excludeTokenCk, "个人访问令牌与 OAuth 流量仍记录时间线，但不触发设备膨胀与并发告警。"),
      controlRow("自定义机房 / 代理 ASN", customAsnArea, "与内置云厂商 ASN 清单合并识别。"),
    ]);

    const card2 = settingsCard("数据库存储与管理员邮件提醒", !canManage, [
      controlRow("托管 .mmdb 存储目录", dirInput, "远程自动拉取与后台手动上传的 IP 数据库均保存在此目录，插件升级时不会丢失。"),
      controlRow("MMDB 读取方式", accessSel, "仅当容器挂载卷不支持内存映射时再切换为整库载入。"),
      switchRow("开启高风险汇总邮件提醒", mailCk, "每 6 小时汇总一次未处理的高风险账号发送给管理员（不自动封号）。"),
      mailToRow,
      cooldownRow,
    ]);

    form.addEventListener("input", () => saveBar.setDirty());
    form.addEventListener("change", () => saveBar.setDirty());

    form.addEventListener("submit", async (e) => {
      e.preventDefault();
      saveBar.setSaving();
      try {
        const asns = customAsnArea.value
          .split(/[\s,;]+/)
          .map((x) => Number(x.replace(/^AS/i, "")))
          .filter((n) => Number.isInteger(n) && n > 0);

        const payload = {
          enabled: enabledCk.checked,
          preset: presetSel.value,
          sampleIntervalMinutes: Number(sampleField.input.value),
          retentionDays: Number(retentionField.input.value),
          concurrentWindowMinutes: Number(concWinField.input.value),
          deviceThresholdWatch: Number(devWatchInput.value),
          deviceThresholdMedium: Number(devMedInput.value),
          deviceThresholdHigh: Number(devHighInput.value),
          proxyJumpWeight: Number(proxyWeightInput.value),
          excludeTokenTraffic: excludeTokenCk.checked,
          customHostingAsns: asns,
          managedStorageDirectory: dirInput.value.trim(),
          mmdbAccessMode: accessSel.value,
          alertEmailEnabled: mailCk.checked,
          alertEmailRecipients: mailToInput.value.trim(),
          alertCooldownHours: Number(cooldownField.input.value),
        };
        state.settings = await request("/settings", "PUT", payload);
        saveBar.setSaved(`已保存于 ${new Date().toLocaleTimeString(locale)}`);
      } catch (err) {
        saveBar.setError(err?.message || "保存失败");
      }
    });

    form.append(card1, card2, saveBar.bar);
    panels.settings.replaceChildren(form);
  }

  // ========== 5. 人工处置记录 ==========
  let reviewsSeq = 0;
  let reviewsAbort = null;

  async function loadReviews() {
    if (reviewsAbort) {
      reviewsAbort.abort();
      reviewsAbort = null;
    }

    const seq = ++reviewsSeq;
    const reqAbort = new AbortController();
    reviewsAbort = reqAbort;
    const onParentAbort = () => reqAbort.abort();
    signal.addEventListener("abort", onParentAbort, { once: true });

    if (!state.reviews) showLoading(panels.reviews);
    try {
      const reviews = await request(
        `/reviews?page=${state.reviewsPage}&pageSize=${state.reviewsPageSize}`,
        "GET",
        undefined,
        reqAbort.signal,
      );
      if (seq !== reviewsSeq || state.activeTab !== "reviews" || reqAbort.signal.aborted) {
        return;
      }

      if (reviews.total > 0 && reviews.items.length === 0 && reviews.totalPages > 0 && state.reviewsPage > reviews.totalPages) {
        state.reviewsPage = reviews.totalPages;
        return loadReviews();
      }

      state.reviews = reviews;
      renderReviews();
    } catch (err) {
      if (seq === reviewsSeq && !reqAbort.signal.aborted && !signal.aborted) {
        showNotice("加载处置记录失败。", "danger", err?.message || "");
      }
    } finally {
      signal.removeEventListener("abort", onParentAbort);
      if (reviewsAbort === reqAbort) reviewsAbort = null;
    }
  }

  function renderReviews() {
    const r = state.reviews;
    if (!r) return;

    if (r.items.length === 0) {
      panels.reviews.replaceChildren(contentCard("人工处置记录", [emptyState("暂无管理员人工处置记录。")]));
      return;
    }

    const wrap = node("div", "np-table-wrap");
    const table = node("table", "np-table");
    const thead = node("thead");
    const htr = node("tr");
    for (const h of ["时间", "目标用户", "处置动作", "当时风险快照", "备注", "操作人"]) {
      htr.append(node("th", "", h));
    }
    thead.append(htr);

    const tbody = node("tbody");
    for (const item of r.items) {
      const tr = node("tr");
      tr.append(node("td", "lg-num", formatDateTime(item.createdAt, locale)));

      const uTd = node("td");
      const link = node("a", "np-cell-title", `${item.displayName} (@${item.userName})`);
      link.href = `${BASE_PATH}/users?userId=${item.userId}`;
      link.dataset.enhanceNav = "false";
      link.addEventListener("click", (e) => {
        e.preventDefault();
        navigate("risks", item.userId, true);
      });
      uTd.append(link);
      tr.append(uTd);

      const actTd = node("td");
      const tone = item.action === "lock" ? "danger" : item.action === "unlock" ? "success" : "info";
      actTd.append(badge(actionLabel(item.action), tone));
      if (item.action === "lock") {
        actTd.append(node("div", "lg-muted", item.isPermanent ? "永久锁定" : `至 ${formatDateTime(item.lockUntil, locale)}`));
      }
      tr.append(actTd);

      const snapTd = node("td", "lg-table-cell-wrap");
      snapTd.append(
        node("div", "lg-num", `评分 ${item.scoreSnapshot}`),
        node("div", "lg-muted", item.reasonSnapshot || "—"),
      );
      tr.append(snapTd);

      tr.append(
        node("td", "lg-table-cell-wrap", item.note || "—"),
        node("td", "", item.operatorName || `#${item.operatorId}`),
      );
      tbody.append(tr);
    }
    table.append(thead, tbody);
    wrap.append(table);

    const bodyNodes = [wrap];
    bodyNodes.push(buildPager(
      r.page,
      Math.max(1, r.totalPages),
      r.total,
      (nextPage) => {
        state.reviewsPage = nextPage;
        loadReviews();
      },
      {
        pageSize: state.reviewsPageSize,
        onPageSizeChange: (nextSize) => {
          state.reviewsPageSize = nextSize;
          state.reviewsPage = 1;
          loadReviews();
        },
      },
    ));
    panels.reviews.replaceChildren(contentCard("人工处置记录", bodyNodes));
  }

  // ========== 通用分页器与处置弹窗 ==========
  function buildPager(page, totalPages, total, onPage, { pageSize = null, onPageSizeChange = null } = {}) {
    const bar = node("div", "np-pager lg-pager");
    bar.append(node("span", "np-pager__total lg-muted lg-num", `共 ${total} 条 · 第 ${page} / ${totalPages} 页`));

    const right = node("div", "lg-pager__right");
    if (pageSize && onPageSizeChange) {
      const sizeWrap = node("label", "np-pager__size lg-muted");
      const sizeSel = selectControl("", String(pageSize), [
        ["20", "20 条/页"],
        ["50", "50 条/页"],
        ["100", "100 条/页"],
      ], "np-select--auto np-select--sm");
      sizeSel.setAttribute("aria-label", "每页显示条数");
      sizeSel.addEventListener("change", () => onPageSizeChange(Number(sizeSel.value)));
      sizeWrap.append(sizeSel);
      right.append(sizeWrap);
    }

    const nav = node("div", "np-pager__nav");
    if (totalPages > 2) {
      const first = button("首页", "", "button", "sm");
      first.disabled = page <= 1;
      first.addEventListener("click", () => onPage(1));
      nav.append(first);
    }
    const prev = button("上一页", "", "button", "sm");
    prev.disabled = page <= 1;
    prev.addEventListener("click", () => onPage(page - 1));
    const next = button("下一页", "", "button", "sm");
    next.disabled = page >= totalPages;
    next.addEventListener("click", () => onPage(page + 1));
    nav.append(prev, next);
    if (totalPages > 2) {
      const last = button("末页", "", "button", "sm");
      last.disabled = page >= totalPages;
      last.addEventListener("click", () => onPage(totalPages));
      nav.append(last);
    }

    right.append(nav);
    bar.append(right);
    return bar;
  }

  function openDismissDialog(userId, userName, onDone) {
    const noteInput = node("textarea", "np-textarea");
    noteInput.id = "lg-dlg-dismiss-note";
    noteInput.rows = 3;
    noteInput.placeholder = "例如：已确认本人常驻出差或开启代理";
    openActionDialog(root, {
      title: `标记 @${userName} 为已核查正常`,
      description: "将重置当前风险分并设置核查水位线，后续仅统计此刻之后的新活动，历史流水仍完整保留。",
      fields: [npField("核查说明（可选）", noteInput)],
      confirmLabel: "确认标记正常",
      onConfirm: async () => {
        const res = await request(`/users/${userId}/dismiss`, "POST", { note: noteInput.value.trim() });
        showNotice(res.message || "已标记正常。", "success");
        Promise.resolve(onDone()).catch(() => {});
      },
    });
  }

  function openWhitelistDialog(userId, userName, targetState, onDone) {
    const noteInput = node("textarea", "np-textarea");
    noteInput.id = "lg-dlg-wl-note";
    noteInput.rows = 3;
    noteInput.placeholder = "例如：测试账号 / 内部编辑共用";
    openActionDialog(root, {
      title: targetState ? `将 @${userName} 加入白名单` : `将 @${userName} 移出白名单`,
      description: targetState
        ? "加入白名单后仍记录登录轨迹供排查，但不再进入待审风险队列或触发邮件告警。"
        : "移出白名单后，该账号将恢复常规风险队列展示。",
      fields: [npField("备注说明（可选）", noteInput)],
      confirmLabel: targetState ? "加入白名单" : "移出白名单",
      onConfirm: async () => {
        const res = await request(`/users/${userId}/whitelist`, "PUT", {
          whitelisted: targetState,
          note: noteInput.value.trim(),
        });
        showNotice(res.message || "白名单状态已更新。", "success");
        Promise.resolve(onDone()).catch(() => {});
      },
    });
  }

  function openLockDialog(userId, userName, onDone) {
    const durSel = selectControl("lg-lock-dur", "24", [
      ["24", "锁定 24 小时"],
      ["168", "锁定 7 天"],
      ["720", "锁定 30 天"],
      ["permanent", "永久锁定"],
    ]);
    const noteInput = node("textarea", "np-textarea");
    noteInput.id = "lg-dlg-lock-note";
    noteInput.rows = 3;
    noteInput.placeholder = "将记入处置记录与站点审计日志";
    openActionDialog(root, {
      title: `手动锁定账号 @${userName}`,
      description: "锁定期间该账号的后续认证与会话均会被拒绝；到期或手动解锁后恢复。",
      fields: [npField("锁定时长", durSel), npField("锁定原因", noteInput)],
      confirmLabel: "确认锁定",
      confirmVariant: "danger",
      onConfirm: async () => {
        const permanent = durSel.value === "permanent";
        const res = await request(`/users/${userId}/lock`, "POST", {
          permanent,
          durationHours: permanent ? null : Number(durSel.value),
          note: noteInput.value.trim(),
        });
        showNotice(res.message || "账号已锁定。", "success");
        Promise.resolve(onDone()).catch(() => {});
      },
    });
  }

  function openUnlockDialog(userId, userName, onDone) {
    const reset = npCheckControl("lg-unlock-reset", "同时重置风险核查水位线（避免旧记录继续报警）", true);
    const noteInput = node("textarea", "np-textarea");
    noteInput.id = "lg-dlg-unlock-note";
    noteInput.rows = 3;
    noteInput.placeholder = "可选：填写解锁备注";
    openActionDialog(root, {
      title: `手动解锁账号 @${userName}`,
      description: "解锁后用户可立即恢复正常登录。",
      fields: [reset.wrap, npField("解锁备注（可选）", noteInput)],
      confirmLabel: "确认解锁",
      onConfirm: async () => {
        const res = await request(`/users/${userId}/unlock`, "POST", {
          resetRisk: reset.input.checked,
          note: noteInput.value.trim(),
        });
        showNotice(res.message || "账号已解锁。", "success");
        Promise.resolve(onDone()).catch(() => {});
      },
    });
  }

  syncTabs();
  loadActiveTab();

  return () => {
    closeAllDialogs();
    controller.abort();
  };
}
