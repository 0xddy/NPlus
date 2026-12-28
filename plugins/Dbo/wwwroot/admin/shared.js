export const BASE_PATH = "/admin/dbo";
export const WORKBENCH_PATH = `${BASE_PATH}/workbench`;
export const TABLES_PATH = `${BASE_PATH}/tables`;
export const SQL_PATH = `${BASE_PATH}/sql`;
export const SEARCH_PATH = `${BASE_PATH}/search`;
export const TRANSFER_PATH = `${BASE_PATH}/transfer`;
export const SETTINGS_PATH = `${BASE_PATH}/settings`;

export function workbenchUrl(params = {}) {
  const qs = new URLSearchParams();
  for (const [k, v] of Object.entries(params || {})) {
    if (v !== undefined && v !== null && v !== "") {
      qs.set(k, String(v));
    }
  }
  const s = qs.toString();
  return s ? `${WORKBENCH_PATH}?${s}` : WORKBENCH_PATH;
}

export const OWNERSHIP_META = {
  core: { label: "核心", tone: "info" },
  system: { label: "系统内部", tone: "warning" },
  plugin_active: { label: "活跃插件", tone: "success" },
  plugin_disabled: { label: "已停用插件", tone: "" },
  plugin_suspected_orphan: { label: "疑似残留", tone: "danger" },
  custom: { label: "自定义", tone: "" },
};

export const FILTER_OPS = [
  ["eq", "等于 (=)"],
  ["neq", "不等于 (!=)"],
  ["like", "包含 (LIKE)"],
  ["not_like", "不包含"],
  ["gt", "大于 (>)"],
  ["gte", "大于等于 (>=)"],
  ["lt", "小于 (<)"],
  ["lte", "小于等于 (<=)"],
  ["in", "在列表中 (逗号分隔)"],
  ["is_null", "为空 (IS NULL)"],
  ["is_not_null", "非空 (IS NOT NULL)"],
];

export const DATA_TYPE_PRESETS = {
  sqlite: ["INTEGER", "TEXT", "REAL", "BLOB", "NUMERIC"],
  postgresql: ["bigint", "integer", "text", "varchar(255)", "boolean", "jsonb", "timestamp with time zone", "numeric(18,4)", "bytea"],
  mysql: ["BIGINT", "INT", "VARCHAR(255)", "TEXT", "LONGTEXT", "TINYINT(1)", "JSON", "DATETIME(6)", "DECIMAL(18,4)", "LONGBLOB"],
};

export function node(tag, className, text) {
  const el = document.createElement(tag);
  if (className) el.className = className;
  if (text !== undefined && text !== null) el.textContent = String(text);
  return el;
}

export function btn(label, variant = "", onClick = null) {
  const b = node("button", variant ? `np-btn ${variant}` : "np-btn", label);
  b.type = "button";
  if (onClick) b.addEventListener("click", onClick);
  return b;
}

export function badge(label, tone = "") {
  const cls = tone ? `np-badge np-badge--${tone}` : "np-badge";
  return node("span", cls, label);
}

export function inlineAlert(message, tone = "info", detail = "", actionEl = null) {
  const box = node("div", `np-inline-alert np-inline-alert--${tone}`);
  box.setAttribute("role", tone === "danger" ? "alert" : "status");
  const body = node("div", "dbo-row dbo-row--between");
  body.style.alignItems = "flex-start";
  body.style.flex = "1 1 auto";
  body.style.minWidth = "0";
  const textWrap = node("div");
  textWrap.style.minWidth = "0";
  textWrap.style.flex = "1 1 auto";
  textWrap.append(node("div", "", message));
  if (detail) {
    textWrap.append(node("pre", "dbo-alert-detail", detail));
  }
  body.append(textWrap);
  if (actionEl) body.append(actionEl);
  box.append(body);
  return box;
}

