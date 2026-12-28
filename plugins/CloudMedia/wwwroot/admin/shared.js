import { ApiError } from "@netpress/editor-sdk";

export const BASE_PATH = "/admin/cloud-media";
export const OBJECTS_PATH = `${BASE_PATH}/objects`;
export const BUCKET_PATH = `${BASE_PATH}/bucket`;
export const SETTINGS_PATH = `${BASE_PATH}/settings`;

export const RUN_TYPE_LABELS = {
  offload: "存量上云",
  remove_local: "校验并释放本地",
  recall: "云端拉回本地",
  verify: "一致性核验",
  bucket_import: "云端桶导入",
};

export const RUN_STATUS_META = {
  running: { label: "运行中", tone: "info" },
  paused: { label: "已暂停", tone: "warning" },
  cancelling: { label: "正在取消", tone: "warning" },
  completed: { label: "已完成", tone: "success" },
  cancelled: { label: "已取消", tone: "" },
  failed: { label: "失败", tone: "danger" },
};

export const ROLE_LABELS = {
  original: "原件",
  variant: "派生图",
  edited_backup: "编辑原图",
  animation: "动图视频",
  unknown: "文件",
};

export const ERROR_CODE_LABELS = {
  offload_failed: "上传失败",
  recall_failed: "拉回失败",
  remove_local_failed: "释放本地失败",
  verify_missing_remote: "云端缺失",
  verify_missing_local: "本地缺失",
  verify_size_mismatch: "体积不一致",
  remote_delete_failed: "云端删除失败",
  bucket_import_failed: "桶导入失败",
};

export function node(tag, className, text) {
  const el = document.createElement(tag);
  if (className) el.className = className;
  if (text !== undefined && text !== null) el.textContent = String(text);
  return el;
}

export function svgIcon(pathD, className = "") {
  const ns = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(ns, "svg");
  svg.setAttribute("viewBox", "0 0 16 16");
  svg.setAttribute("width", "16");
  svg.setAttribute("height", "16");
  svg.setAttribute("fill", "none");
  svg.setAttribute("aria-hidden", "true");
  if (className) svg.setAttribute("class", className);
  const path = document.createElementNS(ns, "path");
  path.setAttribute("d", pathD);
  path.setAttribute("stroke", "currentColor");
  path.setAttribute("stroke-width", "1.5");
  path.setAttribute("stroke-linecap", "round");
  path.setAttribute("stroke-linejoin", "round");
  svg.append(path);
  return svg;
}

export function button(label, variant = "", type = "button", size = "") {
  const parts = ["np-btn"];
  if (variant) parts.push(`np-btn--${variant}`);
  if (size) parts.push(`np-btn--${size}`);
  const btn = node("button", parts.join(" "), label);
  btn.type = type;
  btn.dataset.npLabel = label;
  return btn;
}

export function setButtonLoading(btn, loading, loadingLabel = "", disabledAfter = false) {
  if (!btn) return;
  const orig = btn.dataset.npLabel ?? btn.textContent ?? "";
  if (loading) {
    if (!btn.classList.contains("is-loading")) {
      const rect = btn.getBoundingClientRect?.();
      if (rect && rect.width > 0) btn.style.minWidth = `${Math.ceil(rect.width)}px`;
    }
    btn.disabled = true;
    btn.classList.add("is-loading");
    btn.setAttribute("aria-busy", "true");
    const spinner = node("span", "np-spinner");
    spinner.setAttribute("aria-hidden", "true");
    btn.replaceChildren(spinner, document.createTextNode(loadingLabel || orig));
  } else {
    btn.classList.remove("is-loading");
    btn.removeAttribute("aria-busy");
    btn.style.minWidth = "";
    btn.textContent = orig;
    btn.disabled = Boolean(disabledAfter);
  }
}

export function badge(text, tone = "") {
  return node("span", tone ? `np-badge np-badge--${tone}` : "np-badge", text);
}

