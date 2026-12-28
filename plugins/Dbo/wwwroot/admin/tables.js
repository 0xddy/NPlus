import { openCellViewerDialog, openConfirmDialog, openCreateTableDialog, openViewDialog } from "./dialogs.js";
import {
  OWNERSHIP_META,
  badge,
  btn,
  errMessage,
  formatBytes,
  formatNumber,
  node,
  renderEmptyRow,
  renderSkelRows,
  triggerDownload,
} from "./shared.js";
import { createTableWorkspace } from "./table-workspace.js";

export function createTablesTab(panel, app, opts = {}) {
  const onOpenTable = typeof opts.onOpenTable === "function" ? opts.onOpenTable : null;
  let seq = 0;
  let kind = "tables";
  let ownership = "all";
  let search = "";
  let sort = "name";
  let currentData = null;
  const selectedTables = new Set();

  const listView = node("div", "dbo-stack");
  const workspaceHost = node("div", "dbo-stack");
  workspaceHost.hidden = true;
  panel.append(listView, workspaceHost);

  const workspace = createTableWorkspace(workspaceHost, app, {
    onBack: () => {
      workspaceHost.hidden = true;
      listView.hidden = false;
      // app.navigate("tables", {}, true) 会触发 activate({}) 刷新对象列表，避免重复请求
      app.navigate("tables", {}, true);
    },
    onTableChanged: () => loadObjects(),
  });

  // 卡片壳（固定框架）
  const card = node("section", "np-card");
  const head = node("div", "np-card__head");
  const headRow = node("div", "dbo-row dbo-row--between");

  const kindTabs = node("div", "dbo-row");
  const kindBtns = {};
  for (const [k, lbl] of [
    ["tables", "数据表"],
    ["views", "视图"],
    ["triggers", "触发器"],
  ]) {
    const b = btn(lbl, k === "tables" ? "np-btn--primary np-btn--sm" : "np-btn--sm", () => {
      kind = k;
      selectedTables.clear();
      syncKindUi();
      loadObjects();
    });
    kindBtns[k] = b;
    kindTabs.append(b);
  }

  const headActions = node("div", "dbo-head-actions");
  const batchExportBtn = btn("导出选中 SQL", "", exportSelectedTables);
  batchExportBtn.hidden = true;
  const createBtn = btn("新建数据表", "np-btn--primary", openCreateModal);
  const refreshBtn = btn("刷新", "", () => loadObjects());
  headActions.append(batchExportBtn, createBtn, refreshBtn);
  headRow.append(kindTabs, headActions);
  head.append(headRow);

  const toolbarWrap = node("div", "np-card__body");
  toolbarWrap.style.paddingBottom = "0";
  const toolbar = node("div", "dbo-toolbar");

  const ownerSel = node("select", "np-select");
  for (const [v, lbl] of [
    ["all", "全部归属"],
    ["core", "NetPress 核心表"],
    ["plugins", "全部插件表"],
    ["plugin_active", "活跃插件表"],
    ["plugin_disabled", "已停用插件表"],
    ["plugin_suspected_orphan", "疑似残留表"],
    ["system", "系统内部表"],
    ["custom", "自定义表"],
  ]) {
    const opt = document.createElement("option");
    opt.value = v;
    opt.textContent = lbl;
    ownerSel.append(opt);
  }

  const sortSel = node("select", "np-select");
  for (const [v, lbl] of [
    ["name", "按表名排序"],
    ["rows_desc", "按行数降序"],
    ["size_desc", "按体积降序"],
  ]) {
    const opt = document.createElement("option");
    opt.value = v;
    opt.textContent = lbl;
    sortSel.append(opt);
  }

  const searchInput = node("input", "np-input dbo-toolbar__search");
  searchInput.type = "search";
  searchInput.placeholder = "搜索对象名称或归属插件...";
  const filterBtn = btn("筛选", "", () => {
    search = searchInput.value.trim();
    loadObjects();
  });

  ownerSel.addEventListener("change", () => {
    ownership = ownerSel.value;
    loadObjects();
  });
  sortSel.addEventListener("change", () => {
    sort = sortSel.value;
    loadObjects();
  });
  searchInput.addEventListener("keydown", (e) => {
    if (e.key === "Enter") {
      search = searchInput.value.trim();
      loadObjects();
    }
  });

  toolbar.append(ownerSel, sortSel, searchInput, filterBtn);
  toolbarWrap.append(toolbar);

  const body = node("div", "np-card__body np-card__body--flush");
  const tableWrap = node("div", "np-table-wrap");
  const tableEl = node("table", "np-table np-table--middle");
  const thead = document.createElement("thead");
  const tbody = document.createElement("tbody");
  tableEl.append(thead, tbody);
  tableWrap.append(tableEl);
  body.append(tableWrap);

  const foot = node("div", "dbo-pager");
  const footInfo = node("span", "dbo-muted", "正在读取数据库对象...");
  foot.append(footInfo);

  card.append(head, toolbarWrap, body, foot);
  listView.append(card);

  function syncKindUi() {
    for (const [k, b] of Object.entries(kindBtns)) {
      b.className = k === kind ? "np-btn np-btn--primary np-btn--sm" : "np-btn np-btn--sm";
    }
    const isTables = kind === "tables";
    ownerSel.hidden = !isTables;
    sortSel.hidden = !isTables;
    createBtn.hidden = kind === "triggers";
    createBtn.textContent = kind === "views" ? "新建视图" : "新建数据表";
    updateBatchUi();
    renderTableHeader();
  }

  function updateBatchUi() {
    batchExportBtn.hidden = kind !== "tables" || selectedTables.size === 0;
    batchExportBtn.textContent = `导出选中 SQL（${selectedTables.size}）`;
  }

  function renderTableHeader() {
    const tr = document.createElement("tr");
    if (kind === "tables") {
      const thChk = node("th", "np-col-check");
      const allChk = document.createElement("input");
      allChk.type = "checkbox";
      allChk.setAttribute("aria-label", "全选数据表");
      allChk.addEventListener("change", () => {
        selectedTables.clear();
        if (allChk.checked && currentData?.tables) {
          for (const t of currentData.tables) {
            if (t.kind !== "shadow") selectedTables.add(t.name);
          }
        }
        updateBatchUi();
        renderRows();
      });
      thChk.append(allChk);
      tr.append(
        thChk,
        node("th", "", "表名"),
        node("th", "dbo-nowrap", "归属"),
        node("th", "dbo-nowrap", "行数"),
        node("th", "dbo-nowrap", "体积"),
        node("th", "dbo-nowrap", "状态 / 额外信息"),
        node("th", "dbo-col-actions", "操作")
      );
    } else if (kind === "views") {
      tr.append(node("th", "", "视图名"), node("th", "", "定义摘要"), node("th", "dbo-col-actions", "操作"));
    } else {
      tr.append(node("th", "", "触发器名"), node("th", "dbo-nowrap", "所属表"), node("th", "dbo-nowrap", "时机 / 事件"), node("th", "dbo-col-actions", "操作"));
    }
    thead.replaceChildren(tr);
  }

  function openTargetTable(name, params = {}) {
    if (onOpenTable) {
      onOpenTable(name, params);
    } else {
      app.navigate("tables", { table: name, ...params }, true);
    }
  }

  function openTableWorkspace(tableName, extraParams = {}) {
    listView.hidden = true;
    workspaceHost.hidden = false;
    workspace.open(tableName, extraParams);
  }

  function renderRows() {
    if (!currentData) return;
    if (kind === "tables") {
      const list = currentData.tables || [];
      footInfo.textContent = `共 ${list.length} 张数据表`;
      if (list.length === 0) {
        renderEmptyRow(tbody, 7, "未匹配到数据表。");
        return;
      }
      const frag = document.createDocumentFragment();
      for (const t of list) {
        const tr = document.createElement("tr");
        const tdChk = node("td", "np-col-check");
        const chk = document.createElement("input");
        chk.type = "checkbox";
        chk.checked = selectedTables.has(t.name);
        chk.disabled = t.kind === "shadow";
        chk.addEventListener("change", () => {
          if (chk.checked) selectedTables.add(t.name);
          else selectedTables.delete(t.name);
          updateBatchUi();
        });
        tdChk.append(chk);

        const tdName = document.createElement("td");
        const linkBtn = node("button", "dbo-link-btn dbo-mono", t.name);
        linkBtn.type = "button";
        linkBtn.addEventListener("click", () => {
          openTargetTable(t.name, { view: "data" });
        });
        tdName.append(linkBtn);
        if (t.kind !== "table") {
          tdName.append(document.createTextNode(" "), badge(t.kind, ""));
        }

        const tdOwn = node("td", "dbo-nowrap");
        const meta = OWNERSHIP_META[t.ownership] || { label: t.ownership, tone: "" };
        tdOwn.append(badge(t.ownerLabel && t.ownership.startsWith("plugin") ? `${meta.label}: ${t.ownerLabel}` : meta.label, meta.tone));

        const tdRows = node("td", "dbo-num dbo-nowrap", t.rowCount === null ? "—" : `${t.isRowCountExact ? "" : "~"}${formatNumber(t.rowCount)}`);
        const totalSize = t.dataBytes === null && t.indexBytes === null ? null : (t.dataBytes || 0) + (t.indexBytes || 0);
        const tdSize = node("td", "dbo-num dbo-nowrap", formatBytes(totalSize));

        const tdExtra = node("td", "dbo-nowrap dbo-muted");
        const extraParts = [];
        if (!t.hasPrimaryKey) extraParts.push("无主键");
        if (t.extraLabel) extraParts.push(t.extraLabel);
        tdExtra.textContent = extraParts.length ? extraParts.join(" · ") : "正常";

        const tdAct = node("td", "dbo-col-actions");
        const actRow = node("div", "dbo-actions");
        actRow.append(
          btn("浏览", "np-btn--sm", () => openTargetTable(t.name, { view: "data" })),
          btn("结构", "np-btn--sm", () => openTargetTable(t.name, { view: "schema" })),
          btn("导出", "np-btn--sm", () => exportSingleTable(t.name))
        );
        tdAct.append(actRow);

        tr.append(tdChk, tdName, tdOwn, tdRows, tdSize, tdExtra, tdAct);
        frag.append(tr);
      }
      tbody.replaceChildren(frag);
      return;
    }

    if (kind === "views") {
      const views = currentData.views || [];
      footInfo.textContent = `共 ${views.length} 个视图`;
      if (views.length === 0) {
        renderEmptyRow(tbody, 3, "当前数据库暂无视图。", btn("新建视图", "np-btn--sm np-btn--primary", openCreateModal));
        return;
      }
      const frag = document.createDocumentFragment();
      for (const v of views) {
        const tr = document.createElement("tr");
        const tdName = document.createElement("td");
        const lb = node("button", "dbo-link-btn dbo-mono", v.name);
        lb.type = "button";
        lb.addEventListener("click", () => openTargetTable(v.name, { view: "data" }));
        tdName.append(lb);

        const defPreview = node("td", "dbo-mono dbo-cell-preview", v.definition || "");
        defPreview.addEventListener("click", () => openCellViewerDialog({ title: `视图定义 · ${v.name}`, value: v.definition }));

        const tdAct = node("td", "dbo-col-actions");
        const actRow = node("div", "dbo-actions");
        actRow.append(
          btn("浏览", "np-btn--sm", () => openTargetTable(v.name, { view: "data" })),
          btn("编辑", "np-btn--sm", () =>
            openViewDialog({
              existingView: v,
              onSubmit: async (payload) => {
                await app.req("/views", { method: "POST", body: payload });
                app.showNotice(`视图 ${v.name} 已更新。`, "success");
                app.refreshTree?.();
                loadObjects();
              },
            })
          ),
          btn("删除", "np-btn--sm np-btn--danger", async () => {
            const ok = await openConfirmDialog({ title: `删除视图 · ${v.name}`, message: `确认删除视图 ${v.name}？`, danger: true });
            if (!ok) return;
            try {
              await app.req(`/views/${encodeURIComponent(v.name)}`, { method: "DELETE" });
              app.showNotice(`已删除视图 ${v.name}。`, "success");
              app.refreshTree?.();
              loadObjects();
            } catch (e) {
              app.showNotice(errMessage(e), "danger");
            }
          })
        );
        tdAct.append(actRow);
        tr.append(tdName, defPreview, tdAct);
        frag.append(tr);
      }
      tbody.replaceChildren(frag);
      return;
    }

    const triggers = currentData.triggers || [];
    footInfo.textContent = `共 ${triggers.length} 个触发器`;
    if (triggers.length === 0) {
      renderEmptyRow(tbody, 4, "当前数据库暂无用户触发器。");
      return;
    }
    const frag = document.createDocumentFragment();
    for (const trItem of triggers) {
      const tr = document.createElement("tr");
      const tdAct = node("td", "dbo-col-actions");
      const actRow = node("div", "dbo-actions");
      actRow.append(
        btn("查看定义", "np-btn--sm", () => openCellViewerDialog({ title: `触发器 · ${trItem.name}`, value: trItem.definition })),
        btn("删除", "np-btn--sm np-btn--danger", async () => {
          const ok = await openConfirmDialog({
            title: `删除触发器 · ${trItem.name}`,
            message: `确认删除表 ${trItem.tableName} 上的触发器 ${trItem.name}？（注：删除 FTS 同步触发器会影响站内全文检索同步）`,
            danger: true,
          });
          if (!ok) return;
          try {
            await app.req(`/tables/${encodeURIComponent(trItem.tableName)}/triggers/${encodeURIComponent(trItem.name)}`, { method: "DELETE" });
            app.showNotice(`已删除触发器 ${trItem.name}。`, "success");
            app.refreshTree?.();
            loadObjects();
          } catch (e) {
            app.showNotice(errMessage(e), "danger");
          }
        })
      );
      tdAct.append(actRow);
      tr.append(
        node("td", "dbo-mono", trItem.name),
        node("td", "dbo-mono dbo-nowrap", trItem.tableName),
        node("td", "dbo-nowrap dbo-muted", `${trItem.timing} ${trItem.event}`.trim() || "—"),
        tdAct
      );
      frag.append(tr);
    }
    tbody.replaceChildren(frag);
  }

  async function loadObjects() {
    const mySeq = ++seq;
    const cols = kind === "tables" ? 7 : kind === "views" ? 3 : 4;
    renderTableHeader();
    renderSkelRows(tbody, cols, 5);
    footInfo.textContent = "正在加载对象列表...";
    try {
      const qs = new URLSearchParams({ kind, ownership, search, sort });
      const data = await app.req(`/objects?${qs.toString()}`);
      if (mySeq !== seq || app.isDestroyed()) return;
      currentData = data;
      renderRows();
    } catch (e) {
      if (mySeq !== seq || app.isDestroyed()) return;
      renderEmptyRow(tbody, cols, `读取失败：${errMessage(e)}`, btn("重试", "np-btn--sm", () => loadObjects()));
      footInfo.textContent = "加载失败";
    }
  }

  async function openCreateModal() {
    if (kind === "views") {
      openViewDialog({
        existingView: null,
        onSubmit: async (payload) => {
          await app.req("/views", { method: "POST", body: payload });
          app.showNotice(`视图 ${payload.viewName} 已创建。`, "success");
          app.refreshTree?.();
          loadObjects();
        },
      });
      return;
    }

    await app.ensureBootstrapped?.();
    openCreateTableDialog({
      engine: app.state.engine || "sqlite",
      onPreview: (payload) => app.req("/tables", { method: "POST", body: payload }),
      onSubmit: async (payload) => {
        await app.req("/tables", { method: "POST", body: payload });
        app.showNotice(`数据表 ${payload.tableName} 创建成功。`, "success");
        app.refreshTree?.();
        loadObjects();
        openTargetTable(payload.tableName, { view: "schema" });
      },
    });
  }

  async function exportSelectedTables() {
    const tables = [...selectedTables];
    if (tables.length === 0) return;
    try {
      await triggerDownload(
        app.rawFetch,
        "/transfer/export/sql",
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ tables, includeStructure: true, includeData: true, includeDropTable: false, includeViews: false, includeTriggers: true }),
        },
        "tables-export.sql"
      );
      app.showNotice(`已开始下载 ${tables.length} 张表的 SQL 导出文件。`, "success");
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  async function exportSingleTable(tableName) {
    try {
      await triggerDownload(
        app.rawFetch,
        "/transfer/export/table",
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ tableName, format: "csv", includeBom: true, preventCsvFormula: true }),
        },
        `${tableName}.csv`
      );
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  syncKindUi();

  return {
    activate(params = {}) {
      if (params.table) {
        openTableWorkspace(params.table, params);
      } else {
        workspaceHost.hidden = true;
        listView.hidden = false;
        loadObjects();
      }
    },
  };
}
