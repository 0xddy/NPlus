import { ApiError, apiFetch, pluginApi } from "@netpress/editor-sdk";
import {
  BASE_PATH,
  SETTINGS_PATH,
  WORKBENCH_PATH,
  inlineAlert,
  node,
  workbenchUrl,
} from "./shared.js";
import { createOverviewTab } from "./overview.js";
import { createSettingsTab } from "./settings.js";
import { closeAllDialogs } from "./dialogs.js";

function resolveTabFromPath(pathname, canManage) {
  if (!canManage) return "overview";
  const clean = (pathname || BASE_PATH).split(/[?#]/)[0].replace(/\/+$/, "");
  if (clean === SETTINGS_PATH) return "settings";
  return "overview";
}

function initialLocation(ctx) {
  const loc = typeof window !== "undefined" ? window.location : null;
  if (loc && loc.pathname && loc.pathname.startsWith(BASE_PATH)) {
    return { pathname: loc.pathname, search: loc.search || "" };
  }
  return { pathname: ctx?.page?.url || BASE_PATH, search: "" };
}

export default function mount(el, ctx) {
  const controller = new AbortController();
  const { signal } = controller;
  const apiBase = pluginApi(ctx, ctx.page);
  const locale = ctx?.locale || "zh-CN";
  const caps = new Set(ctx?.user?.capabilities || []);
  const canManage = caps.has("dbo:manage");
  const userKey = `${ctx?.user?.id || "0"}_${ctx?.user?.name || "admin"}`;
  let destroyed = false;

  function req(path, opts = {}) {
    if (!apiBase) {
      return Promise.reject(new ApiError("DBO 接口暂不可用。", 0));
    }
    const method = opts.method || (opts.body !== undefined ? "POST" : "GET");
    if (method !== "GET" && (!ctx?.csrf?.header || !ctx?.csrf?.token)) {
      return Promise.reject(new ApiError("安全令牌缺失，请刷新页面后重试。", 0));
    }
    const { signal: reqSignal, ...rest } = opts;
    const combinedSignal =
      reqSignal && typeof AbortSignal !== "undefined" && typeof AbortSignal.any === "function"
        ? AbortSignal.any([signal, reqSignal])
        : reqSignal || signal;
    return apiFetch(ctx, `${apiBase}${path}`, { ...rest, signal: combinedSignal });
  }

  function rawFetch(path, opts = {}) {
    const headers = new Headers(opts.headers || {});
    if (ctx?.csrf?.header && ctx?.csrf?.token) {
      headers.set(ctx.csrf.header, ctx.csrf.token);
    }
    return fetch(`${apiBase}${path}`, {
      credentials: "same-origin",
      ...opts,
      headers,
      signal: opts.signal || signal,
    });
  }

  const root = node("div", "np-admin-page dbo-admin");
  const tabsBar = node("div", "dbo-tabs-bar");
  const tabs = node("nav", "np-tabs np-tabs--line");
  tabs.setAttribute("role", "tablist");
  tabs.setAttribute("aria-label", "DBO 数据库运维分区");

  const visibleSpecs = [
    ["overview", "", "概览与清理", true],
    ["settings", "/settings", "设置", false],
  ].filter(([, , , allowCleanup]) => canManage || allowCleanup);

  const tabDefs = [];
  const panels = {};
  const panelHost = node("div", "dbo-panels");

  for (const [key, suffix, label] of visibleSpecs) {
    const link = node("a", "np-tabs__item");
    link.id = `dbo-tab-${key}`;
    link.href = BASE_PATH + suffix;
    link.dataset.tab = key;
    link.dataset.enhanceNav = "false";
    link.setAttribute("role", "tab");
    link.setAttribute("aria-controls", `dbo-panel-${key}`);
    link.textContent = label;
    link.addEventListener(
      "click",
      (e) => {
        if (e.defaultPrevented || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || e.button !== 0) return;
        e.preventDefault();
        navigate(key, {}, true);
      },
      { signal }
    );
    tabs.append(link);

    const panel = node("div", "dbo-panel");
    panel.id = `dbo-panel-${key}`;
    panel.setAttribute("role", "tabpanel");
    panel.setAttribute("aria-labelledby", link.id);
    panel.hidden = true;
    panels[key] = panel;
    panelHost.append(panel);
    tabDefs.push({ key, suffix, el: link });
  }

  tabs.addEventListener(
    "keydown",
    (event) => {
      const idx = tabDefs.findIndex((d) => d.el === event.target);
      if (idx < 0) return;
      let next = idx;
      if (event.key === "ArrowRight") next = (idx + 1) % tabDefs.length;
      else if (event.key === "ArrowLeft") next = (idx - 1 + tabDefs.length) % tabDefs.length;
      else if (event.key === "Home") next = 0;
      else if (event.key === "End") next = tabDefs.length - 1;
      else return;
      event.preventDefault();
      navigate(tabDefs[next].key, {}, true);
      tabDefs[next].el.focus();
    },
    { signal }
  );

  tabsBar.append(tabs);
  if (canManage) {
    const openWbLink = node("a", "np-btn np-btn--primary np-btn--sm dbo-tabs-bar__cta", "打开数据库工作台 ↗");
    openWbLink.href = WORKBENCH_PATH;
    openWbLink.target = "_blank";
    openWbLink.rel = "noopener";
    openWbLink.dataset.enhanceNav = "false";
    tabsBar.append(openWbLink);
  }

  const noticeHost = node("div", "np-admin-status dbo-stack");
  noticeHost.setAttribute("aria-live", "polite");
  root.append(tabsBar, noticeHost, panelHost);
  el.replaceChildren(root);

  const sharedState = {
    engine: null,
    maintenanceActions: [],
    settings: null,
    scanStale: false,
  };

  let bootstrapPromise = null;
  function ensureBootstrapped() {
    if (sharedState.engine && (!canManage || sharedState.settings)) {
      return Promise.resolve(sharedState);
    }
    if (!bootstrapPromise) {
      bootstrapPromise = (async () => {
        const tasks = [req("/overview")];
        if (canManage) tasks.push(req("/settings"));
        const [ovRes, setRes] = await Promise.allSettled(tasks);
        if (ovRes.status === "fulfilled" && ovRes.value) {
          sharedState.engine = ovRes.value.stats?.engineName || "sqlite";
          sharedState.maintenanceActions = ovRes.value.maintenanceActions || [];
        }
        if (setRes && setRes.status === "fulfilled" && setRes.value) {
          sharedState.settings = setRes.value;
        }
        return sharedState;
      })().finally(() => {
        bootstrapPromise = null;
      });
    }
    return bootstrapPromise;
  }

  const clearNotice = () => noticeHost.replaceChildren();
  const showNotice = (msg, tone = "info", detail = "", actionEl = null) =>
    noticeHost.replaceChildren(inlineAlert(msg, tone, detail, actionEl));

  const app = {
    req,
    rawFetch,
    locale,
    canManage,
    userKey,
    signal,
    state: sharedState,
    ensureBootstrapped,
    markScanStale: () => {
      sharedState.scanStale = true;
    },
    showNotice,
    clearNotice,
    navigate,
    isDestroyed: () => destroyed,
  };

  const tabControllers = {
    overview: createOverviewTab(panels.overview, app),
  };
  if (canManage) {
    tabControllers.settings = createSettingsTab(panels.settings, app);
  }

  function navigate(tabKey, params = {}, push = true) {
    // 任何指向高级管理分区的跳转（如 tables/sql/search/transfer）统一在新标签页打开独立工作台
    if (tabKey === "tables" || tabKey === "sql" || tabKey === "search" || tabKey === "transfer") {
      if (!canManage) return;
      const url = workbenchUrl(tabKey === "tables" && !params.table ? { tab: "objects" } : { tab: tabKey, ...params });
      window.open(url, "_blank", "noopener");
      return;
    }

    const resolved = tabControllers[tabKey] ? tabKey : "overview";
    const def = tabDefs.find((d) => d.key === resolved) || tabDefs[0];
    clearNotice();

    for (const d of tabDefs) {
      const current = d.key === resolved;
      d.el.classList.toggle("is-current", current);
      d.el.setAttribute("aria-selected", current ? "true" : "false");
      if (current) d.el.setAttribute("aria-current", "page");
      else d.el.removeAttribute("aria-current");
      panels[d.key].hidden = !current;
    }

    if (push && typeof window !== "undefined" && window.history) {
      const url = BASE_PATH + def.suffix;
      if (window.location.pathname !== url) {
        window.history.pushState({ dboTab: resolved }, "", url);
      }
    }

    tabControllers[resolved]?.activate(params || {});
  }

  const syncFromLocation = (event) => {
    const loc = initialLocation(ctx);
    if (event && loc.pathname && !loc.pathname.startsWith(BASE_PATH)) {
      return;
    }
    if (event && typeof event.preventDefault === "function") {
      event.preventDefault();
    }
    const key = resolveTabFromPath(loc.pathname, canManage);
    navigate(key, {}, false);
  };

  window.addEventListener("np:app-popstate", syncFromLocation, { signal });
  ensureBootstrapped();
  syncFromLocation();

  return () => {
    destroyed = true;
    controller.abort();
    closeAllDialogs();
    for (const ctrl of Object.values(tabControllers)) {
      ctrl.dispose?.();
    }
    el.replaceChildren();
  };
}
