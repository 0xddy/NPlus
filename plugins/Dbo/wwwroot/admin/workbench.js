import { ApiError, apiFetch, pluginApi } from "@netpress/editor-sdk";
import { closeAllDialogs, openCreateTableDialog, openViewDialog } from "./dialogs.js";
import { createSearchTab } from "./search.js";
import {
  BASE_PATH,
  SEARCH_PATH,
  TABLES_PATH,
  TRANSFER_PATH,
  btn,
  errMessage,
  formatBytes,
  inlineAlert,
  node,
} from "./shared.js";
import { createSqlConsoleTab } from "./sql-console.js";
import { createTableWorkspace } from "./table-workspace.js";
import { createTablesTab } from "./tables.js";
import { createTransferTab } from "./transfer.js";
import { createWorkbenchTree } from "./workbench-tree.js";

const SIDEBAR_WIDTH_KEY = "np_dbo_wb_sidebar_width";

export default function mount(el, ctx) {
  const controller = new AbortController();
  const { signal } = controller;
  const apiBase = pluginApi(ctx, ctx.page);
  const locale = ctx?.locale || "zh-CN";
  const caps = new Set(ctx?.user?.capabilities || []);
  const canManage = caps.has("dbo:manage");
  const userKey = `${ctx?.user?.id || "0"}_${ctx?.user?.name || "admin"}`;
  let destroyed = false;

  if (!canManage) {
    el.replaceChildren(
      inlineAlert("无权访问独立数据库工作台（需要 dbo:manage 权限）。", "danger")
    );
    return () => {
      destroyed = true;
      controller.abort();
      el.replaceChildren();
    };
  }

  function req(path, opts = {}) {
    if (!apiBase) return Promise.reject(new ApiError("DBO 接口暂不可用。", 0));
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

  // 构建 100vw x 100vh 独立工作台骨架
  const wb = node("div", "dbo-wb");
  const savedWidth = Number(localStorage.getItem(SIDEBAR_WIDTH_KEY));
  if (Number.isFinite(savedWidth) && savedWidth >= 200 && savedWidth <= 480) {
    wb.style.setProperty("--dbo-sb-w", `${savedWidth}px`);
  }

  // 顶部工具栏
  const topbar = node("header", "dbo-wb__topbar");
  const topLeft = node("div", "dbo-wb__top-left");
  const brand = node("span", "dbo-wb__brand", "NP-DBO");
  const envPill = node("span", "dbo-wb__env-pill", "连接中...");
  topLeft.append(brand, envPill);

  const topCenter = node("nav", "dbo-wb__top-center");
  topCenter.setAttribute("aria-label", "工作台工具");
  const newSqlBtn = btn("+ 新建 SQL", "np-btn--primary np-btn--sm", () => openSqlTab(""));
  const objectsBtn = btn("数据表总览", "np-btn--sm", () => openObjectsTab());
  const searchBtn = btn("全库搜索", "np-btn--sm", () => openSearchTab());
  const transferBtn = btn("导入与导出", "np-btn--sm", () => openTransferTab());
  const newTableBtn = btn("+ 新建表", "np-btn--sm", openNewTableModal);
  const newViewBtn = btn("+ 新建视图", "np-btn--sm", openNewViewModal);
  topCenter.append(newSqlBtn, objectsBtn, searchBtn, transferBtn, node("span", "dbo-wb__divider"), newTableBtn, newViewBtn);

  const topRight = node("div", "dbo-wb__top-right");
  const refreshAllBtn = btn("刷新", "np-btn--sm", () => refreshHeaderAndTree());
  const backLink = node("a", "np-btn np-btn--sm", "返回 NetPress 后台");
  backLink.href = BASE_PATH;
  backLink.dataset.enhanceNav = "false";
  topRight.append(refreshAllBtn, backLink);
  topbar.append(topLeft, topCenter, topRight);

  // 主体双栏（对象浏览器 + 拖拽条 + 多标签工作区）
  const body = node("div", "dbo-wb__body");
  const sidebar = node("aside", "dbo-wb__sidebar");
  const resizer = node("div", "dbo-wb__resizer");
  const main = node("section", "dbo-wb__main");

  const tabBar = node("div", "dbo-wb__tabs");
  tabBar.setAttribute("role", "tablist");
  const addTabBtn = node("button", "dbo-wb__tab-add", "+");
  addTabBtn.type = "button";
  addTabBtn.title = "新建 SQL 查询标签";
  addTabBtn.addEventListener("click", () => openSqlTab(""));
  tabBar.append(addTabBtn);

  const noticeHost = node("div", "dbo-wb__notice");
  noticeHost.setAttribute("aria-live", "polite");
  const stage = node("div", "dbo-wb__stage");

  main.append(tabBar, noticeHost, stage);
  body.append(sidebar, resizer, main);
  wb.append(topbar, body);
  el.replaceChildren(wb);

  // 拖拽调整左侧对象浏览器宽度
  resizer.addEventListener(
    "pointerdown",
    (e) => {
      e.preventDefault();
      resizer.classList.add("is-dragging");
      const startX = e.clientX;
      const startW = sidebar.getBoundingClientRect().width;
      const onMove = (mv) => {
        const nextW = Math.max(200, Math.min(480, Math.round(startW + mv.clientX - startX)));
        wb.style.setProperty("--dbo-sb-w", `${nextW}px`);
      };
      const onUp = () => {
        resizer.classList.remove("is-dragging");
        const finalW = Math.round(sidebar.getBoundingClientRect().width);
        try {
          localStorage.setItem(SIDEBAR_WIDTH_KEY, String(finalW));
        } catch {
          // ignore storage quota
        }
        window.removeEventListener("pointermove", onMove);
        window.removeEventListener("pointerup", onUp);
      };
      window.addEventListener("pointermove", onMove);
      window.addEventListener("pointerup", onUp);
    },
    { signal }
  );

  // 共享应用上下文（复用原有 SQL/表/搜索/导入导出模块）
  const sharedState = {
    engine: null,
    maintenanceActions: [],
    settings: null,
    sqlCatalog: null,
  };

  let catalogPromise = null;
  function getSqlCatalog(force = false) {
    if (!force && sharedState.sqlCatalog) {
      return Promise.resolve(sharedState.sqlCatalog);
    }
    if (!catalogPromise) {
      catalogPromise = req("/sql/catalog")
        .then((cat) => {
          sharedState.sqlCatalog = cat;
          for (const t of tabs) {
            if (t.kind === "sql") t.controller?.refreshHighlight?.();
          }
          return cat;
        })
        .finally(() => {
          catalogPromise = null;
        });
    }
    return catalogPromise;
  }

  let bootstrapPromise = null;
  function ensureBootstrapped(forceOverview = false) {
    if (!forceOverview && sharedState.engine && sharedState.settings) {
      return Promise.resolve(sharedState);
    }
    if (!bootstrapPromise) {
      bootstrapPromise = (async () => {
        const [ovRes, setRes] = await Promise.allSettled([req("/overview"), req("/settings")]);
        if (ovRes.status === "fulfilled" && ovRes.value) {
          const ov = ovRes.value;
          sharedState.engine = ov.stats?.engineName || "sqlite";
          sharedState.maintenanceActions = ov.maintenanceActions || [];
          const st = ov.stats || {};
          const parts = [`${st.engineLabel || st.engineName || "DB"} ${st.version || ""}`.trim()];
          if (st.databaseName) parts.push(st.databaseName);
          if (st.totalBytes !== null && st.totalBytes !== undefined) parts.push(formatBytes(st.totalBytes));
          envPill.textContent = parts.join(" · ");
        } else {
          envPill.textContent = "状态读取失败";
        }
        if (setRes.status === "fulfilled" && setRes.value) {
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
  const showNotice = (msg, tone = "info", detail = "", actionEl = null) => {
    const closeBtn = btn("×", "np-btn--sm", () => clearNotice());
    closeBtn.setAttribute("aria-label", "关闭提示");
    const rightWrap = node("div", "dbo-row");
    if (actionEl) rightWrap.append(actionEl);
    if (tone === "danger") {
      const copyBtn = btn("复制", "np-btn--sm", async () => {
        try {
          await navigator.clipboard?.writeText([msg, detail].filter(Boolean).join("\n"));
          copyBtn.textContent = "已复制";
          setTimeout(() => (copyBtn.textContent = "复制"), 1400);
        } catch {
          // ignore clipboard error
        }
      });
      rightWrap.append(copyBtn);
    }
    rightWrap.append(closeBtn);
    noticeHost.replaceChildren(inlineAlert(msg, tone, detail, rightWrap));
  };

  // 多标签管理器
  const tabs = [];
  let activeTabId = null;
  let sqlCounter = 0;

  const wbApp = {
    req,
    rawFetch,
    locale,
    canManage,
    userKey,
    signal,
    state: sharedState,
    ensureBootstrapped,
    getSqlCatalog,
    showNotice,
    clearNotice,
    isDestroyed: () => destroyed,
    refreshTree: () => {
      getSqlCatalog(true).catch(() => {});
      return tree.refresh();
    },
    insertIntoActiveSql: (text) => insertIntoActiveSql(text),
    renameTableTab: (oldName, newName) => renameTableTab(oldName, newName),
    navigate: (tabKey, params = {}) => {
      if (tabKey === "sql") {
        openSqlTab(params.prefillSql || "");
      } else if (tabKey === "tables") {
        if (params.table) openTableTab(params.table, params);
        else openObjectsTab();
      } else if (tabKey === "search") {
        openSearchTab();
      } else if (tabKey === "transfer") {
        openTransferTab();
      } else if (tabKey === "settings" || tabKey === "overview") {
        window.location.href = tabKey === "settings" ? `${BASE_PATH}/settings` : BASE_PATH;
      }
    },
  };

  const tree = createWorkbenchTree(sidebar, wbApp, {
    onOpenTable: (name, params) => openTableTab(name, params),
    onOpenSqlWith: (sql) => openSqlTab(sql),
  });

  const tabCtxMenu = node("div", "dbo-ctx-menu");
  tabCtxMenu.hidden = true;
  tabCtxMenu.setAttribute("role", "menu");
  document.body.append(tabCtxMenu);

  const closeTabCtxMenu = () => {
    tabCtxMenu.hidden = true;
  };

  document.addEventListener(
    "mousedown",
    (e) => {
      if (!tabCtxMenu.hidden && !tabCtxMenu.contains(e.target)) closeTabCtxMenu();
    },
    { signal }
  );
  document.addEventListener(
    "keydown",
    (e) => {
      if (e.key === "Escape" && !tabCtxMenu.hidden) closeTabCtxMenu();
    },
    { signal }
  );
  window.addEventListener("resize", closeTabCtxMenu, { signal });
  window.addEventListener("blur", closeTabCtxMenu, { signal });

  function closeTabsBatch(predicate, preferredActiveId = null) {
    closeTabCtxMenu();
    const kept = [];
    const removed = [];
    tabs.forEach((t, i) => {
      if (predicate(t, i)) removed.push(t);
      else kept.push(t);
    });
    if (!removed.length) return;
    for (const r of removed) {
      r.controller?.dispose?.();
      r.panel.remove();
    }
    tabs.splice(0, tabs.length, ...kept);
    if (!tabs.length) {
      openSqlTab("");
      return;
    }
    if (preferredActiveId && tabs.some((t) => t.id === preferredActiveId)) {
      activateTab(preferredActiveId);
    } else if (!tabs.some((t) => t.id === activeTabId)) {
      activateTab(tabs[tabs.length - 1].id);
    } else {
      renderTabBar();
    }
  }

  function openTabContextMenu(tab, clientX, clientY) {
    const idx = tabs.findIndex((t) => t.id === tab.id);
    if (idx < 0) return;
    const makeItem = (label, disabled, onClick) => {
      const item = node("button", "dbo-ctx-menu__item", label);
      item.type = "button";
      item.setAttribute("role", "menuitem");
      item.disabled = disabled;
      item.addEventListener("click", () => {
        closeTabCtxMenu();
        onClick();
      });
      return item;
    };
    const sep = node("div", "dbo-ctx-menu__sep");
    tabCtxMenu.replaceChildren(
      makeItem("关闭当前标签", false, () => closeTab(tab.id)),
      makeItem("关闭其他标签", tabs.length <= 1, () => closeTabsBatch((t) => t.id !== tab.id, tab.id)),
      makeItem("关闭左侧全部", idx <= 0, () => closeTabsBatch((_, i) => i < idx, tab.id)),
      makeItem("关闭右侧全部", idx >= tabs.length - 1, () => closeTabsBatch((_, i) => i > idx, tab.id)),
      sep,
      makeItem("关闭全部标签", false, () => closeTabsBatch(() => true))
    );
    tabCtxMenu.hidden = false;
    const mw = tabCtxMenu.offsetWidth || 168;
    const mh = tabCtxMenu.offsetHeight || 190;
    const left = Math.max(8, Math.min(window.innerWidth - mw - 8, Math.round(clientX)));
    const top = Math.max(8, Math.min(window.innerHeight - mh - 8, Math.round(clientY)));
    tabCtxMenu.style.left = `${left}px`;
    tabCtxMenu.style.top = `${top}px`;
  }

  function renderTabBar() {
    const frag = document.createDocumentFragment();
    for (const t of tabs) {
      const tabEl = node("div", t.id === activeTabId ? "dbo-wb__tab is-active" : "dbo-wb__tab");
      tabEl.setAttribute("role", "tab");
      tabEl.setAttribute("aria-selected", t.id === activeTabId ? "true" : "false");
      tabEl.title = t.title;

      const tagEl = node("span", "dbo-wb__tab-tag", t.tag);
      const titleEl = node("span", "dbo-wb__tab-title", t.title);
      const closeBtn = node("button", "dbo-wb__tab-close", "×");
      closeBtn.type = "button";
      closeBtn.setAttribute("aria-label", `关闭 ${t.title}`);
      closeBtn.addEventListener("click", (e) => {
        e.stopPropagation();
        closeTab(t.id);
      });

      tabEl.addEventListener("click", () => activateTab(t.id));
      tabEl.addEventListener("auxclick", (e) => {
        if (e.button === 1) {
          e.preventDefault();
          closeTab(t.id);
        }
      });
      tabEl.addEventListener("contextmenu", (e) => {
        e.preventDefault();
        e.stopPropagation();
        openTabContextMenu(t, e.clientX, e.clientY);
      });

      tabEl.append(tagEl, titleEl, closeBtn);
      frag.append(tabEl);
    }
    frag.append(addTabBtn);
    tabBar.replaceChildren(frag);
  }

  function createTab({ id, kind, tag, title, tableName = null, mountFn }) {
    const panel = node("div", "dbo-wb__panel");
    panel.hidden = true;
    stage.append(panel);
    const controllerObj = mountFn(panel);
    const entry = { id, kind, tag, title, tableName, panel, controller: controllerObj };
    tabs.push(entry);
    return entry;
  }

  function activateTab(id) {
    const target = tabs.find((t) => t.id === id);
    if (!target) return;
    activeTabId = id;
    clearNotice();
    for (const t of tabs) {
      t.panel.hidden = t.id !== id;
    }
    tree.setActiveTable(target.kind === "table" ? target.tableName : "");
    renderTabBar();
  }

  function closeTab(id) {
    const idx = tabs.findIndex((t) => t.id === id);
    if (idx < 0) return;
    const [removed] = tabs.splice(idx, 1);
    removed.controller?.dispose?.();
    removed.panel.remove();

    if (tabs.length === 0) {
      openSqlTab("");
      return;
    }
    if (activeTabId === id) {
      const next = tabs[Math.min(idx, tabs.length - 1)];
      activateTab(next.id);
    } else {
      renderTabBar();
    }
  }

  function openSqlTab(prefillSql = "") {
    sqlCounter++;
    const id = `sql-${sqlCounter}`;
    const entry = createTab({
      id,
      kind: "sql",
      tag: "SQL",
      title: `SQL #${sqlCounter}`,
      mountFn: (panel) => createSqlConsoleTab(panel, wbApp, { hideSchemaSidebar: true }),
    });
    activateTab(entry.id);
    entry.controller.activate(prefillSql ? { prefillSql } : {});
    entry.controller.focusEditor?.();
    return entry;
  }

  function openTableTab(tableName, params = {}) {
    const existing = tabs.find((t) => t.kind === "table" && t.tableName === tableName);
    if (existing) {
      activateTab(existing.id);
      if (params.q !== undefined || params.mode !== undefined) {
        existing.controller.open(tableName, params);
      } else if (params.view) {
        existing.controller.switchSubView(params.view);
      }
      return existing;
    }

    const id = `table:${tableName}`;
    const entry = createTab({
      id,
      kind: "table",
      tag: "表",
      title: tableName,
      tableName,
      mountFn: (panel) =>
        createTableWorkspace(panel, wbApp, {
          hideBackButton: true,
          onBack: () => closeTab(id),
          onTableChanged: () => tree.refresh(),
        }),
    });
    activateTab(entry.id);
    entry.controller.open(tableName, params);
    return entry;
  }

  function openObjectsTab() {
    const existing = tabs.find((t) => t.kind === "objects");
    if (existing) {
      activateTab(existing.id);
      existing.controller.activate({});
      return existing;
    }
    const entry = createTab({
      id: "objects",
      kind: "objects",
      tag: "对象",
      title: "数据表总览",
      mountFn: (panel) => createTablesTab(panel, wbApp, { onOpenTable: (name, p) => openTableTab(name, p) }),
    });
    activateTab(entry.id);
    entry.controller.activate({});
    return entry;
  }

  function openSearchTab() {
    const existing = tabs.find((t) => t.kind === "search");
    if (existing) {
      activateTab(existing.id);
      existing.controller.activate({});
      return existing;
    }
    const entry = createTab({
      id: "search",
      kind: "search",
      tag: "搜索",
      title: "全库搜索",
      mountFn: (panel) => createSearchTab(panel, wbApp),
    });
    activateTab(entry.id);
    entry.controller.activate({});
    return entry;
  }

  function openTransferTab() {
    const existing = tabs.find((t) => t.kind === "transfer");
    if (existing) {
      activateTab(existing.id);
      existing.controller.activate({});
      return existing;
    }
    const entry = createTab({
      id: "transfer",
      kind: "transfer",
      tag: "传",
      title: "导入与导出",
      mountFn: (panel) => createTransferTab(panel, wbApp),
    });
    activateTab(entry.id);
    entry.controller.activate({});
    return entry;
  }

  function renameTableTab(oldName, newName) {
    const tab = tabs.find((t) => t.kind === "table" && t.tableName === oldName);
    if (!tab) return;
    tab.id = `table:${newName}`;
    tab.tableName = newName;
    tab.title = newName;
    activeTabId = tab.id;
    renderTabBar();
    tree.setActiveTable(newName);
    tab.controller.open(newName, { view: "ops" });
  }

  function insertIntoActiveSql(text) {
    let target = tabs.find((t) => t.id === activeTabId && t.kind === "sql");
    if (!target) {
      target = [...tabs].reverse().find((t) => t.kind === "sql");
      if (target) activateTab(target.id);
      else target = openSqlTab("");
    }
    target.controller.insertText?.(text);
  }

  async function openNewTableModal() {
    await ensureBootstrapped();
    openCreateTableDialog({
      engine: sharedState.engine || "sqlite",
      onPreview: (payload) => req("/tables", { method: "POST", body: payload }),
      onSubmit: async (payload) => {
        await req("/tables", { method: "POST", body: payload });
        showNotice(`数据表 ${payload.tableName} 创建成功。`, "success");
        tree.refresh();
        openTableTab(payload.tableName, { view: "schema" });
      },
    });
  }

  function openNewViewModal() {
    openViewDialog({
      existingView: null,
      onSubmit: async (payload) => {
        await req("/views", { method: "POST", body: payload });
        showNotice(`视图 ${payload.viewName} 已创建。`, "success");
        tree.refresh();
      },
    });
  }

  async function refreshHeaderAndTree() {
    await Promise.allSettled([ensureBootstrapped(true), tree.refresh(), getSqlCatalog(true)]);
  }

  // 根据进入 URL 与查询参数打开初始标签页
  const locPath = (window.location.pathname || "").replace(/\/+$/, "");
  const qs = new URLSearchParams(window.location.search || "");
  const initialTabParam = qs.get("tab") || "";
  const initialTable = qs.get("table") || "";

  ensureBootstrapped();
  tree.refresh();
  getSqlCatalog().catch(() => {});

  if (initialTable) {
    openTableTab(initialTable, {
      view: qs.get("view") || "data",
      q: qs.get("q") || "",
      mode: qs.get("mode") || "contains",
    });
  } else if (locPath === TABLES_PATH || initialTabParam === "objects" || initialTabParam === "tables") {
    openObjectsTab();
  } else if (locPath === SEARCH_PATH || initialTabParam === "search") {
    openSearchTab();
  } else if (locPath === TRANSFER_PATH || initialTabParam === "transfer") {
    openTransferTab();
  } else {
    openSqlTab("");
  }

  return () => {
    destroyed = true;
    controller.abort();
    tabCtxMenu.remove();
    closeAllDialogs();
    for (const t of tabs) {
      t.controller?.dispose?.();
    }
    el.replaceChildren();
  };
}
