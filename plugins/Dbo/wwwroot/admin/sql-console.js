import { createDialogShell, openCellViewerDialog, openConfirmDialog } from "./dialogs.js";
import { createSqlEditor } from "./sql-editor.js";
import {
  attachColumnResizers,
  badge,
  btn,
  errMessage,
  exportRowsToClientFile,
  formatApiError,
  inlineAlert,
  node,
  readResponsePayload,
  renderEmptyRow,
} from "./shared.js";

export function createSqlConsoleTab(panel, app, opts = {}) {
  let loaded = false;
  const hideSchemaSidebar = Boolean(opts.hideSchemaSidebar);
  let showSchema = !hideSchemaSidebar;
  let savedQueries = [];
  let templates = [];
  let tablesLoaded = false;
  let lastResponse = null;
  let activeResultIdx = 0;

  const historyKey = `np_dbo_sql_history_${window.location.host}_${app.userKey}`;

  function loadHistory() {
    try {
      const raw = localStorage.getItem(historyKey);
      return raw ? JSON.parse(raw) : [];
    } catch {
      return [];
    }
  }

  function pushHistory(sql, ok, durationMs) {
    const trimmed = sql.trim();
    if (!trimmed) return;
    const list = loadHistory().filter((x) => x.sql !== trimmed);
    list.unshift({ sql: trimmed.slice(0, 4000), ok, durationMs, at: new Date().toISOString() });
    try {
      localStorage.setItem(historyKey, JSON.stringify(list.slice(0, 30)));
    } catch {
      // ignore storage quota
    }
    renderHistory();
  }

  // 主卡片
  const card = node("section", "np-card");
  const head = node("div", "np-card__head");
  const headRow = node("div", "dbo-row dbo-row--between");
  headRow.append(node("h2", "np-card__title", "SQL 控制台"));
  const headActs = node("div", "dbo-head-actions");
  const toggleSchemaBtn = btn("隐藏表结构参考", "np-btn--sm", () => {
    showSchema = !showSchema;
    syncLayout();
  });
  toggleSchemaBtn.hidden = hideSchemaSidebar;
  const tplSel = node("select", "np-select np-select--sm");
  tplSel.append(new Option("诊断模板...", ""));
  tplSel.addEventListener("change", () => {
    const hit = templates.find((t) => t.id === tplSel.value);
    if (hit) {
      sqlEditor.setValue(hit.sql);
      tplSel.value = "";
      sqlEditor.focus();
    }
  });
  const savedSel = node("select", "np-select np-select--sm");
  savedSel.append(new Option("常用片段...", ""));
  savedSel.addEventListener("change", () => {
    const hit = savedQueries.find((q) => String(q.id) === savedSel.value);
    if (hit) {
      sqlEditor.setValue(hit.sql);
      sqlEditor.focus();
    }
  });
  const saveSnippetBtn = btn("收藏片段", "np-btn--sm", saveCurrentSnippet);
  const delSnippetBtn = btn("删收藏", "np-btn--sm", deleteSelectedSnippet);
  headActs.append(toggleSchemaBtn, tplSel, savedSel, saveSnippetBtn, delSnippetBtn);
  headRow.append(headActs);
  head.append(headRow);

  const body = node("div", "np-card__body dbo-stack");
  const layout = node("div", hideSchemaSidebar ? "dbo-sql-layout" : "dbo-sql-layout dbo-sql-layout--with-schema");

  // 左侧表列速查树（独立工作台模式下由外层常驻对象树承担，此处隐藏）
  const sidebar = node("aside", "dbo-schema-sidebar");
  sidebar.hidden = hideSchemaSidebar;
  const sideSearch = node("input", "np-input");
  sideSearch.type = "search";
  sideSearch.placeholder = "过滤表名...";
  const sideTree = node("div", "dbo-stack");
  sideTree.style.gap = "4px";
  sidebar.append(sideSearch, sideTree);

  // 右侧编辑器与操作栏
  const mainCol = node("div", "dbo-stack");
  const runBtn = btn("执行 SQL", "np-btn--primary", () => executeSql("execute", false));
  const sqlEditor = createSqlEditor({
    placeholder: "输入 SQL 语句（支持多条 ; 分隔，自动高亮与实时库表补全，Ctrl+Space 触发提示，Ctrl/Cmd + Enter 执行）...",
    onRun: () => executeSql("execute", false),
    onSelectionChange: (hasSel) => {
      runBtn.textContent = hasSel ? "执行选中 SQL" : "执行 SQL";
    },
    getCatalog: () => app.state.sqlCatalog,
    getEngine: () => app.state.sqlCatalog?.engine || app.state.engine || "sqlite",
  });

  const execBar = node("div", "dbo-row dbo-row--between");
  const execLeft = node("div", "dbo-row");
  const dryRunBtn = btn("试运行（回滚预览）", "", () => executeSql("dry_run", false));
  const explainBtn = btn("查看执行计划", "", () => executeSql("explain", false));
  const clearBtn = btn("清空", "", () => {
    sqlEditor.setValue("");
    sqlEditor.focus();
  });
  execLeft.append(runBtn, dryRunBtn, explainBtn, clearBtn);

  const execRight = node("div", "dbo-row");
  const txLbl = node("label", "np-check");
  const txChk = document.createElement("input");
  txChk.type = "checkbox";
  txLbl.append(txChk, document.createTextNode("事务包裹"));

  const roLbl = node("label", "np-check");
  const roChk = document.createElement("input");
  roChk.type = "checkbox";
  roLbl.append(roChk, document.createTextNode("只读保护"));
  execRight.append(txLbl, roLbl);
  execBar.append(execLeft, execRight);

  const execStatusSlot = node("div", "dbo-slot");
  mainCol.append(sqlEditor.el, execBar, execStatusSlot);
  layout.append(sidebar, mainCol);
  body.append(layout);
  card.append(head, body);

  // 结果展示卡片
  const resultCard = node("section", "np-card");
  const resHead = node("div", "np-card__head");
  const resHeadRow = node("div", "dbo-row dbo-row--between");
  const resTabs = node("div", "dbo-row");
  resTabs.append(node("h2", "np-card__title", "执行结果"));
  const resActs = node("div", "dbo-head-actions");
  const expCsvBtn = btn("导出 CSV", "np-btn--sm", () => exportActiveResult("csv"));
  const expJsonBtn = btn("导出 JSON", "np-btn--sm", () => exportActiveResult("json"));
  expCsvBtn.hidden = true;
  expJsonBtn.hidden = true;
  resActs.append(expCsvBtn, expJsonBtn);
  resHeadRow.append(resTabs, resActs);
  resHead.append(resHeadRow);

  const resBody = node("div", "np-card__body np-card__body--flush");
  const resErrorSlot = node("div", "dbo-slot");
  resErrorSlot.hidden = true;
  const resWrap = node("div", "np-table-wrap");
  const resTable = node("table", "np-table np-table--middle");
  const resThead = document.createElement("thead");
  const resTbody = document.createElement("tbody");
  resTable.append(resThead, resTbody);
  resWrap.append(resTable);
  resBody.append(resErrorSlot, resWrap);
  const resFoot = node("div", "dbo-pager");
  const resMetaEl = node("span", "dbo-muted", "尚未执行查询");
  resFoot.append(resMetaEl);
  resultCard.append(resHead, resBody, resFoot);

  // 历史记录折叠区
  const histDetails = node("details", "np-box dbo-adv-box");
  const histSummary = node("summary", "", "最近执行历史（本地保存，最多 30 条）");
  histDetails.append(histSummary);
  const histBody = node("div", "dbo-adv-box__body dbo-stack");
  histDetails.append(histBody);

  panel.append(card, resultCard, histDetails);

  function insertAtCursor(text) {
    sqlEditor.insertText(text);
  }

  function syncLayout() {
    sidebar.hidden = !showSchema;
    layout.classList.toggle("dbo-sql-layout--with-schema", showSchema);
    toggleSchemaBtn.textContent = showSchema ? "隐藏表结构参考" : "显示表结构参考";
  }

  let allSidebarTables = [];
  sideSearch.addEventListener("input", () => renderSchemaTree());

  function renderSchemaTree() {
    const kw = sideSearch.value.trim().toLowerCase();
    const list = kw ? allSidebarTables.filter((t) => t.name.toLowerCase().includes(kw)) : allSidebarTables;
    const frag = document.createDocumentFragment();
    for (const t of list) {
      const det = node("details", "dbo-schema-item");
      const sum = node("summary", "dbo-mono", t.name);
      sum.title = t.name;
      sum.addEventListener("dblclick", (e) => {
        e.preventDefault();
        insertAtCursor(t.name);
      });
      const colsWrap = node("div", "dbo-schema-cols");
      let colsFetched = false;
      det.addEventListener("toggle", async () => {
        if (!det.open || colsFetched) return;
        colsWrap.textContent = "加载列...";
        try {
          const s = await app.req(`/tables/${encodeURIComponent(t.name)}/schema`);
          colsFetched = true;
          colsWrap.replaceChildren();
          const insertTblBtn = node("button", "dbo-schema-col-btn", `+ 插入表名 ${t.name}`);
          insertTblBtn.type = "button";
          insertTblBtn.style.color = "var(--npa-accent)";
          insertTblBtn.addEventListener("click", () => insertAtCursor(t.name));
          colsWrap.append(insertTblBtn);
          for (const c of s.columns) {
            const b = node("button", "dbo-schema-col-btn", `${c.name} (${c.dataType})`);
            b.type = "button";
            b.addEventListener("click", () => insertAtCursor(c.name));
            colsWrap.append(b);
          }
        } catch {
          colsWrap.textContent = "读取失败";
        }
      });
      det.append(sum, colsWrap);
      frag.append(det);
    }
    sideTree.replaceChildren(frag);
  }

  async function loadMeta() {
    try {
      const catalogTask = (
        app.getSqlCatalog
          ? app.getSqlCatalog()
          : app.req("/sql/catalog").then((c) => {
              app.state.sqlCatalog = c;
              return c;
            })
      ).catch(() => null);

      const [tpls, saved, objs, settings] = await Promise.all([
        app.req("/sql/templates"),
        app.req("/sql/saved"),
        tablesLoaded ? Promise.resolve(null) : app.req("/objects?kind=tables&ownership=all&sort=name"),
        app.state.settings ? Promise.resolve(app.state.settings) : app.req("/settings"),
        catalogTask,
      ]);
      templates = tpls || [];
      savedQueries = saved || [];
      app.state.settings = settings;
      if (!loaded && settings) {
        roChk.checked = Boolean(settings.sqlDefaultReadOnlyGuard);
      }
      if (objs) {
        allSidebarTables = (objs.tables || []).filter((t) => t.kind !== "shadow");
        tablesLoaded = true;
        renderSchemaTree();
      }
      sqlEditor.refreshHighlight();
      renderTemplatesAndSaved();
      renderHistory();
      loaded = true;
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  function renderTemplatesAndSaved() {
    tplSel.replaceChildren(new Option("诊断模板...", ""));
    for (const t of templates) {
      tplSel.append(new Option(`[${t.category}] ${t.title}`, t.id));
    }
    savedSel.replaceChildren(new Option(`常用片段 (${savedQueries.length})...`, ""));
    for (const q of savedQueries) {
      savedSel.append(new Option(q.name, String(q.id)));
    }
  }

  function renderHistory() {
    const items = loadHistory();
    histBody.replaceChildren();
    if (!items.length) {
      histBody.append(node("div", "dbo-muted", "暂无历史记录。"));
      return;
    }
    const bar = node("div", "dbo-row dbo-row--between");
    bar.append(node("span", "dbo-muted", `最近 ${items.length} 条记录`));
    bar.append(
      btn("清空历史", "np-btn--sm", () => {
        localStorage.removeItem(historyKey);
        renderHistory();
      })
    );
    histBody.append(bar);
    for (const h of items) {
      const row = node("div", "dbo-row dbo-row--between");
      const preview = node("button", "dbo-link-btn dbo-mono", h.sql.replace(/\s+/g, " ").slice(0, 90));
      preview.type = "button";
      preview.addEventListener("click", () => {
        sqlEditor.setValue(h.sql);
        sqlEditor.focus();
      });
      const meta = node("div", "dbo-row");
      meta.append(badge(h.ok ? `${h.durationMs}ms` : "失败", h.ok ? "success" : "danger"));
      row.append(preview, meta);
      histBody.append(row);
    }
  }

  let executing = false;

  async function executeSql(mode, confirmed, frozenPayload = null) {
    if (executing && !frozenPayload) return;

    let payload = frozenPayload;
    if (!payload) {
      const selected = sqlEditor.hasSelection()
        ? sqlEditor.getSelectedText()
        : sqlEditor.getValue();
      const sql = selected.trim();
      if (!sql) {
        execStatusSlot.replaceChildren(inlineAlert("请先输入或选中要执行的 SQL 语句。", "warning"));
        return;
      }
      // 冻结完整请求载荷：二次确认时严格重放预检时的同一段 SQL 与选项，防止等待期间改写编辑器导致误执行
      payload = {
        sql,
        mode,
        useTransaction: txChk.checked,
        readOnlyGuard: roChk.checked,
        confirmed: Boolean(confirmed),
      };
    }

    executing = true;
    runBtn.disabled = true;
    dryRunBtn.disabled = true;
    explainBtn.disabled = true;
    execStatusSlot.replaceChildren();

    try {
      const res = await app.rawFetch("/sql/execute", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload),
      });
      const { data, rawText } = await readResponsePayload(res);

      if (res.status === 409 && data?.requiresConfirmation) {
        const detail = (data.dangerWarnings || [])
          .map((w) => `#${w.statementIndex}（第 ${w.startLine} 行）${w.reason}\n${w.snippet}`)
          .join("\n\n");
        const ok = await openConfirmDialog({
          title: "高危 SQL 二次确认",
          message: "检测到可能造成不可逆数据丢失的语句，确认后将立即执行以下预检通过的 SQL：",
          detail,
          danger: true,
          confirmText: "确认执行 SQL",
        });
        if (ok) {
          await executeSql(payload.mode, true, { ...payload, confirmed: true });
        }
        return;
      }

      if (!res.ok) {
        const fmt = formatApiError(data, res.status, rawText);
        const detailText = [fmt.meta, fmt.detail].filter(Boolean).join("\n");
        const copyBtn = btn("复制错误", "np-btn--sm", async () => {
          try {
            await navigator.clipboard?.writeText([fmt.message, detailText].filter(Boolean).join("\n"));
            copyBtn.textContent = "已复制";
            setTimeout(() => (copyBtn.textContent = "复制错误"), 1400);
          } catch {
            // ignore clipboard error
          }
        });
        execStatusSlot.replaceChildren(inlineAlert(fmt.message, "danger", detailText, copyBtn));
        pushHistory(payload.sql, false, 0);
        return;
      }

      lastResponse = data;
      activeResultIdx = Math.max(0, (data.results?.length || 1) - 1);
      pushHistory(payload.sql, data.succeeded, data.totalDurationMs);

      const tone = data.succeeded ? (data.rolledBack ? "info" : "success") : "danger";
      const summary = `共 ${data.totalStatements} 条语句，成功 ${data.succeededStatements} 条，总耗时 ${data.totalDurationMs} ms${data.rolledBack ? "（已回滚）" : ""}${data.cacheRefreshed ? " · 已刷新站点缓存" : ""}`;
      const failed = !data.succeeded ? (data.results || []).find((r) => !r.succeeded) : null;
      const alertDetail = [
        failed ? `语句 #${failed.index}（第 ${failed.startLine} 行）：${failed.errorMessage}` : "",
        data.notice || "",
        (data.cacheWarnings || []).join("；"),
      ]
        .filter(Boolean)
        .join("\n");
      execStatusSlot.replaceChildren(inlineAlert(summary, tone, alertDetail));
      renderResults();
      if (data.succeeded && !data.rolledBack && (data.results || []).some((r) => !r.isQuery && r.succeeded)) {
        app.refreshTree?.();
      }
    } catch (e) {
      execStatusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    } finally {
      if (!frozenPayload) {
        executing = false;
        runBtn.disabled = false;
        dryRunBtn.disabled = false;
        explainBtn.disabled = false;
      }
    }
  }

  function renderResults() {
    if (!lastResponse || !lastResponse.results?.length) {
      resThead.replaceChildren();
      renderEmptyRow(resTbody, 1, "无执行结果。");
      expCsvBtn.hidden = true;
      expJsonBtn.hidden = true;
      return;
    }

    resTabs.replaceChildren();
    lastResponse.results.forEach((r, idx) => {
      const lbl = `#${r.index} ${r.verb}${r.isQuery ? ` (${r.rows.length}行)` : ` (${r.affectedRows}受影响)`}${r.succeeded ? "" : " ✕"}`;
      const b = btn(lbl, idx === activeResultIdx ? "np-btn--primary np-btn--sm" : "np-btn--sm", () => {
        activeResultIdx = idx;
        renderResults();
      });
      resTabs.append(b);
    });

    const cur = lastResponse.results[activeResultIdx] || lastResponse.results[0];
    const resetResultLayout = () => {
      resTable.querySelectorAll(":scope > colgroup").forEach((cg) => cg.remove());
      resTable.classList.remove("dbo-table--fixed");
      resTable.style.width = "";
    };
    if (!cur.succeeded) {
      resetResultLayout();
      resThead.replaceChildren();
      resTbody.replaceChildren();
      resWrap.hidden = true;
      resErrorSlot.hidden = false;

      const errBox = node("div", "dbo-sql-error");
      const errHead = node("div", "dbo-sql-error__head");
      const errTitleWrap = node("div", "dbo-row");
      errTitleWrap.append(node("strong", "", `第 #${cur.index} 条语句执行失败（第 ${cur.startLine} 行 · ${cur.verb}）`));
      if (cur.errorCode) errTitleWrap.append(badge(`code=${cur.errorCode}`, "danger"));
      if (cur.sqlState && cur.sqlState !== cur.errorCode) errTitleWrap.append(badge(cur.sqlState, "warning"));
      if (cur.exceptionType) errTitleWrap.append(badge(cur.exceptionType, ""));

      const copyText = [
        `语句 #${cur.index}（第 ${cur.startLine} 行 · ${cur.verb}）`,
        cur.errorDetail || cur.errorMessage || "",
        cur.failedSql ? `SQL:\n${cur.failedSql}` : "",
      ]
        .filter(Boolean)
        .join("\n\n");
      const copyBtn = btn("复制错误详情", "np-btn--sm", async () => {
        try {
          await navigator.clipboard?.writeText(copyText);
          copyBtn.textContent = "已复制";
          setTimeout(() => (copyBtn.textContent = "复制错误详情"), 1400);
        } catch {
          // ignore clipboard error
        }
      });
      errHead.append(errTitleWrap, copyBtn);

      const errPre = node("pre", "dbo-sql-error__pre", cur.errorDetail || cur.errorMessage || "未知错误");
      errBox.append(errHead, errPre);
      if (cur.failedSql) {
        errBox.append(node("div", "dbo-sql-error__label", "失败语句"), node("pre", "dbo-sql-error__sql", cur.failedSql));
      }
      resErrorSlot.replaceChildren(errBox);
      resMetaEl.textContent = `耗时 ${cur.durationMs} ms`;
      expCsvBtn.hidden = true;
      expJsonBtn.hidden = true;
      return;
    }

    resErrorSlot.replaceChildren();
    resErrorSlot.hidden = true;
    resWrap.hidden = false;

    if (!cur.isQuery || !cur.columns?.length) {
      resetResultLayout();
      resThead.replaceChildren();
      renderEmptyRow(resTbody, 1, `语句 ${cur.verb} 执行成功，受影响行数：${cur.affectedRows}（耗时 ${cur.durationMs} ms）。`);
      resMetaEl.textContent = `影响 ${cur.affectedRows} 行 · ${cur.durationMs} ms`;
      expCsvBtn.hidden = true;
      expJsonBtn.hidden = true;
      return;
    }

    const hr = document.createElement("tr");
    for (const c of cur.columns) {
      const th = node("th", "dbo-mono dbo-nowrap", c.name);
      th.dataset.colKey = c.name;
      hr.append(th);
    }
    resThead.replaceChildren(hr);

    if (!cur.rows.length) {
      renderEmptyRow(resTbody, cur.columns.length, "查询返回 0 行结果。");
    } else {
      const frag = document.createDocumentFragment();
      for (const row of cur.rows) {
        const tr = document.createElement("tr");
        row.forEach((val, ci) => {
          const td = document.createElement("td");
          if (val === null || val === undefined) {
            td.append(node("span", "dbo-null", "NULL"));
          } else {
            const div = node("div", "dbo-cell-preview dbo-mono", val);
            div.addEventListener("click", () => openCellViewerDialog({ title: cur.columns[ci].name, value: val, isJson: val.startsWith("{") || val.startsWith("[") }));
            td.append(div);
          }
          tr.append(td);
        });
        frag.append(tr);
      }
      resTbody.replaceChildren(frag);
    }

    expCsvBtn.hidden = false;
    expJsonBtn.hidden = false;
    resMetaEl.textContent = `返回 ${cur.rows.length} 行${cur.truncated ? "（已达单次结果上限并截断，请加 LIMIT 或使用导出）" : ""} · 耗时 ${cur.durationMs} ms`;
    attachColumnResizers(resTable, { skipCheckCol: false, skipLastCol: false });
  }

  function exportActiveResult(fmt) {
    const cur = lastResponse?.results?.[activeResultIdx];
    if (!cur || !cur.columns?.length) return;
    exportRowsToClientFile(cur.columns, cur.rows, fmt, `sql-result-${cur.index}`);
  }

  async function saveCurrentSnippet() {
    const sql = sqlEditor.getValue().trim();
    if (!sql) {
      app.showNotice("请先输入要收藏的 SQL 内容。", "warning");
      return;
    }
    const { dlg, body: b, foot: f, close, isClosed } = createDialogShell("收藏常用 SQL 片段", false);
    b.classList.add("dbo-stack");
    const nameInput = node("input", "np-input");
    nameInput.placeholder = "例如：排查超大正文 Top 20";
    const descInput = node("input", "np-input");
    descInput.placeholder = "备注说明（可选）";
    b.append(node("label", "dbo-field__label", "片段名称"), nameInput, node("label", "dbo-field__label", "备注"), descInput);
    const ok = btn("保存片段", "np-btn--primary", async () => {
      if (!nameInput.value.trim()) return;
      ok.disabled = true;
      try {
        await app.req("/sql/saved", { method: "POST", body: { name: nameInput.value.trim(), sql, description: descInput.value.trim() || null } });
        close(false);
        app.showNotice("已收藏至常用 SQL 片段。", "success");
        void loadMeta();
      } catch (e) {
        if (!isClosed()) app.showNotice(errMessage(e), "danger");
      } finally {
        if (!isClosed()) ok.disabled = false;
      }
    });
    f.append(btn("取消", "", () => close(false)), ok);
    dlg.showModal();
    nameInput.focus();
  }

  async function deleteSelectedSnippet() {
    const id = Number(savedSel.value);
    if (!id) {
      app.showNotice("请先在下拉框中选择要删除的收藏片段。", "warning");
      return;
    }
    const ok = await openConfirmDialog({ title: "删除常用片段", message: "确认删除当前选中的 SQL 片段？", danger: true });
    if (!ok) return;
    try {
      await app.req(`/sql/saved/${id}`, { method: "DELETE" });
      app.showNotice("已删除收藏片段。", "success");
      await loadMeta();
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  renderEmptyRow(resTbody, 1, "在上方输入 SQL 并点击「执行 SQL」（或按 Ctrl/Cmd + Enter）。");

  return {
    activate(params = {}) {
      if (params.prefillSql) {
        sqlEditor.setValue(params.prefillSql);
      }
      loadMeta();
    },
    insertText(text) {
      insertAtCursor(text);
    },
    focusEditor() {
      sqlEditor.focus();
    },
    refreshHighlight() {
      sqlEditor.refreshHighlight();
    },
    dispose() {
      sqlEditor.dispose();
    },
  };
}