export function inlineAlert(title, tone = "info", detail = "", actionEl = null) {
  const box = node("div", `np-inline-alert np-inline-alert--${tone}`);
  box.setAttribute("role", tone === "danger" ? "alert" : "status");
  const body = node("div", "cm-stack");
  body.style.gap = "4px";
  body.style.flex = "1 1 auto";
  const top = node("div", "cm-row cm-row--between");
  top.append(node("span", "", title));
  if (actionEl) top.append(actionEl);
  body.append(top);
  if (detail) body.append(node("div", "cm-muted", detail));
  box.append(body);
  return box;
}

export function emptyState(title, text = "", actionEl = null) {
  const box = node("div", "np-empty np-empty--compact");
  box.append(node("div", "np-empty__title", title));
  if (text) box.append(node("div", "np-empty__text", text));
  if (actionEl) {
    const acts = node("div", "np-empty__actions");
    acts.append(actionEl);
    box.append(acts);
  }
  return box;
}

export function loadingInline(text) {
  const wrap = node("span", "cm-loading-inline");
  const sp = node("span", "np-spinner np-spinner--sm");
  sp.setAttribute("aria-hidden", "true");
  wrap.append(sp, document.createTextNode(text));
  return wrap;
}

export function renderTableSkeleton(tbody, colWidths, rowCount = 5) {
  const rows = [];
  for (let i = 0; i < rowCount; i++) {
    const tr = node("tr", "cm-skel-row");
    for (const w of colWidths) {
      const td = document.createElement("td");
      if (w === "check") {
        td.className = "np-col-check";
      } else {
        const bar = node("span", "np-skel cm-skel-bar");
        bar.style.width = w;
        td.append(bar);
      }
      tr.append(td);
    }
    rows.push(tr);
  }
  tbody.replaceChildren(...rows);
}

export function renderTableEmpty(tbody, colSpan, message, actionEl = null) {
  const tr = node("tr", "np-table__empty");
  const td = node("td", "cm-table-empty-cell");
  td.colSpan = colSpan;
  td.append(document.createTextNode(message));
  if (actionEl) {
    const acts = node("span", "np-table__empty-actions");
    acts.append(actionEl);
    td.append(acts);
  }
  tr.append(td);
  tbody.replaceChildren(tr);
}

export function renderCardSkeleton(title, rows = 4) {
  const lines = [];
  for (let i = 0; i < rows; i++) {
    const bar = node("div", "np-skel cm-skel-bar");
    bar.style.width = i === 0 ? "45%" : i % 2 === 0 ? "70%" : "85%";
    lines.push(bar);
  }
  return contentCard(title, lines);
}

export function contentCard(title, bodyNodes, { headerBadges = [], desc = "", flush = false, actions = [] } = {}) {
  const section = node("section", "np-card");
  if (title || actions.length > 0 || headerBadges.length > 0 || desc) {
    const head = node("div", "np-card__head");
    const titleEl = title ? node("h2", "np-card__title", title) : null;
    if (titleEl && actions.length > 0 && headerBadges.length > 0) {
      const wrap = node("span", "cm-head-badges");
      wrap.append(...headerBadges);
      titleEl.append(wrap);
    }
    if (titleEl) head.append(titleEl);
    if (actions.length > 0) {
      const right = node("div", "cm-head-actions");
      right.append(...actions);
      head.append(right);
    } else if (headerBadges.length > 0) {
      const right = node("div", "cm-head-badges");
      right.append(...headerBadges);
      head.append(right);
    }
    if (desc) head.append(node("p", "np-card__desc", desc));
    section.append(head);
  }
  const body = node("div", flush ? "np-card__body np-card__body--flush" : "np-card__body");
  body.append(...bodyNodes);
  section.append(body);
  return section;
}

export function checkInput(id, checked, disabled = false) {
  const input = document.createElement("input");
  input.type = "checkbox";
  if (id) input.id = id;
  input.checked = Boolean(checked);
  input.disabled = Boolean(disabled);
  return input;
}

export function npCheck(id, labelText, checked, { disabled = false, help = "" } = {}) {
  const wrap = node("label", disabled ? "np-check is-disabled" : "np-check");
  const input = checkInput(id, checked, disabled);
  if (help) {
    const stack = node("span", "cm-check-stack");
    stack.append(node("span", "np-check__text", labelText), node("span", "cm-check-sub", help));
    wrap.append(input, stack);
  } else {
    wrap.append(input, node("span", "np-check__text", labelText));
  }
  return { wrap, input };
}

