import { ApiError, apiFetch, pluginApi } from "@netpress/editor-sdk";
import { BASE_PATH, BUCKET_PATH, OBJECTS_PATH, SETTINGS_PATH, closeAllDialogs, inlineAlert, node } from "./shared.js";
import { createOverviewTab } from "./overview.js";
import { createObjectsTab } from "./objects.js";
import { createBucketTab } from "./bucket.js";
import { createSettingsTab } from "./settings.js";

function resolveTabFromPath(pathname) {
  const clean = (pathname || BASE_PATH).split(/[?#]/)[0].replace(/\/+$/, "");
  if (clean === OBJECTS_PATH) return "objects";
  if (clean === BUCKET_PATH) return "bucket";
  if (clean === SETTINGS_PATH) return "settings";
  return "overview";
}

function initialPathname(ctx) {
  const loc = typeof window !== "undefined" ? window.location?.pathname : "";
  if (loc && loc.startsWith(BASE_PATH)) return loc;
  return ctx?.page?.url || loc || BASE_PATH;
}

export default function mount(el, ctx) {
  const controller = new AbortController();
  const { signal } = controller;
  const apiBase = pluginApi(ctx, ctx.page);
  const locale = ctx?.locale || "zh-CN";
  const caps = new Set(ctx?.user?.capabilities || []);
  const canManage = caps.has("cloud-media:manage");
  let destroyed = false;

  function req(path, opts = {}) {
    if (!apiBase) {
      return Promise.reject(new ApiError("云存储接口暂不可用。", 0));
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

  const root = node("div", "np-admin-page cm-admin");
  const tabs = node("nav", "np-tabs np-tabs--line");
  tabs.setAttribute("role", "tablist");
  tabs.setAttribute("aria-label", "云存储分区");

  const tabSpecs = [
    ["overview", "", "概览与同步"],
    ["objects", "/objects", "同步文件"],
    ["bucket", "/bucket", "云端桶导入"],
    ["settings", "/settings", "存储与交付设置"],
  ];

  const tabDefs = [];
  const panels = {};
  const panelHost = node("div", "cm-panels");
  let objectsCountEl = null;

  for (const [key, suffix, label] of tabSpecs) {
    const link = node("a", "np-tabs__item");
    link.id = `cm-tab-${key}`;
    link.href = BASE_PATH + suffix;
    link.dataset.tab = key;
    link.dataset.enhanceNav = "false";
    link.setAttribute("role", "tab");
    link.setAttribute("aria-controls", `cm-panel-${key}`);
    link.append(document.createTextNode(label));
    if (key === "objects") {
      objectsCountEl = node("span", "np-tabs__count");
      objectsCountEl.hidden = true;
      link.append(objectsCountEl);
    }
    link.addEventListener(
      "click",
      (e) => {
        if (e.defaultPrevented || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || e.button !== 0) return;
        e.preventDefault();
        navigate(key, true);
      },
      { signal }
    );
    tabs.append(link);

    const panel = node("div", "cm-panel");
    panel.id = `cm-panel-${key}`;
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
      const target = tabDefs[next];
      navigate(target.key, true);
      target.el.focus();
    },
    { signal }
  );

  const noticeHost = node("div", "np-admin-status cm-stack");
  noticeHost.setAttribute("aria-live", "polite");
  root.append(tabs, noticeHost, panelHost);
  el.replaceChildren(root);

  let activeTab = resolveTabFromPath(initialPathname(ctx));
  const objState = { filter: "all", search: "", page: 1, pageSize: 20 };

  const clearNotice = () => noticeHost.replaceChildren();
  const showNotice = (msg, tone = "info", detail = "", actionEl = null) =>
    noticeHost.replaceChildren(inlineAlert(msg, tone, detail, actionEl));

  const updateObjectsTabCount = (count) => {
    if (!objectsCountEl) return;
    if (count > 0) {
      objectsCountEl.textContent = String(count);
      objectsCountEl.hidden = false;
    } else {
      objectsCountEl.hidden = true;
    }
  };

  const openObjectsWithFilter = (filter) => {
    objState.filter = filter || "all";
    objState.search = "";
    objState.page = 1;
    navigate("objects", true);
  };

  const tabControllers = {
    overview: createOverviewTab({
      container: panels.overview,
      root,
      req,
      locale,
      canManage,
      isDestroyed: () => destroyed,
      isActiveTab: () => activeTab === "overview",
      showNotice,
      navigate,
      openObjectsWithFilter,
      updateObjectsTabCount,
      onDataChanged: () => tabControllers.bucket.markDirty(),
    }),
    objects: createObjectsTab({
      container: panels.objects,
      root,
      apiBase,
      req,
      locale,
      canManage,
      objState,
      isDestroyed: () => destroyed,
      showNotice,
      updateObjectsTabCount,
      onDataChanged: () => tabControllers.bucket.markDirty(),
    }),
    bucket: createBucketTab({
      container: panels.bucket,
      root,
      apiBase,
      req,
      locale,
      canManage,
      isDestroyed: () => destroyed,
      showNotice,
      navigate,
    }),
    settings: createSettingsTab({
      container: panels.settings,
      req,
      locale,
      canManage,
      isDestroyed: () => destroyed,
      clearNotice,
      showNotice,
      navigate,
      onSettingsSaved: () => tabControllers.bucket.reset(),
    }),
  };

  function syncTabs() {
    for (const { key, el: tabEl } of tabDefs) {
      const selected = key === activeTab;
      tabEl.classList.toggle("is-current", selected);
      tabEl.setAttribute("aria-selected", selected ? "true" : "false");
      tabEl.tabIndex = selected ? 0 : -1;
      if (selected) tabEl.setAttribute("aria-current", "page");
      else tabEl.removeAttribute("aria-current");
      panels[key].hidden = !selected;
    }
  }

  function navigate(nextTab, pushHistory = true) {
    const def = tabDefs.find((d) => d.key === nextTab);
    if (!def) return;
    if (activeTab === nextTab) return;
    tabControllers.overview.clearPoll();
    activeTab = nextTab;
    clearNotice();
    if (pushHistory && typeof window !== "undefined" && window.history?.pushState) {
      const target = BASE_PATH + def.suffix;
      if ((window.location?.pathname || "").replace(/\/+$/, "") !== target) {
        window.history.pushState({ npCloudMediaTab: nextTab }, "", target);
      }
    }
    syncTabs();
    tabControllers[activeTab]?.load();
  }

  if (typeof window !== "undefined") {
    window.addEventListener(
      "np:app-popstate",
      (event) => {
        if (signal.aborted || !root.isConnected) return;
        const normalized = (window.location?.pathname || "").replace(/\/+$/, "");
        const matched = tabDefs.find((d) => BASE_PATH + d.suffix === normalized);
        if (!matched) return;
        event.preventDefault();
        navigate(matched.key, false);
      },
      { signal }
    );
  }

  syncTabs();
  tabControllers[activeTab]?.load();

  return () => {
    destroyed = true;
    closeAllDialogs();
    tabControllers.overview.clearPoll();
    controller.abort();
  };
}