export function formatBytes(bytes) {
  if (bytes === null || bytes === undefined || Number.isNaN(Number(bytes))) return "—";
  const num = Number(bytes);
  if (num < 1024) return `${num} B`;
  if (num < 1024 * 1024) return `${(num / 1024).toFixed(1)} KB`;
  if (num < 1024 * 1024 * 1024) return `${(num / (1024 * 1024)).toFixed(2)} MB`;
  return `${(num / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

export function formatNumber(n) {
  if (n === null || n === undefined) return "—";
  return Number(n).toLocaleString("zh-CN");
}

export function formatDate(value, locale = "zh-CN") {
  if (!value) return "—";
  const d = new Date(value);
  if (Number.isNaN(d.getTime())) return String(value);
  return d.toLocaleString(locale, { hour12: false });
}

export function renderSkelRows(tbody, colCount, rows = 5) {
  const frag = document.createDocumentFragment();
  for (let i = 0; i < rows; i++) {
    const tr = node("tr", "dbo-skel-row");
    for (let c = 0; c < colCount; c++) {
      const td = node("td");
      const bar = node("div", "np-skel dbo-skel-bar");
      bar.style.width = c === 0 ? "70%" : c === colCount - 1 ? "45%" : "60%";
      td.append(bar);
      tr.append(td);
    }
    frag.append(tr);
  }
  tbody.replaceChildren(frag);
}

export function renderEmptyRow(tbody, colCount, message, actionEl = null) {
  const tr = node("tr", "np-table__empty");
  const td = node("td", "dbo-table-empty-cell");
  td.colSpan = colCount;
  td.append(node("div", "", message));
  if (actionEl) {
    const wrap = node("div", "np-table__empty-actions");
    wrap.style.marginTop = "8px";
    wrap.append(actionEl);
    td.append(wrap);
  }
  tr.append(td);
  tbody.replaceChildren(tr);
}

export async function readResponsePayload(res) {
  const rawText = await res.text().catch(() => "");
  let data = null;
  if (rawText) {
    try {
      data = JSON.parse(rawText);
    } catch {
      data = null;
    }
  }
  return { data, rawText };
}

export function formatApiError(data, status, rawText = "") {
  const message =
    data?.message ||
    data?.title ||
    (status ? `请求失败（HTTP ${status}）` : "请求失败");
  const parts = [];
  if (data?.detail && data.detail !== message) {
    parts.push(data.detail);
  }
  const tags = [];
  if (data?.sqlState) tags.push(data.sqlState);
  if (data?.errorCode && data.errorCode !== data.sqlState) tags.push(`code=${data.errorCode}`);
  if (data?.exceptionType) tags.push(data.exceptionType);
  const meta = tags.join(" · ");
  if (!data?.detail && data?.failedSql) {
    parts.push(`SQL: ${data.failedSql}`);
  }
  if (!data && rawText) {
    const snippet = rawText.trim().slice(0, 1000);
    if (snippet) parts.push(snippet);
  }
  return {
    message,
    detail: parts.join("\n"),
    meta,
    failedSql: data?.failedSql || "",
  };
}

export function errMessage(err) {
  if (!err) return "操作失败";
  if (typeof err === "string") return err;
  const msg = typeof err.message === "string" && err.message.trim() ? err.message.trim() : "";
  const detail =
    (typeof err.detail === "string" && err.detail.trim()) ||
    (err.body && typeof err.body.detail === "string" && err.body.detail.trim()) ||
    (err.body && typeof err.body.message === "string" && err.body.message.trim()) ||
    "";
  if (detail && (!msg || detail.includes(msg) || detail.length >= msg.length)) return detail;
  if (msg) {
    const causeMsg = err.cause && typeof err.cause.message === "string" ? err.cause.message.trim() : "";
    return causeMsg && causeMsg !== msg ? `${msg} (${causeMsg})` : msg;
  }
  return "操作失败";
}

export function showWriteNotice(app, message, cacheWarnings) {
  if (cacheWarnings?.length) {
    app.showNotice(`${message}（缓存同步告警：${cacheWarnings.join("；")}）`, "warning");
  } else {
    app.showNotice(message, "success");
  }
}

export const DEFAULT_DBO_SETTINGS = {
  keepRevisionsPerContent: 5,
  revisionRetentionDays: 14,
  autosaveRetentionDays: 7,
  spamCommentRetentionDays: 0,
  trashedCommentRetentionDays: 0,
  pendingCommentRetentionDays: 30,
  succeededJobRetentionDays: 7,
  deadJobRetentionDays: 30,
  expiredTokenGraceDays: 1,
  staleDraftRetentionDays: 90,
  slugHistoryRetentionDays: 180,
  auditLogRetentionDays: 180,
  defaultPageSize: 50,
  maskSensitiveColumnsByDefault: true,
  sqlDefaultReadOnlyGuard: false,
  sqlTimeoutSeconds: 30,
  sqlMaxRows: 500,
  autoInvalidateCacheOnWrite: true,
  importMaxFileMb: 20,
};

export async function triggerDownload(rawFetch, path, init, fallbackFilename) {
  const res = await rawFetch(path, init);
  if (!res.ok) {
    const { data, rawText } = await readResponsePayload(res);
    const fmt = formatApiError(data, res.status, rawText);
    const fullMsg = [fmt.message, fmt.meta ? `[${fmt.meta}]` : "", fmt.detail].filter(Boolean).join("\n");
    throw new Error(fullMsg || `导出失败（HTTP ${res.status}）`);
  }
  const cd = res.headers.get("content-disposition") || "";
  const match = cd.match(/filename="?([^";]+)"?/i);
  const filename = match ? match[1] : fallbackFilename;
  const blob = await res.blob();
  const url = URL.createObjectURL(blob);
  try {
    const a = document.createElement("a");
    a.href = url;
    a.download = filename;
    document.body.append(a);
    a.click();
    a.remove();
  } finally {
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }
}

export function exportRowsToClientFile(columns, rows, format, filenameBase) {
  let content = "";
  let mime = "text/plain;charset=utf-8";
  if (format === "json") {
    const arr = rows.map((r) => {
      const obj = {};
      columns.forEach((c, i) => {
        obj[c.name] = r[i];
      });
      return obj;
    });
    content = JSON.stringify(arr, null, 2);
    mime = "application/json;charset=utf-8";
  } else {
    const esc = (v) => {
      if (v === null || v === undefined) return "";
      const s = String(v);
      return /[",\r\n]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
    };
    const lines = [columns.map((c) => esc(c.name)).join(",")];
    for (const r of rows) {
      lines.push(r.map(esc).join(","));
    }
    content = "\uFEFF" + lines.join("\r\n");
    mime = "text/csv;charset=utf-8";
  }
  const blob = new Blob([content], { type: mime });
  const url = URL.createObjectURL(blob);
  try {
    const a = document.createElement("a");
    a.href = url;
    a.download = `${filenameBase}.${format}`;
    document.body.append(a);
    a.click();
    a.remove();
  } finally {
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }
}

export function attachColumnResizers(table, opts = {}) {
  const {
    storageKey = null,
    minWidth = 64,
    maxAutoWidth = 420,
    skipLastCol = false,
    skipCheckCol = true,
  } = opts;

  const ths = Array.from(table.querySelectorAll("thead tr:first-child > th"));
  if (!ths.length) return;

  const fullKey = storageKey ? `np_dbo_colw_${storageKey}` : null;
  let saved = {};
  if (fullKey) {
    try {
      const raw = localStorage.getItem(fullKey);
      if (raw) {
        const parsed = JSON.parse(raw);
        if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) {
          saved = parsed;
        }
      }
    } catch {
      saved = {};
    }
  }

  const persist = () => {
    if (!fullKey) return;
    try {
      if (Object.keys(saved).length === 0) {
        localStorage.removeItem(fullKey);
      } else {
        localStorage.setItem(fullKey, JSON.stringify(saved));
      }
    } catch {
      // ignore storage quota
    }
  };

  table.querySelectorAll(":scope > colgroup").forEach((cg) => cg.remove());
  ths.forEach((th) => th.querySelectorAll(":scope > .dbo-col-resizer").forEach((h) => h.remove()));

  const colgroup = document.createElement("colgroup");
  const cols = ths.map(() => {
    const col = document.createElement("col");
    colgroup.append(col);
    return col;
  });
  table.prepend(colgroup);

  const isActionCol = (th, i) =>
    th.classList.contains("dbo-col-actions") || (skipLastCol && i === ths.length - 1);
  const isCheckCol = (th) => skipCheckCol && th.classList.contains("np-col-check");

  const measureActionMinWidth = (th, i) => {
    let w = Math.max(90, Math.ceil(th.scrollWidth));
    const rows = table.querySelectorAll("tbody > tr");
    const limit = Math.min(rows.length, 20);
    for (let r = 0; r < limit; r++) {
      const td = rows[r].children[i];
      if (!td) continue;
      const act = td.querySelector(".dbo-actions");
      const cs = getComputedStyle(td);
      const padX = (parseFloat(cs.paddingLeft) || 0) + (parseFloat(cs.paddingRight) || 0);
      const needed = act ? Math.ceil(act.scrollWidth + padX) + 4 : Math.ceil(td.scrollWidth);
      if (needed > w) w = needed;
    }
    return w;
  };

  const lockLayout = (overrideIdx = -1, overrideWidth = 0) => {
    const alreadyFixed = table.classList.contains("dbo-table--fixed");
    const widths = ths.map((th, i) => {
      if (isCheckCol(th)) return 38;
      if (isActionCol(th, i)) {
        if (alreadyFixed && cols[i].style.width) {
          return Math.max(90, Math.round(parseFloat(cols[i].style.width) || 90));
        }
        return measureActionMinWidth(th, i);
      }
      if (i === overrideIdx) return Math.max(minWidth, Math.round(overrideWidth));
      const key = th.dataset.colKey;
      if (!alreadyFixed && key && Number.isFinite(Number(saved[key])) && Number(saved[key]) >= minWidth) {
        return Math.round(Number(saved[key]));
      }
      if (alreadyFixed && cols[i].style.width) {
        return Math.max(minWidth, Math.round(parseFloat(cols[i].style.width) || minWidth));
      }
      const rectW = th.getBoundingClientRect().width;
      return Math.max(minWidth, Math.round(rectW || th.scrollWidth || minWidth));
    });

    let total = 0;
    widths.forEach((w, i) => {
      cols[i].style.width = `${w}px`;
      total += w;
    });
    table.classList.add("dbo-table--fixed");
    table.style.width = `${total}px`;
  };

  const hasSavedMatch = ths.some((th, i) => {
    if (isCheckCol(th) || isActionCol(th, i)) return false;
    const key = th.dataset.colKey;
    return Boolean(key && Number.isFinite(Number(saved[key])) && Number(saved[key]) >= minWidth);
  });

  if (hasSavedMatch) {
    if (table.isConnected && table.getBoundingClientRect().width > 0) {
      lockLayout();
    } else {
      requestAnimationFrame(() => {
        if (table.isConnected) lockLayout();
      });
    }
  } else {
    table.classList.remove("dbo-table--fixed");
    table.style.width = "";
  }

  ths.forEach((th, idx) => {
    if (isCheckCol(th) || isActionCol(th, idx)) return;
    th.classList.add("dbo-th-resizable");

    const handle = document.createElement("span");
    handle.className = "dbo-col-resizer";
    handle.title = "拖动调整列宽（双击重置）";
    th.append(handle);

    handle.addEventListener("click", (e) => {
      e.preventDefault();
      e.stopPropagation();
    });

    handle.addEventListener("dblclick", (e) => {
      e.preventDefault();
      e.stopPropagation();
      const key = th.dataset.colKey;
      if (key) {
        delete saved[key];
        persist();
      }
      const anySaved = ths.some((other, oi) => {
        if (isCheckCol(other) || isActionCol(other, oi)) return false;
        const ok = other.dataset.colKey;
        return Boolean(ok && Number.isFinite(Number(saved[ok])) && Number(saved[ok]) >= minWidth);
      });
      if (!anySaved) {
        table.classList.remove("dbo-table--fixed");
        table.style.width = "";
        cols.forEach((c) => (c.style.width = ""));
        return;
      }
      // 其余列仍保留自定义宽度时，将当前列自适应到内容宽度
      let measured = Math.ceil(th.querySelector("button, span")?.scrollWidth || th.scrollWidth || minWidth);
      const rows = table.querySelectorAll("tbody > tr");
      const limit = Math.min(rows.length, 30);
      for (let r = 0; r < limit; r++) {
        const td = rows[r].children[idx];
        if (!td) continue;
        const preview = td.querySelector(".dbo-cell-preview");
        const w = preview ? preview.scrollWidth : td.scrollWidth;
        if (w > measured) measured = w;
      }
      const fitW = Math.min(maxAutoWidth, Math.max(minWidth, Math.round(measured + 28)));
      lockLayout(idx, fitW);
    });

    handle.addEventListener("pointerdown", (e) => {
      if (e.button !== 0) return;
      e.preventDefault();
      e.stopPropagation();
      if (!table.classList.contains("dbo-table--fixed")) {
        lockLayout();
      }
      const startX = e.clientX;
      const startW = parseFloat(cols[idx].style.width) || th.getBoundingClientRect().width || minWidth;
      const startTotal = parseFloat(table.style.width) || table.getBoundingClientRect().width || startW;
      let latestW = Math.round(startW);

      handle.classList.add("is-resizing");
      document.body.classList.add("dbo-col-resizing");

      const onMove = (mv) => {
        const nextW = Math.max(minWidth, Math.min(1200, Math.round(startW + (mv.clientX - startX))));
        latestW = nextW;
        cols[idx].style.width = `${nextW}px`;
        table.style.width = `${Math.round(startTotal + (nextW - startW))}px`;
      };

      const onUp = () => {
        handle.classList.remove("is-resizing");
        document.body.classList.remove("dbo-col-resizing");
        window.removeEventListener("pointermove", onMove);
        window.removeEventListener("pointerup", onUp);
        window.removeEventListener("pointercancel", onUp);
        const key = th.dataset.colKey;
        if (key && fullKey) {
          saved[key] = latestW;
          persist();
        }
      };

      window.addEventListener("pointermove", onMove);
      window.addEventListener("pointerup", onUp);
      window.addEventListener("pointercancel", onUp);
    });
  });
}