export function switchRow(labelText, id, checked, disabled, helpText = "") {
  const row = node("div", "np-settings__row");
  const label = node("label", "np-settings__label", labelText);
  label.htmlFor = id;
  const ctrl = node("div", "np-settings__control");
  const sw = node("label", disabled ? "np-switch is-disabled" : "np-switch");
  const input = checkInput(id, checked, disabled);
  input.className = "np-switch__input";
  sw.append(input, node("span", "np-switch__track"));
  ctrl.append(sw);
  let helpEl = null;
  if (helpText) {
    helpEl = node("p", "np-help", helpText);
    ctrl.append(helpEl);
  }
  row.append(label, ctrl);
  return { row, input, helpEl };
}

export function controlRow(labelText, control, helpText = "", labelBadge = null) {
  const row = node("div", "np-settings__row");
  const label = node("label", "np-settings__label");
  label.append(document.createTextNode(labelText));
  if (labelBadge) {
    label.append(document.createTextNode(" "), labelBadge);
  }
  const forId = control.id || control.querySelector?.("input,select,textarea")?.id;
  if (forId) label.htmlFor = forId;
  const ctrl = node("div", "np-settings__control");
  ctrl.append(control);
  const helpEl = node("p", "np-help", helpText || "");
  if (!helpText) helpEl.hidden = true;
  ctrl.append(helpEl);
  row.append(label, ctrl);
  return {
    row,
    helpEl,
    setHelp(text) {
      helpEl.textContent = text || "";
      helpEl.hidden = !text;
    },
  };
}

export function createSaveBar(saveLabel, canSave, extraButtons = []) {
  const bar = node("div", "np-savebar");
  const status = node("span", "np-savebar__status");
  const actions = node("div", "np-savebar__actions");
  const saveBtn = button(saveLabel, "primary", "submit");
  saveBtn.disabled = !canSave;
  actions.append(saveBtn, ...extraButtons);
  bar.append(status, actions);
  return {
    bar,
    saveBtn,
    setDirty() {
      if (!canSave) return;
      status.className = "np-savebar__status";
      status.replaceChildren(node("span", "np-unsaved-dot"), document.createTextNode("有未保存的更改"));
    },
    setSaving() {
      setButtonLoading(saveBtn, true, "保存中…");
      status.className = "np-savebar__status";
      status.replaceChildren();
    },
    setSaved(text) {
      setButtonLoading(saveBtn, false, "", !canSave);
      status.className = "np-savebar__status";
      status.textContent = text || "已保存";
    },
    setError(text) {
      setButtonLoading(saveBtn, false, "", !canSave);
      status.className = "np-savebar__status np-danger-text";
      status.textContent = text || "保存失败";
    },
  };
}

const activeDialogs = new Set();

export function afterDialogPaint(fn) {
  if (
    typeof requestAnimationFrame === "function" &&
    (typeof document === "undefined" || document.visibilityState !== "hidden")
  ) {
    requestAnimationFrame(() => setTimeout(fn, 0));
  } else {
    setTimeout(fn, 0);
  }
}

export function registerDialog(dismissFn) {
  activeDialogs.add(dismissFn);
  return () => activeDialogs.delete(dismissFn);
}

export function closeAllDialogs() {
  for (const dismiss of [...activeDialogs]) {
    dismiss();
  }
}

