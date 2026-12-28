import {
  DEFAULT_DBO_SETTINGS,
  badge,
  btn,
  errMessage,
  formatBytes,
  formatDate,
  formatNumber,
  node,
  renderEmptyRow,
  renderSkelRows,
} from "./shared.js";

export function createSettingsTab(panel, app) {
  let loaded = false;

  // 1. 设置表单卡片（全表单如实回显，对齐 AGENTS.md .np-fieldset.np-settings）
  const formCard = node("section", "np-card");
  const formHead = node("div", "np-card__head");
  formHead.append(
    node("h2", "np-card__title", "清理保留策略与工具设置"),
    node("p", "np-card__desc", "调整清理保留阈值与工具偏好；清理操作均在概览页手动触发。")
  );

  const formBody = node("div", "np-card__body dbo-form");
  const fields = {};

  function addNumRow(fs, key, label, hint, min, max) {
    const row = node("div", "np-settings__row");
    const lbl = node("div", "np-settings__label");
    lbl.append(node("label", "", label));
    const ctrl = node("div", "np-settings__control");
    const inp = node("input", "np-input dbo-input-sm dbo-num");
    inp.type = "number";
    inp.min = String(min);
    inp.max = String(max);
    ctrl.append(inp);
    if (hint) ctrl.append(node("div", "dbo-muted", hint));
    row.append(lbl, ctrl);
    fs.append(row);
    fields[key] = inp;
  }

  function addCheckRow(fs, key, label, hint) {
    const row = node("div", "np-settings__row");
    const lbl = node("div", "np-settings__label");
    lbl.append(node("span", "", label));
    const ctrl = node("div", "np-settings__control");
    const wrap = node("label", "np-switch");
    const inp = document.createElement("input");
    inp.type = "checkbox";
    wrap.append(inp, node("span", "np-switch__track"));
    ctrl.append(wrap);
    if (hint) ctrl.append(node("div", "dbo-muted", hint));
    row.append(lbl, ctrl);
    fs.append(row);
    fields[key] = inp;
  }

  // 主设置组：核心清理与常用偏好
  const mainFs = node("fieldset", "np-fieldset np-settings");
  addNumRow(mainFs, "keepRevisionsPerContent", "每篇内容保留修订数", "每篇至少保留的最新版本数。", 0, 200);
  addNumRow(mainFs, "revisionRetentionDays", "历史修订保留天数", "仅清理早于此天数的超额修订。", 0, 3650);
  addNumRow(mainFs, "autosaveRetentionDays", "自动保存保留天数", "", 0, 365);

  const pageSizeRow = node("div", "np-settings__row");
  pageSizeRow.append(node("div", "np-settings__label", "数据表默认每页条数"));
  const psCtrl = node("div", "np-settings__control");
  const psSel = node("select", "np-select dbo-input-sm");
  for (const n of [20, 50, 100, 200]) psSel.append(new Option(`${n} 条`, String(n)));
  psCtrl.append(psSel);
  pageSizeRow.append(psCtrl);
  mainFs.append(pageSizeRow);
  fields.defaultPageSize = psSel;

  addCheckRow(mainFs, "maskSensitiveColumnsByDefault", "敏感凭据列默认掩码", "浏览敏感表时默认掩码隐藏哈希与密钥，可在工具栏切换。");
  addCheckRow(mainFs, "sqlDefaultReadOnlyGuard", "SQL 控制台默认只读保护", "开启后进入 SQL 控制台默认启用只读保护。");
  addCheckRow(mainFs, "autoInvalidateCacheOnWrite", "直接写库后自动刷新缓存", "直接改数据、改结构、写 SQL 或导入后自动刷新站点缓存。");

  // 折叠高级参数区（AGENTS.md 推荐分层克制）
  const advDetails = node("details", "np-box dbo-adv-box");
  const advSummary = node("summary", "");
  const advStatusBadge = badge("推荐默认", "success");
  advSummary.append(document.createTextNode("更多保留天数与执行护栏参数 "), advStatusBadge);
  advDetails.append(advSummary);
  const advBody = node("div", "dbo-adv-box__body");
  const advFs = node("fieldset", "np-fieldset np-settings");
  const advKeys = [
    "spamCommentRetentionDays",
    "trashedCommentRetentionDays",
    "pendingCommentRetentionDays",
    "succeededJobRetentionDays",
    "deadJobRetentionDays",
    "expiredTokenGraceDays",
    "staleDraftRetentionDays",
    "slugHistoryRetentionDays",
    "auditLogRetentionDays",
    "sqlTimeoutSeconds",
    "sqlMaxRows",
    "importMaxFileMb",
  ];
  addNumRow(advFs, "spamCommentRetentionDays", "垃圾评论保留天数（0=全部）", "", 0, 3650);
  addNumRow(advFs, "trashedCommentRetentionDays", "回收站评论保留天数（0=全部）", "", 0, 3650);
  addNumRow(advFs, "pendingCommentRetentionDays", "待审评论保留天数", "", 0, 3650);
  addNumRow(advFs, "succeededJobRetentionDays", "已完成任务保留天数", "周期任务始终保留 1 天保护期。", 0, 3650);
  addNumRow(advFs, "deadJobRetentionDays", "死信任务保留天数", "", 0, 3650);
  addNumRow(advFs, "expiredTokenGraceDays", "失效访问令牌宽限天数", "", 0, 365);
  addNumRow(advFs, "staleDraftRetentionDays", "废弃草稿判定天数", "", 1, 3650);
  addNumRow(advFs, "slugHistoryRetentionDays", "旧 Slug 历史保留天数", "", 1, 3650);
  addNumRow(advFs, "auditLogRetentionDays", "审计日志保留天数", "", 7, 3650);
  addNumRow(advFs, "sqlTimeoutSeconds", "SQL 执行超时（秒）", "5 – 120 秒。", 5, 120);
  addNumRow(advFs, "sqlMaxRows", "SQL 单次结果最大展示行数", "50 – 5000 行，超限自动截断。", 50, 5000);
  addNumRow(advFs, "importMaxFileMb", "导入文件上限（MB）", "1 – 100 MB；更大备份建议使用命令行。", 1, 100);
  advBody.append(advFs);
  advDetails.append(advBody);

  const actions = node("div", "np-card-actions");
  const saveBtn = btn("保存设置", "np-btn--primary", saveSettings);
  saveBtn.disabled = true;
  const resetBtn = btn("恢复推荐默认值", "", () => {
    fillForm(DEFAULT_DBO_SETTINGS);
    app.showNotice("已填充推荐默认值，点击「保存设置」生效。", "info");
  });
  resetBtn.disabled = true;
  actions.append(saveBtn, resetBtn);

  formBody.append(mainFs, advDetails, actions);
  formCard.append(formHead, formBody);

  // 2. 近期清理与维护执行历史卡片
  const runsCard = node("section", "np-card");
  const runsHead = node("div", "np-card__head");
  const runsHeadRow = node("div", "dbo-row dbo-row--between");
  runsHeadRow.append(node("h2", "np-card__title", "近期清理与维护记录"));
  const auditLink = node("a", "np-btn np-btn--sm", "查看宿主审计日志");
  auditLink.href = "/admin/audit";
  runsHeadRow.append(auditLink);
  runsHead.append(runsHeadRow);

  const runsBody = node("div", "np-card__body np-card__body--flush");
  const runsTbl = node("table", "np-table np-table--middle");
  const rHead = document.createElement("thead");
  const rHr = document.createElement("tr");
  for (const h of ["时间", "类型", "操作人", "处理数", "回收估算", "耗时", "状态"]) rHr.append(node("th", "dbo-nowrap", h));
  rHead.append(rHr);
  const rTbody = document.createElement("tbody");
  runsTbl.append(rHead, rTbody);
  const runsWrap = node("div", "np-table-wrap");
  runsWrap.append(runsTbl);
  runsBody.append(runsWrap);
  runsCard.append(runsHead, runsBody);

  panel.append(formCard, runsCard);

  function syncAdvBadge() {
    const customized = advKeys.some((k) => Number(fields[k]?.value) !== DEFAULT_DBO_SETTINGS[k]);
    advStatusBadge.textContent = customized ? "已自定义" : "推荐默认";
    advStatusBadge.className = customized ? "np-badge np-badge--warning" : "np-badge np-badge--success";
  }

  for (const k of advKeys) {
    fields[k]?.addEventListener("input", syncAdvBadge);
  }

  function fillForm(s) {
    for (const [k, el] of Object.entries(fields)) {
      if (el.type === "checkbox") el.checked = Boolean(s[k]);
      else el.value = String(s[k] ?? "");
    }
    syncAdvBadge();
  }

  function readForm() {
    const out = {};
    for (const [k, el] of Object.entries(fields)) {
      if (el.type === "checkbox") {
        out[k] = el.checked;
      } else {
        const raw = String(el.value ?? "").trim();
        if (raw === "") {
          throw new Error("存在未填写的数值配置项，请检查后再保存。");
        }
        if (typeof el.checkValidity === "function" && !el.checkValidity()) {
          el.reportValidity?.();
          throw new Error("部分数值超出有效范围，请检查标红项。");
        }
        const n = Number(raw);
        if (!Number.isFinite(n)) {
          throw new Error("配置值必须是有效数字。");
        }
        out[k] = n;
      }
    }
    return out;
  }

  async function loadAll() {
    loaded = false;
    saveBtn.disabled = true;
    resetBtn.disabled = true;
    renderSkelRows(rTbody, 7, 4);

    // 设置与历史记录独立容错，避免 /runs 失败阻塞设置回显，且未加载成功前严格禁止保存
    const [setRes, runsRes] = await Promise.allSettled([app.req("/settings"), app.req("/runs?limit=20")]);
    if (app.isDestroyed()) return;

    if (setRes.status === "fulfilled" && setRes.value) {
      app.state.settings = setRes.value;
      fillForm(setRes.value);
      loaded = true;
      saveBtn.disabled = false;
      resetBtn.disabled = false;
    } else {
      app.showNotice(`加载设置失败，已禁止保存以防覆写为默认值：${errMessage(setRes.reason)}`, "danger");
    }

    if (runsRes.status === "fulfilled") {
      renderRuns(runsRes.value);
    } else {
      renderEmptyRow(rTbody, 7, `历史记录加载失败：${errMessage(runsRes.reason)}`);
    }
  }

  function renderRuns(runs) {
    if (!runs?.length) {
      renderEmptyRow(rTbody, 7, "暂无清理或维护记录。");
      return;
    }
    const kindLabels = { cleanup: "智能清理", maintenance: "引擎维护", orphan: "残留清理" };
    const frag = document.createDocumentFragment();
    for (const r of runs) {
      const tr = document.createElement("tr");
      const stTd = node("td", "dbo-nowrap");
      stTd.append(badge(r.status === "succeeded" ? "成功" : r.status === "partial" ? "部分完成" : "失败", r.status === "succeeded" ? "success" : r.status === "partial" ? "warning" : "danger"));
      tr.append(
        node("td", "dbo-nowrap dbo-num", formatDate(r.createdAt, app.locale)),
        node("td", "dbo-nowrap", kindLabels[r.kind] || r.kind),
        node("td", "dbo-nowrap", r.actor || "—"),
        node("td", "dbo-num dbo-nowrap", formatNumber(r.totalAffected)),
        node("td", "dbo-num dbo-nowrap", r.reclaimedBytes ? formatBytes(r.reclaimedBytes) : "—"),
        node("td", "dbo-num dbo-nowrap", `${r.durationMs} ms`),
        stTd
      );
      frag.append(tr);
    }
    rTbody.replaceChildren(frag);
  }

  async function saveSettings() {
    if (!loaded) {
      app.showNotice("设置尚未加载完成，禁止保存。", "warning");
      return;
    }
    let body;
    try {
      body = readForm();
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
      return;
    }
    saveBtn.disabled = true;
    try {
      const saved = await app.req("/settings", { method: "PUT", body });
      app.state.settings = saved;
      app.markScanStale?.();
      fillForm(saved);
      app.showNotice("DBO 设置已保存（返回「概览与清理」时将自动按新策略重新扫描）。", "success");
    } catch (e) {
      app.showNotice(errMessage(e), "danger");
    } finally {
      saveBtn.disabled = false;
    }
  }

  return {
    activate() {
      loadAll();
    },
  };
}
