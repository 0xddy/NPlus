import { openConfirmDialog } from "./dialogs.js";
import { btn, errMessage, formatApiError, inlineAlert, node, readResponsePayload, triggerDownload } from "./shared.js";

export function createTransferTab(panel, app) {
  let tables = [];
  let loaded = false;
  const exportChecked = new Set();

  // ========== 卡片 1：导出与快照 ==========
  const expCard = node("section", "np-card");
  const expHead = node("div", "np-card__head");
  const expHeadRow = node("div", "dbo-row dbo-row--between");
  const expTitle = node("div");
  expTitle.append(
    node("h2", "np-card__title", "数据库导出与快照"),
    node("p", "np-card__desc", "全程流式输出不占峰值内存；自动排除生成列与 SQLite 影子表，导出脚本自带索引、触发器与序列校准。")
  );
  const sqliteSnapBtn = btn("下载 SQLite 一致性快照 (.db)", "np-btn--primary", downloadSqliteSnapshot);
  sqliteSnapBtn.hidden = true;
  expHeadRow.append(expTitle, sqliteSnapBtn);
  expHead.append(expHeadRow);

  const expBody = node("div", "np-card__body dbo-stack");
  const expScopeBar = node("div", "dbo-row");
  expScopeBar.append(
    btn("全选表", "np-btn--sm", () => selectExportTables(() => true)),
    btn("仅核心表", "np-btn--sm", () => selectExportTables((t) => t.ownership === "core")),
    btn("仅插件表", "np-btn--sm", () => selectExportTables((t) => t.ownership.startsWith("plugin"))),
    btn("清空勾选（整库导出）", "np-btn--sm", () => selectExportTables(() => false))
  );
  const expTableGrid = node("div", "dbo-check-grid");

  const mkChk = (label, checked) => {
    const l = node("label", "np-check");
    const i = document.createElement("input");
    i.type = "checkbox";
    i.checked = checked;
    l.append(i, document.createTextNode(label));
    return { l, i };
  };
  const optStruct = mkChk("包含表结构（CREATE TABLE）", true);
  const optData = mkChk("包含表数据（INSERT）", true);
  const optDrop = mkChk("前置 DROP TABLE IF EXISTS", false);
  const optViews = mkChk("包含视图", true);
  const optTrigs = mkChk("包含触发器", true);
  const expOptsRow = node("div", "dbo-row");
  expOptsRow.append(optStruct.l, optData.l, optDrop.l, optViews.l, optTrigs.l);

  const expSqlBtn = btn("流式导出 SQL 脚本 (.sql)", "np-btn--primary", exportSqlDump);
  const expActions = node("div", "dbo-row");
  expActions.append(expSqlBtn);

  // 单表快捷导出行
  const singleBar = node("div", "dbo-row");
  const singleTableSel = node("select", "np-select");
  const singleFmtSel = node("select", "np-select");
  for (const [v, l] of [["csv", "CSV（含 UTF-8 BOM）"], ["json", "JSON 数组"], ["sql", "SQL INSERT"]]) {
    singleFmtSel.append(new Option(l, v));
  }
  const singleExpBtn = btn("导出单表", "", exportSingleTable);
  singleBar.append(node("span", "dbo-muted", "单表导出："), singleTableSel, singleFmtSel, singleExpBtn);

  expBody.append(expScopeBar, expTableGrid, expOptsRow, expActions, singleBar);
  expCard.append(expHead, expBody);

  // ========== 卡片 2：导入（SQL 脚本 + 单表 CSV/JSON） ==========
  const impCard = node("section", "np-card");
  const impHead = node("div", "np-card__head");
  const impHeadRow = node("div", "dbo-row dbo-row--between");
  impHeadRow.append(node("h2", "np-card__title", "数据导入"));
  const impModeBtns = node("div", "dbo-row");
  let impKind = "sql";
  const sqlModeBtn = btn("SQL 脚本导入 (.sql)", "np-btn--primary np-btn--sm", () => switchImportKind("sql"));
  const tabModeBtn = btn("单表 CSV / JSON 导入", "np-btn--sm", () => switchImportKind("tabular"));
  impModeBtns.append(sqlModeBtn, tabModeBtn);
  impHeadRow.append(impModeBtns);
  impHead.append(impHeadRow);

  const impBody = node("div", "np-card__body dbo-stack");
  const impStatusSlot = node("div", "dbo-slot");

  // SQL 导入区
  const sqlImpWrap = node("div", "dbo-stack");
  const sqlFileRow = node("div", "dbo-row");
  const sqlFileInput = document.createElement("input");
  sqlFileInput.type = "file";
  sqlFileInput.accept = ".sql,.txt";
  const sqlModeSel = node("select", "np-select");
  sqlModeSel.append(
    new Option("单事务执行（首错即回滚，推荐）", "single_transaction"),
    new Option("逐条独立执行（遇错继续并统计）", "continue_on_error")
  );
  sqlFileRow.append(sqlFileInput, sqlModeSel);

  const sqlPaste = node("textarea", "np-textarea dbo-sql-editor");
  sqlPaste.rows = 5;
  sqlPaste.placeholder = "也可直接粘贴多条 SQL 脚本（与上传文件二选一，优先使用上传文件）...";

  const sqlImpBtns = node("div", "dbo-row");
  const previewSqlBtn = btn("预检脚本统计", "", () => runSqlImport(true));
  const execSqlImpBtn = btn("执行 SQL 导入", "np-btn--primary", () => runSqlImport(false));
  sqlImpBtns.append(previewSqlBtn, execSqlImpBtn);
  sqlImpWrap.append(sqlFileRow, sqlPaste, sqlImpBtns);

  // CSV/JSON 单表导入区
  const tabImpWrap = node("div", "dbo-stack");
  tabImpWrap.hidden = true;
  const tabTopRow = node("div", "dbo-row");
  const tabTargetSel = node("select", "np-select");
  const tabFileInput = document.createElement("input");
  tabFileInput.type = "file";
  tabFileInput.accept = ".csv,.json";
  const tabConflictSel = node("select", "np-select");
  tabConflictSel.append(
    new Option("普通插入（遇冲突报错回滚）", "insert"),
    new Option("仅忽略唯一键重复行", "ignore"),
    new Option("按主键覆盖更新（Upsert）", "upsert")
  );
  const tabPreviewBtn = btn("解析列与样本", "", runTabularPreview);
  tabTopRow.append(tabTargetSel, tabFileInput, tabConflictSel, tabPreviewBtn);

  const mappingSlot = node("div", "dbo-slot");
  tabImpWrap.append(tabTopRow, mappingSlot);

  let previewSeq = 0;
  const invalidatePreview = () => {
    previewSeq++;
    mappingSlot.replaceChildren();
    impStatusSlot.replaceChildren();
  };
  tabFileInput.addEventListener("change", invalidatePreview);
  tabTargetSel.addEventListener("change", invalidatePreview);

  impBody.append(impStatusSlot, sqlImpWrap, tabImpWrap);
  impCard.append(impHead, impBody);

  panel.append(expCard, impCard);

  function switchImportKind(k) {
    impKind = k;
    sqlModeBtn.className = k === "sql" ? "np-btn np-btn--primary np-btn--sm" : "np-btn np-btn--sm";
    tabModeBtn.className = k === "tabular" ? "np-btn np-btn--primary np-btn--sm" : "np-btn np-btn--sm";
    sqlImpWrap.hidden = k !== "sql";
    tabImpWrap.hidden = k !== "tabular";
    impStatusSlot.replaceChildren();
  }

  function selectExportTables(predicate) {
    exportChecked.clear();
    for (const t of tables) {
      if (predicate(t)) exportChecked.add(t.name);
    }
    renderTableSelectors();
  }

  function renderTableSelectors() {
    expTableGrid.replaceChildren();
    singleTableSel.replaceChildren();
    tabTargetSel.replaceChildren();
    for (const t of tables) {
      const l = node("label", "np-check dbo-mono");
      const c = document.createElement("input");
      c.type = "checkbox";
      c.checked = exportChecked.has(t.name);
      c.addEventListener("change", () => {
        if (c.checked) exportChecked.add(t.name);
        else exportChecked.delete(t.name);
      });
      const labelText = node("span", "", t.name);
      labelText.title = t.name;
      l.append(c, labelText);
      expTableGrid.append(l);

      singleTableSel.append(new Option(t.name, t.name));
      tabTargetSel.append(new Option(t.name, t.name));
    }
  }

  sqliteSnapBtn.hidden = true;

  async function loadTables() {
    await app.ensureBootstrapped?.();
    if (app.isDestroyed()) return;
    sqliteSnapBtn.hidden = app.state.engine !== "sqlite";
    if (loaded) return;
    try {
      const res = await app.req("/objects?kind=tables&ownership=all&sort=name");
      if (app.isDestroyed()) return;
      tables = (res.tables || []).filter((t) => t.kind === "table");
      loaded = true;
      renderTableSelectors();
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  async function downloadSqliteSnapshot() {
    sqliteSnapBtn.disabled = true;
    try {
      await triggerDownload(app.rawFetch, "/transfer/export/sqlite-snapshot", { method: "POST" }, "netpress-sqlite.db");
      app.showNotice("SQLite 在线一致性快照已开始下载。", "success");
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    } finally {
      sqliteSnapBtn.disabled = false;
    }
  }

  async function exportSqlDump() {
    expSqlBtn.disabled = true;
    try {
      // 全选所有表或未勾选任何表时统一传 tables: null（整库模式，自动涵盖 FTS5 虚表与视图）
      const isFullDb = exportChecked.size === 0 || (tables.length > 0 && exportChecked.size >= tables.length);
      const payload = {
        tables: isFullDb ? null : [...exportChecked],
        includeStructure: optStruct.i.checked,
        includeData: optData.i.checked,
        includeDropTable: optDrop.i.checked,
        includeViews: optViews.i.checked,
        includeTriggers: optTrigs.i.checked,
      };
      await triggerDownload(
        app.rawFetch,
        "/transfer/export/sql",
        { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(payload) },
        "netpress-db.sql"
      );
      app.showNotice("SQL 导出已开始下载。", "success");
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    } finally {
      expSqlBtn.disabled = false;
    }
  }

  async function exportSingleTable() {
    const tableName = singleTableSel.value;
    if (!tableName) return;
    const format = singleFmtSel.value;
    singleExpBtn.disabled = true;
    try {
      await triggerDownload(
        app.rawFetch,
        "/transfer/export/table",
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ tableName, format, includeBom: true, preventCsvFormula: true }),
        },
        `${tableName}.${format}`
      );
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    } finally {
      singleExpBtn.disabled = false;
    }
  }

  async function runSqlImport(previewOnly) {
    const file = sqlFileInput.files?.[0];
    const text = sqlPaste.value.trim();
    if (!file && !text) {
      impStatusSlot.replaceChildren(inlineAlert("请先选择 .sql 文件或粘贴 SQL 脚本。", "warning"));
      return;
    }

    if (!previewOnly) {
      const ok = await openConfirmDialog({
        title: "确认执行 SQL 脚本导入",
        message: `即将以「${sqlModeSel.options[sqlModeSel.selectedIndex].text}」模式导入 ${file ? file.name : "粘贴脚本"}，建议提前下载快照备份。确认继续？`,
        danger: true,
        confirmText: "开始导入",
      });
      if (!ok) return;
    }

    const fd = new FormData();
    fd.append("previewOnly", previewOnly ? "true" : "false");
    fd.append("mode", sqlModeSel.value);
    if (file) fd.append("file", file);
    else fd.append("sql", text);

    previewSqlBtn.disabled = true;
    execSqlImpBtn.disabled = true;
    impStatusSlot.replaceChildren();
    try {
      const res = await app.rawFetch("/transfer/import/sql", { method: "POST", body: fd });
      const { data, rawText } = await readResponsePayload(res);
      if (!res.ok) {
        const fmt = formatApiError(data, res.status, rawText);
        throw new Error([fmt.message, fmt.meta ? `[${fmt.meta}]` : "", fmt.detail].filter(Boolean).join("\n"));
      }

      if (data.previewOnly) {
        const previewText = (data.previewSnippets || []).map((s, i) => `${i + 1}. ${s}`).join("\n");
        impStatusSlot.replaceChildren(
          inlineAlert(
            `预检完成：共 ${data.totalStatements} 条语句（写语句 ${data.writeStatements} 条，高危语句 ${data.dangerStatements} 条）。`,
            data.dangerStatements > 0 ? "warning" : "info",
            previewText
          )
        );
      } else {
        const errText = (data.errors || []).map((e) => `#${e.statementIndex}（第 ${e.startLine} 行）${e.message}`).join("\n");
        impStatusSlot.replaceChildren(
          inlineAlert(
            `导入${data.succeeded ? "成功" : "结束（含错误）"}：共 ${data.totalStatements} 条，成功 ${data.succeededStatements}，失败 ${data.failedStatements}${data.rolledBack ? "，已回滚事务" : ""}，耗时 ${data.durationMs} ms。`,
            data.succeeded ? "success" : "danger",
            errText
          )
        );
      }
    } catch (e) {
      impStatusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    } finally {
      previewSqlBtn.disabled = false;
      execSqlImpBtn.disabled = false;
    }
  }

  async function runTabularPreview() {
    const file = tabFileInput.files?.[0];
    const tableName = tabTargetSel.value;
    if (!file || !tableName) {
      impStatusSlot.replaceChildren(inlineAlert("请选择目标表与 CSV/JSON 文件。", "warning"));
      return;
    }
    const mySeq = ++previewSeq;
    const format = file.name.toLowerCase().endsWith(".json") ? "json" : "csv";
    const fd = new FormData();
    fd.append("tableName", tableName);
    fd.append("format", format);
    fd.append("file", file);

    tabPreviewBtn.disabled = true;
    impStatusSlot.replaceChildren();
    mappingSlot.replaceChildren();
    try {
      const res = await app.rawFetch("/transfer/import/tabular/preview", { method: "POST", body: fd });
      const { data, rawText } = await readResponsePayload(res);
      if (mySeq !== previewSeq || app.isDestroyed()) return;
      if (!res.ok) {
        const fmt = formatApiError(data, res.status, rawText);
        throw new Error([fmt.message, fmt.meta ? `[${fmt.meta}]` : "", fmt.detail].filter(Boolean).join("\n"));
      }
      renderTabularMapping(data, file, format);
    } catch (e) {
      if (mySeq !== previewSeq || app.isDestroyed()) return;
      impStatusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    } finally {
      if (mySeq === previewSeq) tabPreviewBtn.disabled = false;
    }
  }

  function renderTabularMapping(preview, file, format) {
    const wrap = node("div", "dbo-stack");
    const tbl = node("table", "np-table np-table--middle");
    const thead = document.createElement("thead");
    const hr = document.createElement("tr");
    hr.append(node("th", "", "源文件列"), node("th", "", "映射到目标可写列"), node("th", "", "首行样本值"));
    thead.append(hr);
    const tbody = document.createElement("tbody");

    const suggested = new Map((preview.suggestedMappings || []).map((m) => [m.sourceColumn, m.targetColumn]));
    const selects = [];
    preview.sourceColumns.forEach((src, i) => {
      const tr = document.createElement("tr");
      const sel = node("select", "np-select");
      sel.append(new Option("（跳过不导入）", ""));
      for (const tc of preview.targetWritableColumns) {
        const opt = new Option(tc, tc);
        if (suggested.get(src) === tc) opt.selected = true;
        sel.append(opt);
      }
      selects.push({ src, sel });
      const sample = preview.sampleRows?.[0]?.[i] ?? "";
      tr.append(node("td", "dbo-mono", src), node("td", "", ""), node("td", "dbo-mono dbo-muted", String(sample).slice(0, 80)));
      tr.children[1].append(sel);
      tbody.append(tr);
    });
    tbl.append(thead, tbody);

    const execBtn = btn(`开始导入到 ${preview.tableName}`, "np-btn--primary", async () => {
      const mappings = selects.filter((s) => s.sel.value).map((s) => ({ sourceColumn: s.src, targetColumn: s.sel.value }));
      if (!mappings.length) {
        impStatusSlot.replaceChildren(inlineAlert("请至少映射一列。", "warning"));
        return;
      }
      execBtn.disabled = true;
      impStatusSlot.replaceChildren();
      try {
        const fd = new FormData();
        fd.append("tableName", preview.tableName);
        fd.append("format", format);
        fd.append("conflictMode", tabConflictSel.value);
        fd.append("mappings", JSON.stringify(mappings));
        fd.append("file", file);
        const res = await app.rawFetch("/transfer/import/tabular/execute", { method: "POST", body: fd });
        const { data, rawText } = await readResponsePayload(res);
        if (!res.ok) {
          const fmt = formatApiError(data, res.status, rawText);
          throw new Error([fmt.message, fmt.meta ? `[${fmt.meta}]` : "", fmt.detail].filter(Boolean).join("\n"));
        }
        const errText = (data.errors || []).map((e) => `第 ${e.rowNumber} 行：${e.message}`).join("\n");
        const warnText = (data.cacheWarnings || []).length ? `缓存告警：${data.cacheWarnings.join("；")}` : "";
        const countSummary = data.upsertCountsCombined
          ? `新增或更新 ${data.insertedRows + data.updatedRows}，跳过 ${data.skippedRows}`
          : `新增 ${data.insertedRows}，更新 ${data.updatedRows}，忽略重复 ${data.skippedRows}`;
        impStatusSlot.replaceChildren(
          inlineAlert(
            `导入${data.succeeded ? "完成" : "失败并已回滚"}：读取 ${data.totalRows} 行，${countSummary}，耗时 ${data.durationMs} ms。`,
            data.succeeded ? (warnText ? "warning" : "success") : "danger",
            [errText, warnText].filter(Boolean).join("\n")
          )
        );
      } catch (e) {
        impStatusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
      } finally {
        execBtn.disabled = false;
      }
    });

    const tblWrap = node("div", "np-table-wrap");
    tblWrap.append(tbl);
    const btnRow = node("div", "dbo-row");
    btnRow.append(execBtn);
    wrap.append(tblWrap, btnRow);
    mappingSlot.replaceChildren(wrap);
  }

  return {
    activate() {
      loadTables();
    },
  };
}
