import { openConfirmDialog, openStaleDraftsPreviewDialog } from "./dialogs.js";
import {
  WORKBENCH_PATH,
  badge,
  btn,
  errMessage,
  formatBytes,
  formatDate,
  formatNumber,
  inlineAlert,
  node,
  renderEmptyRow,
  renderSkelRows,
  workbenchUrl,
} from "./shared.js";

export function createOverviewTab(panel, app) {
  let loaded = false;
  let seq = 0;
  let overviewData = null;
  let scanData = null;
  const selectedIds = new Set();

  // 1. 4 列 KPI
  const kpiGrid = node("div", "np-kpi-grid");
  const kpis = [
    createKpi("数据库引擎"),
    createKpi("数据库体积"),
    createKpi("数据表与记录"),
    createKpi("最近手动清理"),
  ];
  for (const k of kpis) kpiGrid.append(k.el);

  // 2. 独立全屏数据库工作台入口卡片（仅 dbo:manage 可见）
  const launcherSlot = node("div", "dbo-slot");
  if (app.canManage) {
    const launchCard = node("section", "np-card dbo-wb-launcher");
    const launchBody = node("div", "np-card__body dbo-wb-launcher__body");
    const launchInfo = node("div", "dbo-wb-launcher__info");
    launchInfo.append(
      node("h2", "np-card__title", "独立数据库工作台"),
      node(
        "p",
        "np-card__desc",
        "新标签页全屏打开，支持表管理、SQL 查询、全库搜索与导入导出。"
      )
    );
    const launchActs = node("div", "dbo-wb-launcher__actions");
    const mkWbLink = (label, href, primary = false) => {
      const a = node("a", primary ? "np-btn np-btn--primary" : "np-btn np-btn--sm", label);
      a.href = href;
      a.target = "_blank";
      a.rel = "noopener";
      a.dataset.enhanceNav = "false";
      return a;
    };
    const quickLinks = node("div", "dbo-row");
    quickLinks.append(
      mkWbLink("SQL 控制台 ↗", workbenchUrl({ tab: "sql" })),
      mkWbLink("数据表总览 ↗", workbenchUrl({ tab: "objects" })),
      mkWbLink("全库搜索 ↗", workbenchUrl({ tab: "search" })),
      mkWbLink("导入与导出 ↗", workbenchUrl({ tab: "transfer" }))
    );
    launchActs.append(mkWbLink("打开独立工作台 ↗", WORKBENCH_PATH, true), quickLinks);
    launchBody.append(launchInfo, launchActs);
    launchCard.append(launchBody);
    launcherSlot.append(launchCard);
  }

  // 3. 智能清理卡片（固定表格框架）
  const cleanCard = node("section", "np-card");
  const cleanHead = node("div", "np-card__head");
  const cleanHeadRow = node("div", "dbo-row dbo-row--between");
  const cleanTitleWrap = node("div");
  cleanTitleWrap.append(node("h2", "np-card__title", "NetPress 智能清理"));
  cleanTitleWrap.append(node("p", "np-card__desc", "扫描并手动清理冗余数据，默认仅勾选常规安全项。"));

  const cleanActions = node("div", "dbo-head-actions");
  const rescanBtn = btn("重新扫描", "", () => refreshAll());
  const runCleanBtn = btn("执行所选清理", "np-btn--primary", runCleanup);
  cleanActions.append(rescanBtn, runCleanBtn);
  cleanHeadRow.append(cleanTitleWrap, cleanActions);
  cleanHead.append(cleanHeadRow);

  const cleanResultSlot = node("div", "dbo-slot");
  const cleanBody = node("div", "np-card__body np-card__body--flush");
  const cleanWrap = node("div", "np-table-wrap");
  const cleanTable = node("table", "np-table np-table--middle");
  const cleanThead = document.createElement("thead");
  const headRow = document.createElement("tr");
  const checkAllTh = node("th", "np-col-check");
  const checkAllInput = document.createElement("input");
  checkAllInput.type = "checkbox";
  checkAllInput.setAttribute("aria-label", "全选可清理项");
  checkAllTh.append(checkAllInput);
  headRow.append(
    checkAllTh,
    node("th", "", "清理项"),
    node("th", "dbo-nowrap", "风险级别"),
    node("th", "dbo-nowrap", "目标表"),
    node("th", "dbo-nowrap", "可清理条数"),
    node("th", "dbo-nowrap", "估算占用"),
    node("th", "dbo-nowrap", "操作")
  );
  cleanThead.append(headRow);
  const cleanTbody = document.createElement("tbody");
  cleanTable.append(cleanThead, cleanTbody);
  cleanWrap.append(cleanTable);
  cleanBody.append(cleanWrap);

  const cleanFoot = node("div", "dbo-pager");
  const cleanSummaryEl = node("span", "dbo-muted", "正在扫描...");
  const cleanFootRight = node("div", "dbo-pager__right");
  if (app.canManage) {
    cleanFootRight.append(btn("调整保留策略", "np-btn--sm", () => app.navigate("settings", {}, true)));
  }
  cleanFoot.append(cleanSummaryEl, cleanFootRight);
  cleanCard.append(cleanHead, cleanResultSlot, cleanBody, cleanFoot);

  // 3. 疑似残留插件数据槽位（无残留时完全折叠）
  const orphanSlot = node("div", "dbo-slot");

  // 4. 数据库引擎维护卡片
  const maintCard = node("section", "np-card");
  const maintHead = node("div", "np-card__head");
  const maintHeadRow = node("div", "dbo-row dbo-row--between");
  const maintTitleWrap = node("div");
  maintTitleWrap.append(node("h2", "np-card__title", "引擎维护与站点协同"));
  maintTitleWrap.append(node("p", "np-card__desc", "执行当前引擎的空间回收、统计更新或完整性校验。"));
  const maintExtraActions = node("div", "dbo-head-actions");
  const cacheBtn = btn("刷新站点缓存", "", runCacheInvalidate);
  const searchRebuildBtn = btn("重建全文索引", "", runRebuildSearch);
  searchRebuildBtn.hidden = true;
  maintExtraActions.append(cacheBtn, searchRebuildBtn);
  maintHeadRow.append(maintTitleWrap, maintExtraActions);
  maintHead.append(maintHeadRow);

  const maintBody = node("div", "np-card__body dbo-stack");
  const maintResultSlot = node("div", "dbo-slot");
  const maintGrid = node("div", "dbo-tile-grid");
  const paramsDetails = node("details", "np-box dbo-adv-box");
  paramsDetails.append(node("summary", "", "引擎核心运行参数"));
  const paramsBody = node("div", "dbo-adv-box__body");
  paramsDetails.append(paramsBody);

  maintBody.append(maintResultSlot, maintGrid, paramsDetails);
  maintCard.append(maintHead, maintBody);

  panel.append(kpiGrid, launcherSlot, cleanCard, orphanSlot, maintCard);

  checkAllInput.addEventListener("change", () => {
    if (!scanData) return;
    selectedIds.clear();
    if (checkAllInput.checked) {
      for (const it of scanData.items) {
        if (it.group === "safe") selectedIds.add(it.id);
      }
    }
    renderCleanupTable();
  });

  function createKpi(label) {
    const el = node("div", "np-kpi");
    const lbl = node("div", "np-kpi__label", label);
    const val = node("div", "np-kpi__value dbo-num", "—");
    const sub = node("div", "np-kpi__sub", "加载中...");
    el.append(lbl, val, sub);
    return { el, val, sub };
  }

  function renderKpis(ov) {
    const st = ov.stats;
    app.state.engine = st.engineName || "sqlite";
    app.state.maintenanceActions = ov.maintenanceActions || [];
    kpis[0].val.textContent = `${st.engineLabel} ${st.version}`;
    kpis[0].sub.textContent = st.modeSummary ? `${st.databaseName} · ${st.modeSummary}` : st.databaseName;

    kpis[1].val.textContent = formatBytes(st.totalBytes);
    const sizeNotes = [];
    if (st.walBytes !== null && st.walBytes !== undefined) sizeNotes.push(`WAL ${formatBytes(st.walBytes)}`);
    if (st.reclaimableBytes) sizeNotes.push(`可回收约 ${formatBytes(st.reclaimableBytes)}`);
    kpis[1].sub.textContent = sizeNotes.length ? sizeNotes.join(" · ") : "数据与索引总占用";

    kpis[2].val.textContent = `${ov.totalTables} 表`;
    const parts = [`核心 ${ov.coreTables}`, `插件 ${ov.pluginTables}`];
    if (ov.suspectedOrphanTables > 0) parts.push(`疑似残留 ${ov.suspectedOrphanTables}`);
    parts.push(`约 ${formatNumber(ov.estimatedTotalRows)} 行`);
    kpis[2].sub.textContent = parts.join(" · ");

    if (ov.lastRun) {
      kpis[3].val.textContent = `${formatNumber(ov.lastRun.totalAffected)} 条`;
      kpis[3].sub.textContent = `${formatDate(ov.lastRun.createdAt, app.locale)} · ${ov.lastRun.actor}`;
    } else {
      kpis[3].val.textContent = "尚未执行";
      kpis[3].sub.textContent = "仅手动触发，无定时任务";
    }

    searchRebuildBtn.hidden = !ov.hasSearchRebuild;
  }

  function renderMaintenance(ov) {
    maintGrid.replaceChildren();
    // 概览页仅展示支持全库执行的维护动作；仅限单表的操作（如 PostgreSQL REINDEX TABLE）置于「表操作」面板
    for (const act of (ov.maintenanceActions || []).filter((a) => !a.requiresTableScope)) {
      const tile = node("div", act.dangerous ? "dbo-tile dbo-tile--danger" : "dbo-tile");
      tile.append(node("div", "dbo-tile__title", act.label));
      tile.append(node("p", "dbo-tile__desc", act.description));
      const foot = node("div", "dbo-tile__foot");
      const execBtn = btn(act.dangerous ? "谨慎执行" : "立即执行", act.dangerous ? "" : "np-btn--primary", () =>
        runMaintenance(act, execBtn)
      );
      foot.append(execBtn);
      tile.append(foot);
      maintGrid.append(tile);
    }

    const wrap = node("div", "np-table-wrap");
    const tbl = node("table", "np-table np-table--middle");
    const thead = document.createElement("thead");
    const hr = document.createElement("tr");
    hr.append(node("th", "", "参数名"), node("th", "", "当前值"), node("th", "", "说明"));
    thead.append(hr);
    const tb = document.createElement("tbody");
    for (const p of ov.stats.parameters || []) {
      const tr = document.createElement("tr");
      tr.append(node("td", "dbo-mono dbo-nowrap", p.name), node("td", "dbo-mono dbo-nowrap", p.value), node("td", "dbo-muted", p.note || ""));
      tb.append(tr);
    }
    tbl.append(thead, tb);
    wrap.append(tbl);
    paramsBody.replaceChildren(wrap);
  }

  function renderCleanupTable() {
    if (!scanData || !scanData.items.length) {
      renderEmptyRow(cleanTbody, 7, "暂无可扫描的清理项。");
      cleanSummaryEl.textContent = "当前没有检测到可清理项";
      runCleanBtn.disabled = true;
      return;
    }

    const frag = document.createDocumentFragment();

    for (const item of scanData.items) {
      const tr = document.createElement("tr");
      const tdChk = node("td", "np-col-check");
      const chk = document.createElement("input");
      chk.type = "checkbox";
      chk.checked = selectedIds.has(item.id);
      chk.addEventListener("change", () => {
        if (chk.checked) selectedIds.add(item.id);
        else selectedIds.delete(item.id);
        updateSelectionSummary();
      });
      tdChk.append(chk);

      const tdTitle = document.createElement("td");
      const titleRow = node("div", "dbo-clean-item__title");
      titleRow.append(node("span", "", item.title));
      if (item.description) {
        const tip = node("span", "dbo-info-tip", "?");
        tip.title = item.description;
        tip.setAttribute("aria-label", item.description);
        tip.tabIndex = 0;
        titleRow.append(tip);
      }
      tdTitle.append(titleRow);

      if (item.policySummary || item.warningNote) {
        const metaRow = node("div", "dbo-muted dbo-clean-item__meta");
        if (item.policySummary) metaRow.append(document.createTextNode(item.policySummary));
        if (item.warningNote) {
          if (item.policySummary) metaRow.append(document.createTextNode(" · "));
          metaRow.append(node("span", "dbo-clean-item__warn", item.warningNote));
        }
        tdTitle.append(metaRow);
      }

      const tdRisk = node("td", "dbo-nowrap");
      tdRisk.append(item.group === "safe" ? badge("常规安全", "success") : badge("谨慎项", "warning"));

      const tdTable = node("td", "dbo-mono dbo-nowrap", item.tableName);
      const tdCount = node("td", "dbo-num dbo-nowrap", formatNumber(item.count));
      const tdBytes = node("td", "dbo-num dbo-nowrap", item.estimatedBytes > 0 ? formatBytes(item.estimatedBytes) : "—");

      const tdAct = node("td", "dbo-nowrap");
      if (item.canPreview && app.canManage) {
        tdAct.append(btn("预览", "np-btn--sm", () => previewStaleDrafts()));
      } else {
        tdAct.append(node("span", "dbo-muted", "—"));
      }

      tr.append(tdChk, tdTitle, tdRisk, tdTable, tdCount, tdBytes, tdAct);
      frag.append(tr);
    }

    cleanTbody.replaceChildren(frag);
    updateSelectionSummary();

    function updateSelectionSummary() {
      let c = 0;
      let b = 0;
      for (const it of scanData.items) {
        if (selectedIds.has(it.id)) {
          c += it.count;
          b += it.estimatedBytes;
        }
      }
      const checkedCount = selectedIds.size;
      runCleanBtn.disabled = checkedCount === 0;
      cleanSummaryEl.textContent = b > 0
        ? `已选 ${checkedCount} 项 · 共 ${formatNumber(c)} 条（约 ${formatBytes(b)}）`
        : `已选 ${checkedCount} 项 · 共 ${formatNumber(c)} 条`;
      cleanSummaryEl.title = "估算为数据内容体积，实际释放磁盘取决于数据库引擎回收策略";
    }
  }

  function renderOrphans(orphans) {
    if (!app.canManage || !orphans || orphans.length === 0) {
      orphanSlot.replaceChildren();
      return;
    }

    const card = node("section", "np-card");
    const head = node("div", "np-card__head");
    head.append(
      node("h2", "np-card__title", `疑似卸载插件残留（${orphans.length}）`),
      node("p", "np-card__desc", "以下标识未匹配到已安装插件，请确认非停用插件后再清理。")
    );
    const body = node("div", "np-card__body dbo-stack");

    for (const orph of orphans) {
      const box = node("div", "dbo-tile");
      const top = node("div", "dbo-row dbo-row--between");
      top.append(node("div", "dbo-tile__title dbo-mono", orph.candidateId), badge("疑似残留", "danger"));
      box.append(top);

      const checks = node("div", "dbo-row");
      const docChk = document.createElement("input");
      docChk.type = "checkbox";
      docChk.checked = false;
      docChk.disabled = orph.documentCount === 0;
      const docLbl = node("label", "np-check");
      docLbl.append(docChk, document.createTextNode(`清理插件文档（${orph.documentCount} 条）`));

      const setChk = document.createElement("input");
      setChk.type = "checkbox";
      setChk.checked = false;
      setChk.disabled = orph.settingCount === 0;
      const setLbl = node("label", "np-check");
      setLbl.append(setChk, document.createTextNode(`清理插件设置（${orph.settingCount} 条）`));
      checks.append(docLbl, setLbl);
      box.append(checks);

      const allTables = [...(orph.tables || []), ...(orph.migrationTables || [])];
      const tableChecks = [];
      if (allTables.length > 0) {
        const grid = node("div", "dbo-check-grid");
        for (const tName of allTables) {
          const l = node("label", "np-check dbo-mono");
          const c = document.createElement("input");
          c.type = "checkbox";
          const span = node("span", "", tName);
          span.title = tName;
          tableChecks.push({ name: tName, input: c });
          l.append(c, span);
          grid.append(l);
        }
        box.append(grid);
      }

      const cleanBtn = btn("清理所选残留", "np-btn--danger np-btn--sm", async () => {
        const dropTables = tableChecks.filter((x) => x.input.checked).map((x) => x.name);
        if (!docChk.checked && !setChk.checked && dropTables.length === 0) {
          app.showNotice("请至少勾选一项要清理的残留数据或数据表。", "warning");
          return;
        }
        const ok = await openConfirmDialog({
          title: `清理疑似残留 · ${orph.candidateId}`,
          message: `确认清理 ${orph.candidateId} 的所选残留数据？${dropTables.length ? `将永久删除 ${dropTables.length} 张数据表。` : ""}`,
          detail: dropTables.length ? `待删除表：\n${dropTables.join("\n")}` : "",
          danger: true,
          confirmText: "确认清理",
          requireText: dropTables.length > 0 ? orph.candidateId : "",
        });
        if (!ok) return;
        cleanBtn.disabled = true;
        try {
          const res = await app.req("/cleanup/orphan-plugin", {
            method: "POST",
            body: {
              candidateId: orph.candidateId,
              deleteDocuments: docChk.checked,
              deleteSettings: setChk.checked,
              dropTables,
            },
          });
          app.showNotice(
            `已清理 ${res.candidateId}：文档 ${res.deletedDocuments} 条，设置 ${res.deletedSettings} 条，删除数据表 ${res.droppedTables.length} 张。`,
            "success"
          );
          await refreshAll();
        } catch (e) {
          app.showNotice(errMessage(e), "danger");
        } finally {
          cleanBtn.disabled = false;
        }
      });

      const foot = node("div", "dbo-tile__foot");
      foot.append(cleanBtn);
      box.append(foot);
      body.append(box);
    }

    card.append(head, body);
    orphanSlot.replaceChildren(card);
  }

  async function refreshAll() {
    const mySeq = ++seq;
    rescanBtn.disabled = true;
    runCleanBtn.disabled = true;
    renderSkelRows(cleanTbody, 7, 5);
    cleanSummaryEl.textContent = "正在扫描...";
    try {
      const [ov, scan] = await Promise.all([app.req("/overview"), app.req("/cleanup/scan")]);
      if (mySeq !== seq || app.isDestroyed()) return;
      overviewData = ov;
      scanData = scan;
      selectedIds.clear();
      for (const it of scan.items) {
        if (it.defaultChecked && it.count > 0) selectedIds.add(it.id);
      }
      renderKpis(ov);
      renderMaintenance(ov);
      renderCleanupTable();
      renderOrphans(scan.suspectedOrphans);
      loaded = true;
      app.state.scanStale = false;
    } catch (e) {
      if (mySeq !== seq || app.isDestroyed()) return;
      renderEmptyRow(cleanTbody, 7, `加载失败：${errMessage(e)}`, btn("重试", "np-btn--sm", () => refreshAll()));
      cleanSummaryEl.textContent = "扫描失败";
    } finally {
      if (mySeq === seq) rescanBtn.disabled = false;
    }
  }

  async function runCleanup() {
    const items = [...selectedIds];
    if (items.length === 0) return;
    const picked = (scanData?.items || []).filter((i) => selectedIds.has(i.id));
    const hasCaution = picked.some((i) => i.group === "caution");
    const ok = await openConfirmDialog({
      title: "确认执行数据库清理",
      message: hasCaution
        ? `即将执行 ${picked.length} 项清理（包含谨慎清理项，删除后不可恢复），确认继续？`
        : `即将执行 ${picked.length} 项常规清理，确认继续？`,
      detail: picked.map((i) => `- ${i.title}（约 ${formatNumber(i.count)} 条）${i.warningNote ? ` · ${i.warningNote}` : ""}`).join("\n"),
      danger: hasCaution,
      confirmText: "开始清理",
    });
    if (!ok) return;

    runCleanBtn.disabled = true;
    rescanBtn.disabled = true;
    cleanResultSlot.replaceChildren();
    try {
      const res = await app.req("/cleanup/execute", { method: "POST", body: { items } });
      const lines = res.results.map((r) => `· ${r.title}：${r.message}`).join("\n");
      const warn = res.cacheWarnings?.length ? `（缓存告警：${res.cacheWarnings.join("；")}）` : "";
      cleanResultSlot.replaceChildren(
        inlineAlert(
          `清理完成：共处理删除 ${formatNumber(res.totalDeleted)} 条，跳过 ${formatNumber(res.totalSkipped)} 条，耗时 ${res.durationMs} ms。${warn}`,
          res.succeeded ? "success" : "warning",
          lines
        )
      );
      await refreshAll();
    } catch (e) {
      cleanResultSlot.replaceChildren(inlineAlert(`清理失败：${errMessage(e)}`, "danger"));
    } finally {
      rescanBtn.disabled = false;
      runCleanBtn.disabled = selectedIds.size === 0;
    }
  }

  async function previewStaleDrafts() {
    try {
      const items = await app.req("/cleanup/preview/stale-drafts");
      openStaleDraftsPreviewDialog(items, app.locale);
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    }
  }

  async function runMaintenance(act, buttonEl) {
    if (act.dangerous) {
      const ok = await openConfirmDialog({
        title: `确认执行：${act.label}`,
        message: act.description,
        danger: true,
        confirmText: "确认执行",
      });
      if (!ok) return;
    }
    buttonEl.disabled = true;
    maintResultSlot.replaceChildren();
    try {
      const res = await app.req("/maintenance/execute", { method: "POST", body: { action: act.id } });
      const detail = (res.details || []).map((d) => `[${d.status}] ${d.target}: ${d.message}`).join("\n");
      maintResultSlot.replaceChildren(
        inlineAlert(`${res.summary}（耗时 ${res.durationMs} ms）`, res.succeeded ? "success" : "warning", detail)
      );
      await refreshAll();
    } catch (e) {
      maintResultSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    } finally {
      buttonEl.disabled = false;
    }
  }

  async function runCacheInvalidate() {
    cacheBtn.disabled = true;
    try {
      const res = await app.req("/cache/invalidate", { method: "POST", body: {} });
      app.showNotice(
        res.succeeded ? "已刷新站点对象缓存、共享缓存与公开页面缓存。" : `部分缓存刷新存在告警：${res.warnings.join("；")}`,
        res.succeeded ? "success" : "warning"
      );
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    } finally {
      cacheBtn.disabled = false;
    }
  }

  async function runRebuildSearch() {
    const ok = await openConfirmDialog({
      title: "重建全站全文索引",
      message: "全量重建站点搜索索引，适用于直接修改内容表后恢复搜索一致性。",
      confirmText: "开始重建",
    });
    if (!ok) return;
    searchRebuildBtn.disabled = true;
    try {
      const res = await app.req("/maintenance/rebuild-search", { method: "POST", body: {} });
      app.showNotice(`全文索引重建完成（${res.provider}）：索引 ${res.indexed} 篇，跳过 ${res.skipped} 篇，耗时 ${res.elapsedMs} ms。`, "success");
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    } finally {
      searchRebuildBtn.disabled = false;
    }
  }

  return {
    activate() {
      if (!loaded || app.state.scanStale) refreshAll();
    },
  };
}
