import { openCellViewerDialog, openConfirmDialog, openViewDialog } from "./dialogs.js";
import { btn, errMessage, formatNumber, node } from "./shared.js";

function quoteIdent(name, engine) {
  if (engine === "mysql") return `\`${String(name).replace(/`/g, "``")}\``;
  return `"${String(name).replace(/"/g, '""')}"`;
}

function ownershipDotClass(own) {
  if (own === "core") return "dbo-dot dbo-dot--core";
  if (own === "plugin_active" || own === "plugin_disabled") return "dbo-dot dbo-dot--plugin";
  if (own === "plugin_suspected_orphan") return "dbo-dot dbo-dot--orphan";
  return "dbo-dot dbo-dot--system";
}

function ownershipTitle(t) {
  const labels = {
    core: "核心表",
    system: "系统内部表",
    plugin_active: `活跃插件: ${t.ownerLabel || ""}`,
    plugin_disabled: `已停用插件: ${t.ownerLabel || ""}`,
    plugin_suspected_orphan: `疑似残留: ${t.ownerLabel || ""}`,
    custom: "自定义表",
  };
  return `${t.name}（${labels[t.ownership] || t.ownership}）`;
}

export function createWorkbenchTree(sidebarEl, app, { onOpenTable, onOpenSqlWith }) {
  let seq = 0;
  let activeTable = "";
  let allTables = [];
  let allViews = [];
  let allTriggers = [];
  const expandedTables = new Set();
  const colsCache = new Map();

  const head = node("div", "dbo-tree-head");
  const searchInput = node("input", "np-input np-input--sm");
  searchInput.type = "search";
  searchInput.placeholder = "搜索表、视图、触发器...";

  const filterRow = node("div", "dbo-tree-head__row");
  const ownerSel = node("select", "np-select np-select--sm");
  for (const [v, l] of [
    ["all", "全部归属"],
    ["core", "核心表"],
    ["plugins", "插件表"],
    ["plugin_suspected_orphan", "疑似残留"],
    ["system", "系统内部"],
    ["custom", "自定义表"],
  ]) {
    ownerSel.append(new Option(l, v));
  }
  const refreshIconBtn = btn("刷新", "np-btn--sm", () => refresh());
  filterRow.append(ownerSel, refreshIconBtn);
  head.append(searchInput, filterRow);

  const scroll = node("div", "dbo-tree-scroll");
  const tablesGroup = node("details", "dbo-tree-group");
  tablesGroup.open = true;
  const tablesSum = node("summary", "");
  const tablesList = node("div", "dbo-tree-list");
  tablesGroup.append(tablesSum, tablesList);

  const viewsGroup = node("details", "dbo-tree-group");
  const viewsSum = node("summary", "");
  const viewsList = node("div", "dbo-tree-list");
  viewsGroup.append(viewsSum, viewsList);

  const triggersGroup = node("details", "dbo-tree-group");
  const triggersSum = node("summary", "");
  const triggersList = node("div", "dbo-tree-list");
  triggersGroup.append(triggersSum, triggersList);

  scroll.append(tablesGroup, viewsGroup, triggersGroup);

  const foot = node("div", "dbo-tree-foot");
  const footCount = node("span", "dbo-num", "正在读取对象...");
  foot.append(footCount);

  sidebarEl.replaceChildren(head, scroll, foot);

  searchInput.addEventListener("input", () => renderTree());
  ownerSel.addEventListener("change", () => renderTree());

  function matchOwner(t) {
    const scope = ownerSel.value;
    if (scope === "all") return true;
    if (scope === "plugins") {
      return t.ownership === "plugin_active" || t.ownership === "plugin_disabled" || t.ownership === "plugin_suspected_orphan";
    }
    return t.ownership === scope;
  }

  function renderTree() {
    const kw = searchInput.value.trim().toLowerCase();

    const tables = allTables.filter((t) => matchOwner(t) && (!kw || t.name.toLowerCase().includes(kw) || (t.ownerLabel || "").toLowerCase().includes(kw)));
    const views = allViews.filter((v) => !kw || v.name.toLowerCase().includes(kw));
    const triggers = allTriggers.filter((tr) => !kw || tr.name.toLowerCase().includes(kw) || tr.tableName.toLowerCase().includes(kw));

    tablesSum.replaceChildren(node("span", "", `数据表`), node("span", "dbo-num dbo-muted", String(tables.length)));
    viewsSum.replaceChildren(node("span", "", `视图`), node("span", "dbo-num dbo-muted", String(views.length)));
    triggersSum.replaceChildren(node("span", "", `触发器`), node("span", "dbo-num dbo-muted", String(triggers.length)));

    if (kw && views.length) viewsGroup.open = true;
    if (kw && triggers.length) triggersGroup.open = true;

    // 数据表节点
    const tFrag = document.createDocumentFragment();
    for (const t of tables) {
      const wrap = node("div", "dbo-tree-node");
      const row = node("div", t.name === activeTable ? "dbo-tree-item is-active" : "dbo-tree-item");
      row.dataset.table = t.name;

      const isOpen = expandedTables.has(t.name);
      const chev = node("button", "dbo-tree-chev", isOpen ? "▾" : "▸");
      chev.type = "button";
      chev.title = isOpen ? "收起列" : "展开列";

      const dot = node("span", ownershipDotClass(t.ownership));
      dot.title = ownershipTitle(t);

      const nameBtn = node("button", "dbo-tree-name", t.name);
      nameBtn.type = "button";
      nameBtn.title = ownershipTitle(t);
      nameBtn.addEventListener("click", () => onOpenTable(t.name, { view: "data" }));

      const countEl = node("span", "dbo-tree-count", t.rowCount === null ? "" : formatNumber(t.rowCount));
      const acts = node("div", "dbo-tree-acts");
      const structAct = node("button", "dbo-tree-act", "结构");
      structAct.type = "button";
      structAct.title = "打开表结构与索引";
      structAct.addEventListener("click", (e) => {
        e.stopPropagation();
        onOpenTable(t.name, { view: "schema" });
      });
      const sqlAct = node("button", "dbo-tree-act", "SQL");
      sqlAct.type = "button";
      sqlAct.title = "新建查询此表";
      sqlAct.addEventListener("click", (e) => {
        e.stopPropagation();
        onOpenSqlWith(`SELECT * FROM ${quoteIdent(t.name, app.state.engine)} LIMIT 50;`);
      });
      acts.append(structAct, sqlAct);

      const colsWrap = node("div", "dbo-tree-cols");
      colsWrap.hidden = !isOpen;
      if (isOpen && colsCache.has(t.name)) {
        fillColumns(colsWrap, t.name, colsCache.get(t.name));
      }

      chev.addEventListener("click", async (e) => {
        e.stopPropagation();
        if (expandedTables.has(t.name)) {
          expandedTables.delete(t.name);
          chev.textContent = "▸";
          colsWrap.hidden = true;
          return;
        }
        expandedTables.add(t.name);
        chev.textContent = "▾";
        colsWrap.hidden = false;
        if (colsCache.has(t.name)) {
          fillColumns(colsWrap, t.name, colsCache.get(t.name));
          return;
        }
        colsWrap.replaceChildren(node("span", "dbo-muted", "加载列..."));
        try {
          const schema = await app.req(`/tables/${encodeURIComponent(t.name)}/schema`);
          if (app.isDestroyed()) return;
          colsCache.set(t.name, schema.columns || []);
          if (expandedTables.has(t.name)) {
            fillColumns(colsWrap, t.name, schema.columns || []);
          }
        } catch (err) {
          colsWrap.replaceChildren(node("span", "dbo-muted", `失败：${errMessage(err)}`));
        }
      });

      row.append(chev, dot, nameBtn, countEl, acts);
      wrap.append(row, colsWrap);
      tFrag.append(wrap);
    }
    if (!tables.length) {
      tFrag.append(node("div", "dbo-muted", "无匹配数据表"));
    }
    tablesList.replaceChildren(tFrag);

    // 视图节点
    const vFrag = document.createDocumentFragment();
    for (const v of views) {
      const row = node("div", v.name === activeTable ? "dbo-tree-item is-active" : "dbo-tree-item");
      const nameBtn = node("button", "dbo-tree-name", v.name);
      nameBtn.type = "button";
      nameBtn.title = v.name;
      nameBtn.addEventListener("click", () => onOpenTable(v.name, { view: "data" }));
      const acts = node("div", "dbo-tree-acts");
      const editAct = node("button", "dbo-tree-act", "改");
      editAct.type = "button";
      editAct.addEventListener("click", (e) => {
        e.stopPropagation();
        openViewDialog({
          existingView: v,
          onSubmit: async (payload) => {
            await app.req("/views", { method: "POST", body: payload });
            app.showNotice(`视图 ${v.name} 已更新。`, "success");
            refresh();
          },
        });
      });
      const delAct = node("button", "dbo-tree-act dbo-tree-act--danger", "删");
      delAct.type = "button";
      delAct.addEventListener("click", async (e) => {
        e.stopPropagation();
        const ok = await openConfirmDialog({ title: `删除视图 · ${v.name}`, message: `确认删除视图 ${v.name}？`, danger: true });
        if (!ok) return;
        try {
          await app.req(`/views/${encodeURIComponent(v.name)}`, { method: "DELETE" });
          app.showNotice(`已删除视图 ${v.name}。`, "success");
          refresh();
        } catch (err) {
          app.showNotice(errMessage(err), "danger");
        }
      });
      acts.append(editAct, delAct);
      row.append(node("span", "dbo-dot dbo-dot--core"), nameBtn, acts);
      vFrag.append(row);
    }
    if (!views.length) vFrag.append(node("div", "dbo-muted", "暂无视图"));
    viewsList.replaceChildren(vFrag);

    // 触发器节点
    const trFrag = document.createDocumentFragment();
    for (const tr of triggers) {
      const row = node("div", "dbo-tree-item");
      const nameBtn = node("button", "dbo-tree-name", tr.name);
      nameBtn.type = "button";
      nameBtn.title = `${tr.name} (${tr.tableName})`;
      nameBtn.addEventListener("click", () => openCellViewerDialog({ title: `触发器 · ${tr.name}（${tr.tableName}）`, value: tr.definition }));
      const acts = node("div", "dbo-tree-acts");
      const delAct = node("button", "dbo-tree-act dbo-tree-act--danger", "删");
      delAct.type = "button";
      delAct.addEventListener("click", async (e) => {
        e.stopPropagation();
        const ok = await openConfirmDialog({
          title: `删除触发器 · ${tr.name}`,
          message: `确认删除表 ${tr.tableName} 上的触发器 ${tr.name}？`,
          danger: true,
        });
        if (!ok) return;
        try {
          await app.req(`/tables/${encodeURIComponent(tr.tableName)}/triggers/${encodeURIComponent(tr.name)}`, { method: "DELETE" });
          app.showNotice(`已删除触发器 ${tr.name}。`, "success");
          refresh();
        } catch (err) {
          app.showNotice(errMessage(err), "danger");
        }
      });
      acts.append(delAct);
      row.append(node("span", "dbo-dot dbo-dot--system"), nameBtn, acts);
      trFrag.append(row);
    }
    if (!triggers.length) trFrag.append(node("div", "dbo-muted", "暂无触发器"));
    triggersList.replaceChildren(trFrag);

    footCount.textContent = `${allTables.length} 表 · ${allViews.length} 视图 · ${allTriggers.length} 触发器`;
  }

  function fillColumns(container, tableName, cols) {
    const frag = document.createDocumentFragment();
    const insertTbl = node("button", "dbo-tree-col", `+ 插入表名 ${tableName}`);
    insertTbl.type = "button";
    insertTbl.style.color = "var(--npa-accent)";
    insertTbl.addEventListener("click", () => app.insertIntoActiveSql?.(quoteIdent(tableName, app.state.engine)));
    frag.append(insertTbl);

    for (const c of cols) {
      const b = node("button", "dbo-tree-col");
      b.type = "button";
      b.title = `点击插入列名 ${c.name}`;
      b.append(
        node("span", "dbo-tree-col__name", `${c.isPrimaryKey ? "PK " : ""}${c.name}`),
        node("span", "dbo-tree-col__type", c.dataType)
      );
      b.addEventListener("click", () => app.insertIntoActiveSql?.(quoteIdent(c.name, app.state.engine)));
      frag.append(b);
    }
    container.replaceChildren(frag);
  }

  async function refresh() {
    const mySeq = ++seq;
    colsCache.clear();
    refreshIconBtn.disabled = true;
    try {
      const [tRes, vRes, trRes] = await Promise.all([
        app.req("/objects?kind=tables&ownership=all&sort=name"),
        app.req("/objects?kind=views"),
        app.req("/objects?kind=triggers"),
      ]);
      if (mySeq !== seq || app.isDestroyed()) return;
      allTables = tRes.tables || [];
      allViews = vRes.views || [];
      allTriggers = trRes.triggers || [];
      renderTree();
    } catch (e) {
      if (mySeq !== seq || app.isDestroyed()) return;
      footCount.textContent = `加载失败：${errMessage(e)}`;
    } finally {
      if (mySeq === seq) refreshIconBtn.disabled = false;
    }
  }

  function setActiveTable(name) {
    activeTable = name || "";
    tablesList.querySelectorAll(".dbo-tree-item").forEach((el) => {
      el.classList.toggle("is-active", el.dataset.table === activeTable);
    });
  }

  return { refresh, setActiveTable };
}