export function openConfirmDialog(mountRoot, { title, description, confirmLabel, confirmVariant = "danger", loadingLabel = "执行中…", onConfirm }) {
  const previous = typeof document !== "undefined" ? document.activeElement : null;
  const dialog = node("dialog", "np-dialog np-dialog--sm");
  let busy = false;
  let closed = false;
  let cleanupScheduled = false;
  let backdropPressed = false;
  let unregister = () => {};

  const restoreFocus = () => {
    if (previous?.isConnected && !(typeof document !== "undefined" && document.querySelector?.("dialog[open]"))) {
      try {
        previous.focus?.({ preventScroll: true });
      } catch {
        previous.focus?.();
      }
    }
  };

  const schedulePostClose = () => {
    if (cleanupScheduled) return;
    cleanupScheduled = true;
    afterDialogPaint(() => {
      dialog.remove();
      restoreFocus();
    });
  };

  const close = ({ force = false } = {}) => {
    if (closed || (!force && busy)) return;
    closed = true;
    unregister();
    if (dialog.open) dialog.close();
    schedulePostClose();
  };

  unregister = registerDialog(() => close({ force: true }));

  dialog.addEventListener("pointerdown", (e) => {
    backdropPressed = e.target === dialog;
  });
  dialog.addEventListener("click", (e) => {
    if (backdropPressed && e.target === dialog) close();
    backdropPressed = false;
  });
  dialog.addEventListener("cancel", (e) => {
    if (busy) e.preventDefault();
  });

  const head = node("div", "np-dialog__head");
  const titles = node("div", "np-dialog__titles");
  const titleEl = node("h2", "np-dialog__title", title);
  titleEl.id = `cm-confirm-title-${Math.random().toString(36).slice(2, 8)}`;
  dialog.setAttribute("aria-labelledby", titleEl.id);
  titles.append(titleEl);
  const closeBtn = node("button", "np-icon-btn", "×");
  closeBtn.type = "button";
  closeBtn.setAttribute("aria-label", "关闭");
  closeBtn.addEventListener("click", () => close());
  head.append(titles, closeBtn);

  const body = node("div", "np-dialog__body");
  body.append(node("p", "cm-dialog-desc", description));
  const errHost = node("div");
  body.append(errHost);

  const foot = node("div", "np-dialog__foot");
  const cancelBtn = button("取消", "ghost");
  const okBtn = button(confirmLabel, confirmVariant);
  cancelBtn.addEventListener("click", () => close());
  okBtn.addEventListener("click", async () => {
    if (busy || closed) return;
    busy = true;
    errHost.replaceChildren();
    setButtonLoading(okBtn, true, loadingLabel);
    cancelBtn.disabled = true;
    closeBtn.disabled = true;
    try {
      await onConfirm();
      if (closed) return;
      busy = false;
      close();
    } catch (err) {
      if (closed) return;
      busy = false;
      errHost.replaceChildren(inlineAlert(errorMessage(err), "danger"));
    } finally {
      busy = false;
      if (!closed) {
        setButtonLoading(okBtn, false);
        cancelBtn.disabled = false;
        closeBtn.disabled = false;
      }
    }
  });

  dialog.addEventListener(
    "close",
    () => {
      if (!closed) {
        closed = true;
        unregister();
      }
      schedulePostClose();
    },
    { once: true }
  );

  foot.append(cancelBtn, okBtn);
  dialog.append(head, body, foot);
  ((typeof document !== "undefined" && document.body) || mountRoot).append(dialog);
  dialog.showModal();
}

export function formatBytes(bytes) {
  const n = Number(bytes) || 0;
  if (n < 1024) return `${n} B`;
  const units = ["KB", "MB", "GB", "TB"];
  let val = n / 1024;
  let u = 0;
  while (val >= 1024 && u < units.length - 1) {
    val /= 1024;
    u++;
  }
  return `${val >= 100 ? Math.round(val) : val.toFixed(1)} ${units[u]}`;
}

export function formatTime(iso, locale) {
  if (!iso) return "—";
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return String(iso);
  return d.toLocaleString(locale || "zh-CN", { hour12: false });
}

export function formatTimeOnly(date, locale) {
  return date.toLocaleTimeString(locale || "zh-CN", { hour12: false, hour: "2-digit", minute: "2-digit", second: "2-digit" });
}

export function errorMessage(err) {
  if (err instanceof ApiError) {
    return err.message || `请求失败（HTTP ${err.status}）`;
  }
  return err?.message || "操作失败，请稍后重试。";
}

export async function copyText(text) {
  if (!text) return false;
  if (navigator?.clipboard?.writeText) {
    await navigator.clipboard.writeText(text);
    return true;
  }
  const ta = document.createElement("textarea");
  ta.value = text;
  ta.style.position = "fixed";
  ta.style.opacity = "0";
  document.body.append(ta);
  ta.select();
  const ok = document.execCommand?.("copy");
  ta.remove();
  return Boolean(ok);
}
