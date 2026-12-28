import { openCellViewerDialog, openConfirmDialog, openRowFormDialog } from "./dialogs.js";
import { renderTableOpsPanel, renderTableSchemaPanel } from "./table-schema-view.js";
import {
  FILTER_OPS,
  OWNERSHIP_META,
  attachColumnResizers,
  badge,
  btn,
  errMessage,
  formatNumber,
  node,
  renderEmptyRow,
  renderSkelRows,
  showWriteNotice,
  triggerDownload,
} from "./shared.js";

export function createTableWorkspace(host, app, { onBack, onTableChanged, hideBackButton = false }) {
  let tableName = "";
  let schema = null;
  let subView = "data"; // data | schema | ops
  let page = 1;
  let pageSize = 50;
  let sortBy = "";
  let sortDir = "asc";
  let quickSearch = "";
  let searchMatchMode = "contains";
  let filterLogic = "AND";
  let filters = [];
  let revealSensitive = null;
  let workspaceSeq = 0;
  let rowSeq = 0;
  let currentRows = [];
  const checkedRows = new Set();

  // 面包屑导航栏
  const pathbar = node("div", "dbo-pathbar");
  const pathLeft = node("div", "dbo-row");
  const backBtn = btn("← 返回数据表", "np-btn--sm", () => onBack());
  backBtn.hidden = Boolean(hideBackButton);
  const titleEl = node("span", "dbo-mono", "");
  titleEl.style.fontWeight = "600";
  const metaSlot = node("span", "dbo-row");
  pathLeft.append(backBtn, titleEl, metaSlot);

  const subNav = node("div", "dbo-row");
  const subBtns = {};
  for (const [k, lbl] of [
    ["data", "浏览数据"],
    ["schema", "表结构与索引"],
    ["ops", "表操作"],
  ]) {
    const b = btn(lbl, "np-btn--sm", () => switchSubView(k));
    subBtns[k] = b;
    subNav.append(b);
  }
  pathbar.append(pathLeft, subNav);

  // 三个子视图容器
  const dataPanel = node("div", "dbo-stack");
  const schemaPanel = node("div", "dbo-stack");
  const opsPanel = node("div", "dbo-stack");
  host.append(pathbar, dataPanel, schemaPanel, opsPanel);

  // ========== 子视图 1：浏览数据 ==========
  const dataCard = node("section", "np-card");
  const dataHead = node("div", "np-card__head");
  const dataToolbar = node("div", "dbo-toolbar");
  const qInput = node("input", "np-input np-input--sm dbo-toolbar__search");
  qInput.type = "search";
  qInput.placeholder = "表内快捷搜索（跨文本列）...";
  const qBtn = btn("搜索", "np-btn--sm", () => {
    quickSearch = qInput.value.trim();
    searchMatchMode = "contains";
    page = 1;
    loadRows();
  });
  const addFilterBtn = btn("+ 筛选条件", "np-btn--sm", () => {
    if (!schema?.columns?.length) return;
    filters.push({ column: schema.columns[0].name, op: "eq", value: "" });
    renderFilters();
  });
  const insertRowBtn = btn("新增行", "np-btn--primary np-btn--sm", () => openRowModal("create", null));
  const bulkDelBtn = btn("删除选中", "np-btn--danger np-btn--sm", deleteSelectedRows);
  bulkDelBtn.hidden = true;
  const maskToggleBtn = btn("显示明文", "np-btn--sm", () => {
    revealSensitive = !revealSensitive;
    loadRows();
  });
  const exportFmtSel = node("select", "np-select np-select--sm");
  for (const [v, l] of [["csv", "导出 CSV"], ["json", "导出 JSON"], ["sql", "导出 SQL"]]) {
    const o = document.createElement("option");
    o.value = v;
    o.textContent = l;
    exportFmtSel.append(o);
  }
  const exportBtn = btn("导出当前结果", "np-btn--sm", () => exportCurrentQuery());
  dataToolbar.append(qInput, qBtn, addFilterBtn, insertRowBtn, bulkDelBtn, maskToggleBtn, exportFmtSel, exportBtn);

  const filterHost = node("div", "dbo-slot");
  dataHead.classList.add("dbo-data-head");
  dataHead.append(dataToolbar, filterHost);

  const dataBody = node("div", "np-card__body np-card__body--flush");
  const dataTableWrap = node("div", "np-table-wrap");
  const dataTable = node("table", "np-table np-table--middle");
  const dataThead = document.createElement("thead");
  const dataTbody = document.createElement("tbody");
  dataTable.append(dataThead, dataTbody);
  dataTableWrap.append(dataTable);
  dataBody.append(dataTableWrap);

  const pager = node("div", "dbo-pager");
  const pagerInfo = node("span", "dbo-muted", "");
  const pagerRight = node("div", "dbo-pager__right");
  const sizeSel = node("select", "np-select dbo-pager__size");
  for (const sz of [20, 50, 100, 200]) {
    const o = document.createElement("option");
    o.value = String(sz);
    o.textContent = `每页 ${sz} 条`;
    if (sz === 50) o.selected = true;
    sizeSel.append(o);
  }
  const prevPageBtn = btn("上一页", "np-btn--sm", () => {
    if (page > 1) { page--; loadRows(); }
  });
  const pageLabel = node("span", "dbo-num dbo-muted", "1 / 1");
  const nextPageBtn = btn("下一页", "np-btn--sm", () => {
    page++;
    loadRows();
  });
  sizeSel.addEventListener("change", () => {
    pageSize = Number(sizeSel.value) || 50;
    page = 1;
    loadRows();
  });
  qInput.addEventListener("keydown", (e) => {
    if (e.key === "Enter") { quickSearch = qInput.value.trim(); searchMatchMode = "contains"; page = 1; loadRows(); }
  });
  pagerRight.append(sizeSel, prevPageBtn, pageLabel, nextPageBtn);
  pager.append(pagerInfo, pagerRight);
  dataCard.append(dataHead, dataBody, pager);
  dataPanel.append(dataCard);

  function switchSubView(v) {
    subView = v;
    for (const [k, b] of Object.entries(subBtns)) {
      b.className = k === v ? "np-btn np-btn--primary np-btn--sm" : "np-btn np-btn--sm";
    }
    dataPanel.hidden = v !== "data";
    schemaPanel.hidden = v !== "schema";
    opsPanel.hidden = v !== "ops";
    if (v === "data") loadRows();
    else if (v === "schema") renderSchemaView();
    else renderOpsView();
  }

  function renderFilters() {
    if (filters.length === 0) {
      filterHost.replaceChildren();
      return;
    }
    const box = node("div", "dbo-filter-list");
    const topRow = node("div", "dbo-row");
    const logicSel = node("select", "np-select");
    for (const [v, l] of [["AND", "满足全部条件 (AND)"], ["OR", "满足任一条件 (OR)"]]) {
      const o = document.createElement("option");
      o.value = v;
      o.textContent = l;
      if (v === filterLogic) o.selected = true;
      logicSel.append(o);
    }
    logicSel.addEventListener("change", () => (filterLogic = logicSel.value));
    topRow.append(
      logicSel,
      btn("应用筛选", "np-btn--primary np-btn--sm", () => { page = 1; loadRows(); }),
      btn("清空筛选", "np-btn--sm", () => { filters = []; renderFilters(); page = 1; loadRows(); })
    );
    box.append(topRow);

    filters.forEach((f, idx) => {
      const row = node("div", "dbo-filter-row");
      const colSel = node("select", "np-select");
      for (const c of schema.columns) {
        const o = document.createElement("option");
        o.value = c.name;
        o.textContent = c.name;
        if (c.name === f.column) o.selected = true;
        colSel.append(o);
      }
      colSel.addEventListener("change", () => (f.column = colSel.value));

      const opSel = node("select", "np-select");
      for (const [v, l] of FILTER_OPS) {
        const o = document.createElement("option");
        o.value = v;
        o.textContent = l;
        if (v === f.op) o.selected = true;
        opSel.append(o);
      }
      const valInput = node("input", "np-input");
      valInput.value = f.value || "";
      valInput.placeholder = "筛选值";
      valInput.hidden = f.op === "is_null" || f.op === "is_not_null";
      valInput.addEventListener("input", () => (f.value = valInput.value));
      opSel.addEventListener("change", () => {
        f.op = opSel.value;
        valInput.hidden = f.op === "is_null" || f.op === "is_not_null";
      });

      const delBtn = btn("×", "np-btn--sm", () => {
        filters.splice(idx, 1);
        renderFilters();
      });
      row.append(colSel, opSel, valInput, delBtn);
      box.append(row);
    });
    filterHost.replaceChildren(box);
  }

  async function loadRows() {
    if (!tableName || !schema) return;
    const targetTable = tableName;
    const myWorkspaceSeq = workspaceSeq;
    const mySeq = ++rowSeq;
    checkedRows.clear();
    updateBulkDeleteBtn();

    const canMutateInit = schema.kind !== "view" && schema.kind !== "shadow";
    const canEditInit = canMutateInit && (schema.columns.some((c) => c.isPrimaryKey) || schema.canUseRowIdFallback);
    renderDataHeader(schema.columns, canEditInit);
    const colCount = Math.max(3, schema.columns.length + (canEditInit ? 2 : 0));
    renderSkelRows(dataTbody, colCount, 5);
    pagerInfo.textContent = "正在查询数据...";

    try {
      const res = await app.req(`/tables/${encodeURIComponent(targetTable)}/rows/query`, {
        method: "POST",
        body: {
          page,
          pageSize,
          sortBy: sortBy || null,
          sortDir,
          search: quickSearch || null,
          searchMatchMode,
          filterLogic,
          filters: filters.length ? filters : null,
          revealSensitive,
        },
      });
      if (mySeq !== rowSeq || myWorkspaceSeq !== workspaceSeq || app.isDestroyed()) return;
      revealSensitive = res.revealSensitive;
      maskToggleBtn.textContent = revealSensitive ? "隐藏敏感列" : "显示敏感列明文";
      const hasSensitive = res.columns.some((c) => c.isSensitive);
      maskToggleBtn.hidden = !hasSensitive;
      const canMutate = schema?.kind !== "view" && schema?.kind !== "shadow";
      const canEditRow = canMutate && (res.hasPrimaryKey || res.usesRowId);
      insertRowBtn.hidden = !canMutate;
      insertRowBtn.disabled = false;
      addFilterBtn.disabled = false;
      exportBtn.disabled = false;
      currentRows = res.rows || [];

      renderDataHeader(res.columns, canEditRow);
      renderDataRows(res, canEditRow);

      pagerInfo.textContent = `共 ${formatNumber(res.totalRows)} 行${res.usesRowId ? "（无主键表，使用临时 rowid 定位）" : !res.hasPrimaryKey ? "（无主键表：仅只读浏览）" : ""}${canEditRow ? " · 点击单元格可查看或编辑" : ""}`;
      pageLabel.textContent = `${res.page} / ${res.totalPages}`;
      prevPageBtn.disabled = res.page <= 1;
      nextPageBtn.disabled = res.page >= res.totalPages;
    } catch (e) {
      if (mySeq !== rowSeq || myWorkspaceSeq !== workspaceSeq || app.isDestroyed()) return;
      currentRows = [];
      renderEmptyRow(dataTbody, colCount, `查询失败：${errMessage(e)}`, btn("重试", "np-btn--sm", () => loadRows()));
      pagerInfo.textContent = "查询失败";
    }
  }

  function renderDataHeader(columns, canEditRow) {
    const tr = document.createElement("tr");
    if (canEditRow) {
      const thChk = node("th", "np-col-check");
      const all = document.createElement("input");
      all.type = "checkbox";
      all.addEventListener("change", () => {
        checkedRows.clear();
        if (all.checked) currentRows.forEach((_, i) => checkedRows.add(i));
        updateBulkDeleteBtn();
        dataTbody.querySelectorAll("input[data-row-chk]").forEach((el) => (el.checked = all.checked));
      });
      thChk.append(all);
      tr.append(thChk);
    }

    for (const c of columns) {
      const th = node("th", "dbo-nowrap");
      th.dataset.colKey = c.name;
      const sortBtn = node("button", "dbo-link-btn dbo-mono", c.name);
      sortBtn.type = "button";
      if (sortBy === c.name) {
        sortBtn.textContent = `${c.name} ${sortDir === "asc" ? "↑" : "↓"}`;
      }
      sortBtn.addEventListener("click", () => {
        if (sortBy === c.name) sortDir = sortDir === "asc" ? "desc" : "asc";
        else { sortBy = c.name; sortDir = "asc"; }
        page = 1;
        loadRows();
      });
      th.append(sortBtn);
      tr.append(th);
    }
    tr.append(node("th", "dbo-col-actions", "操作"));
    dataThead.replaceChildren(tr);
  }

  function renderCellContent(td, col, row, cell, canEditRow) {
    const isEditable = canEditRow && col.isWritable && !col.isGenerated;
    td.className = "dbo-cell-clickable";
    td.title = isEditable ? "点击查看或编辑" : "点击查看完整内容";

    if (cell.isNull) {
      td.replaceChildren(node("span", "dbo-null", "NULL"));
      return;
    }

    if (cell.isBinary) {
      td.replaceChildren(node("span", "dbo-cell-preview dbo-mono", cell.value || "[Binary]"));
      return;
    }

    td.replaceChildren(node("div", "dbo-cell-preview dbo-mono", cell.value || ""));
  }

  async function openCellDialog(td, col, row, canEditRow) {
    if (!schema) return;
    const targetTable = tableName;
    const myWorkspaceSeq = workspaceSeq;
    const myRowSeq = rowSeq;
    const rawCell = row.cells[col.name] || { isNull: true };
    const isBinaryCell = Boolean(col.isBinary || rawCell.isBinary);
    let editableForModal = Boolean(canEditRow && col.isWritable && !col.isGenerated);
    let initCell = rawCell;

    // 截断或脱敏单元格在弹窗打开前拉取原始完整值；拉取失败时降级为只读，避免截断值回写覆盖真值
    if (
      (rawCell.truncated || rawCell.isMasked) &&
      !isBinaryCell &&
      (schema.columns.some((c) => c.isPrimaryKey) || schema.canUseRowIdFallback)
    ) {
      try {
        const full = await app.req(`/tables/${encodeURIComponent(targetTable)}/rows/get`, {
          method: "POST",
          body: { primaryKeys: row.primaryKeys, rowId: row.rowId, revealSensitive: true },
        });
        if (myWorkspaceSeq !== workspaceSeq || myRowSeq !== rowSeq || app.isDestroyed()) return;
        initCell = full.cells[col.name] || { isNull: true };
      } catch (e) {
        if (myWorkspaceSeq !== workspaceSeq || myRowSeq !== rowSeq || app.isDestroyed()) return;
        editableForModal = false;
        app.showNotice(`加载完整字段失败（当前仅只读预览）：${errMessage(e)}`, "warning");
      }
    }

    const looksJson = Boolean(
      col.isJson || (!initCell.isNull && typeof initCell.value === "string" && /^\s*[\{\[]/.test(initCell.value))
    );

    openCellViewerDialog({
      title: `${targetTable}.${col.name}`,
      value: initCell.value,
      isNull: Boolean(initCell.isNull),
      isJson: looksJson,
      isBinary: isBinaryCell,
      column: col,
      editable: editableForModal,
      onDownloadBlob: isBinaryCell ? () => downloadBlob(col.name, row, targetTable) : null,
      onSave: editableForModal
        ? async (nextVal) => {
            const res = await app.req(`/tables/${encodeURIComponent(targetTable)}/rows`, {
              method: "PUT",
              body: {
                primaryKeys: row.primaryKeys,
                rowId: row.rowId,
                values: { [col.name]: nextVal },
              },
            });
            if (res.cacheWarnings?.length) {
              showWriteNotice(app, res.message, res.cacheWarnings);
            }
            if (targetTable !== tableName || myWorkspaceSeq !== workspaceSeq || app.isDestroyed()) return;
            if (col.isPrimaryKey || isBinaryCell || (col.isSensitive && !revealSensitive)) {
              void loadRows();
            } else {
              const updatedCell = {
                isNull: nextVal === null,
                isBinary: false,
                isMasked: false,
                truncated: false,
                value: nextVal === null ? null : String(nextVal),
              };
              row.cells[col.name] = updatedCell;
              renderCellContent(td, col, row, updatedCell, canEditRow);
              td.classList.remove("dbo-cell--saved");
              void td.offsetWidth;
              td.classList.add("dbo-cell--saved");
              setTimeout(() => td.classList.remove("dbo-cell--saved"), 1200);
            }
          }
        : null,
    });
  }

  function renderDataRows(res, canEditRow) {
    const cols = res.columns;
    const colCount = cols.length + (canEditRow ? 2 : 1);
    if (!currentRows.length) {
      renderEmptyRow(dataTbody, colCount, "当前条件下无数据行。");
      attachColumnResizers(dataTable, { storageKey: `tbl:${tableName}`, skipLastCol: true });
      return;
    }

    const frag = document.createDocumentFragment();
    currentRows.forEach((row, idx) => {
      const tr = document.createElement("tr");
      if (canEditRow) {
        const tdChk = node("td", "np-col-check");
        const chk = document.createElement("input");
        chk.type = "checkbox";
        chk.dataset.rowChk = "1";
        chk.addEventListener("change", () => {
          if (chk.checked) checkedRows.add(idx);
          else checkedRows.delete(idx);
          updateBulkDeleteBtn();
        });
        tdChk.append(chk);
        tr.append(tdChk);
      }

      for (const col of cols) {
        const cell = row.cells[col.name] || { isNull: true };
        const td = document.createElement("td");
        renderCellContent(td, col, row, cell, canEditRow);
        td.addEventListener("click", () => {
          if (window.getSelection?.()?.toString()) return;
          openCellDialog(td, col, row, canEditRow);
        });
        tr.append(td);
      }

      const tdAct = node("td", "dbo-col-actions");
      const actRow = node("div", "dbo-actions");
      if (canEditRow) {
        actRow.append(
          btn("编辑", "np-btn--sm", () => openFullRowModal("edit", row)),
          btn("复制", "np-btn--sm", () => openFullRowModal("clone", row)),
          btn("删", "np-btn--sm np-btn--danger", () => deleteSingleRow(row))
        );
      } else {
        actRow.append(btn("查看", "np-btn--sm", () => openCellViewerDialog({ title: `行详情 · ${tableName}`, value: JSON.stringify(row.cells, null, 2), isJson: true })));
      }
      tdAct.append(actRow);
      tr.append(tdAct);
      frag.append(tr);
    });
    dataTbody.replaceChildren(frag);
    attachColumnResizers(dataTable, { storageKey: `tbl:${tableName}`, skipLastCol: true });
  }

  function updateBulkDeleteBtn() {
    bulkDelBtn.hidden = checkedRows.size === 0;
    bulkDelBtn.textContent = `删除选中（${checkedRows.size}）`;
  }

  async function openFullRowModal(mode, row) {
    if (!schema) return;
    const targetTable = tableName;
    const myWorkspaceSeq = workspaceSeq;
    try {
      const full = await app.req(`/tables/${encodeURIComponent(targetTable)}/rows/get`, {
        method: "POST",
        body: { primaryKeys: row.primaryKeys, rowId: row.rowId, revealSensitive: true },
      });
      if (myWorkspaceSeq !== workspaceSeq || app.isDestroyed()) return;
      openRowModal(mode, full, targetTable);
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  function openRowModal(mode, initialRow, boundTable = tableName) {
    if (!schema) return;
    const targetTable = boundTable;
    openRowFormDialog({
      mode,
      tableName: targetTable,
      columns: schema.columns,
      initialRow,
      isHighImpact: schema.isHighImpact,
      onDownloadBlob: (col, row) => downloadBlob(col, row, targetTable),
      onSubmit: async (values) => {
        if (mode === "edit") {
          const res = await app.req(`/tables/${encodeURIComponent(targetTable)}/rows`, {
            method: "PUT",
            body: { primaryKeys: initialRow.primaryKeys, rowId: initialRow.rowId, values },
          });
          showWriteNotice(app, res.message, res.cacheWarnings);
        } else {
          const res = await app.req(`/tables/${encodeURIComponent(targetTable)}/rows`, {
            method: "POST",
            body: { values },
          });
          showWriteNotice(app, res.message, res.cacheWarnings);
        }
        if (targetTable === tableName) void loadRows();
      },
    });
  }

  async function deleteSingleRow(row) {
    if (!schema) return;
    const targetTable = tableName;
    const ok = await openConfirmDialog({
      title: `删除数据行 · ${targetTable}`,
      message: "确认永久删除该行记录？删除后不可恢复。",
      danger: true,
    });
    if (!ok) return;
    try {
      const res = await app.req(`/tables/${encodeURIComponent(targetTable)}/rows`, {
        method: "DELETE",
        body: { rows: [{ primaryKeys: row.primaryKeys, rowId: row.rowId }] },
      });
      showWriteNotice(app, res.message, res.cacheWarnings);
      if (targetTable === tableName) loadRows();
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  async function deleteSelectedRows() {
    if (!schema) return;
    const targetTable = tableName;
    const targets = [...checkedRows].map((i) => ({ primaryKeys: currentRows[i].primaryKeys, rowId: currentRows[i].rowId }));
    if (targets.length === 0) return;
    const ok = await openConfirmDialog({
      title: `批量删除 · ${targetTable}`,
      message: `确认永久删除选中的 ${targets.length} 行记录？`,
      danger: true,
    });
    if (!ok) return;
    try {
      const res = await app.req(`/tables/${encodeURIComponent(targetTable)}/rows`, {
        method: "DELETE",
        body: { rows: targets },
      });
      showWriteNotice(app, res.message, res.cacheWarnings);
      if (targetTable === tableName) loadRows();
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  async function downloadBlob(column, row, boundTable = tableName) {
    const targetTable = boundTable;
    try {
      await triggerDownload(
        app.rawFetch,
        `/tables/${encodeURIComponent(targetTable)}/rows/blob`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ column, primaryKeys: row.primaryKeys, rowId: row.rowId }),
        },
        `${targetTable}-${column}.bin`
      );
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  async function exportCurrentQuery() {
    if (!schema) return;
    const targetTable = tableName;
    const format = exportFmtSel.value;
    try {
      await triggerDownload(
        app.rawFetch,
        "/transfer/export/table",
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            tableName: targetTable,
            format,
            includeBom: true,
            preventCsvFormula: true,
            search: quickSearch || null,
            filterLogic,
            filters: filters.length ? filters : null,
          }),
        },
        `${targetTable}.${format}`
      );
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  function renderSchemaView() {
    if (!schema) return;
    renderTableSchemaPanel(schemaPanel, { schema, tableName, app, reloadSchema });
  }

  function renderOpsView() {
    if (!schema) return;
    renderTableOpsPanel(opsPanel, { schema, tableName, app, reloadSchema, onBack, onTableChanged });
  }

  async function reloadSchema(expectedSeq = workspaceSeq) {
    const targetTable = tableName;
    const fetched = await app.req(`/tables/${encodeURIComponent(targetTable)}/schema`);
    if (expectedSeq !== workspaceSeq || app.isDestroyed()) return false;
    schema = fetched;
    titleEl.textContent = schema.name;
    const meta = OWNERSHIP_META[schema.ownership] || { label: schema.ownership, tone: "" };
    metaSlot.replaceChildren(
      badge(meta.label, meta.tone),
      node("span", "dbo-muted dbo-num", schema.approximateRows !== null ? `约 ${formatNumber(schema.approximateRows)} 行` : "")
    );
    if (subView === "schema") renderSchemaView();
    else if (subView === "ops") renderOpsView();
    return true;
  }

  return {
    async open(name, params = {}) {
      // 切表时立即推进序号并清空旧表结构、旧行、旧勾选并禁用行操作，杜绝跨表误删/误更新
      const mySeq = ++workspaceSeq;
      rowSeq++;
      tableName = name;
      schema = null;
      currentRows = [];
      checkedRows.clear();
      updateBulkDeleteBtn();
      insertRowBtn.disabled = true;
      addFilterBtn.disabled = true;
      exportBtn.disabled = true;
      maskToggleBtn.hidden = true;
      dataTable.classList.remove("dbo-table--fixed");
      dataTable.style.width = "";
      dataTable.querySelectorAll(":scope > colgroup").forEach((cg) => cg.remove());
      dataThead.replaceChildren();
      renderSkelRows(dataTbody, 4, 4);
      schemaPanel.replaceChildren();
      opsPanel.replaceChildren();

      await app.ensureBootstrapped?.();
      if (mySeq !== workspaceSeq || app.isDestroyed()) return;

      const defaultSize = Number(app.state.settings?.defaultPageSize) || 50;
      pageSize = [20, 50, 100, 200].includes(defaultSize) ? defaultSize : 50;
      sizeSel.value = String(pageSize);

      page = 1;
      sortBy = "";
      sortDir = "asc";
      quickSearch = params.q || "";
      searchMatchMode = params.mode === "exact" || params.mode === "prefix" ? params.mode : "contains";
      qInput.value = quickSearch;
      filters = [];
      renderFilters();
      titleEl.textContent = name;
      metaSlot.replaceChildren(node("span", "dbo-muted", "加载结构中..."));
      pagerInfo.textContent = "正在加载表结构...";
      try {
        const ok = await reloadSchema(mySeq);
        if (!ok) return;
        switchSubView(params.view === "schema" || params.view === "ops" ? params.view : "data");
      } catch (e) {
        if (mySeq !== workspaceSeq || app.isDestroyed()) return;
        renderEmptyRow(dataTbody, 4, `加载表结构失败：${errMessage(e)}`);
        pagerInfo.textContent = "加载失败";
        app.showNotice(errMessage(e), "danger");
      }
    },
    getTableName: () => tableName,
    switchSubView,
    dispose() {},
  };
}
