import { DATA_TYPE_PRESETS, badge, btn, errMessage, formatBytes, formatDate, inlineAlert, node } from "./shared.js";

const activeDialogs = new Set();
const SVG_NS = "http://www.w3.org/2000/svg";
const ICON_PATHS = {
  close: "M6 6l12 12M18 6L6 18",
  success: "M3 12a9 9 0 1 0 18 0a9 9 0 1 0 -18 0M8 12.3l2.8 2.8 5.4-5.4",
  info: "M3 12a9 9 0 1 0 18 0a9 9 0 1 0 -18 0M12 11v5.5M11.25 7.8a0.75 0.75 0 1 0 1.5 0a0.75 0.75 0 1 0 -1.5 0",
  warning: "M10.3 4.3a2 2 0 0 1 3.4 0l7.3 12.7a2 2 0 0 1-1.7 3H4.7a2 2 0 0 1-1.7-3zM12 9.5v4M11.25 16.6a0.75 0.75 0 1 0 1.5 0a0.75 0.75 0 1 0 -1.5 0",
  error: "M3 12a9 9 0 1 0 18 0a9 9 0 1 0 -18 0M9 9l6 6M15 9l-6 6",
};
const TOAST_DURATIONS = { success: 3000, info: 3000, warning: 4500, error: 5000 };
let dialogTitleSeq = 0;

function createIcon(name, size = 16) {
  const svg = document.createElementNS(SVG_NS, "svg");
  svg.setAttribute("data-icon", name);
  svg.setAttribute("width", String(size));
  svg.setAttribute("height", String(size));
  svg.setAttribute("viewBox", "0 0 24 24");
  svg.setAttribute("aria-hidden", "true");
  svg.setAttribute("focusable", "false");
  const path = document.createElementNS(SVG_NS, "path");
  path.setAttribute("d", ICON_PATHS[name] || "");
  svg.appendChild(path);
  return svg;
}

function afterDialogPaint(fn) {
  if (
    typeof requestAnimationFrame === "function" &&
    (typeof document === "undefined" || document.visibilityState !== "hidden")
  ) {
    requestAnimationFrame(() => setTimeout(fn, 0));
  } else {
    setTimeout(fn, 0);
  }
}

export function closeAllDialogs() {
  for (const dismiss of [...activeDialogs]) {
    dismiss();
  }
}

export function createDialogShell(title, wide = false, onDismiss = null, opts = {}) {
  const previous = typeof document !== "undefined" ? document.activeElement : null;
  const dlg = node("dialog", wide ? "np-scope np-dialog np-dialog--lg dbo-dialog dbo-dialog-wide" : "np-scope np-dialog dbo-dialog");
  const head = node("div", "np-dialog__head");
  const titles = node("div", "np-dialog__titles");
  const titleEl = node("h2", "np-dialog__title", title);
  titleEl.id = `dbo-dialog-title-${++dialogTitleSeq}`;
  dlg.setAttribute("aria-labelledby", titleEl.id);
  titles.append(titleEl);
  const closeBtn = node("button", "np-icon-btn np-icon-btn--sm");
  closeBtn.type = "button";
  closeBtn.setAttribute("aria-label", "关闭");
  closeBtn.append(createIcon("close", 16));
  head.append(titles, closeBtn);

  const body = node("div", "np-dialog__body");
  const foot = node("div", "np-dialog__foot");
  dlg.append(head, body, foot);
  (document.body || document.documentElement).append(dlg);

  let closed = false;
  let cleanupScheduled = false;
  let dismissedFlag = false;
  let backdropPressed = false;
  let toastStack = null;
  const toastTimers = new Set();
  const canClose = () => typeof opts.canClose !== "function" || Boolean(opts.canClose());

  const hideToastPopover = () => {
    if (!toastStack || typeof toastStack.hidePopover !== "function") return;
    try {
      if (toastStack.matches?.(":popover-open")) {
        toastStack.hidePopover();
      }
    } catch {
      // ignore detached popover errors
    }
  };

  const clearToasts = () => {
    for (const timerId of toastTimers) {
      clearTimeout(timerId);
    }
    toastTimers.clear();
    if (toastStack) {
      hideToastPopover();
      toastStack.remove();
      toastStack = null;
    }
  };

  const ensureToastStack = () => {
    if (!toastStack) {
      toastStack = node("div", "np-scope np-toast-stack dbo-toast-stack");
      toastStack.setAttribute("aria-live", "polite");
      if (typeof toastStack.showPopover === "function") {
        toastStack.setAttribute("popover", "manual");
      }
      dlg.append(toastStack);
    }
    if (typeof toastStack.showPopover === "function") {
      try {
        if (!toastStack.matches?.(":popover-open")) {
          toastStack.showPopover();
        }
      } catch {
        // ignore if dialog is not open yet or popover unsupported
      }
    }
    return toastStack;
  };

  const toast = (message, tone = "info") => {
    if (closed || !message) return;
    const text = String(message);
    const npTone = tone === "danger" ? "error" : (TOAST_DURATIONS[tone] ? tone : "info");
    const duration = TOAST_DURATIONS[npTone];
    const stack = ensureToastStack();

    const existingItems = Array.from(stack.children || []);
    for (const existing of existingItems) {
      if (existing.dataset?.toastMsg === text) {
        existing.dispatchEvent(new Event("dbo:toast-dismiss"));
      }
    }
    const remaining = Array.from(stack.children || []);
    while (remaining.length >= 3) {
      const oldest = remaining.shift();
      oldest?.dispatchEvent(new Event("dbo:toast-dismiss"));
    }

    const item = node("div", `np-toast np-toast--${npTone}`);
    item.dataset.toastMsg = text;
    item.setAttribute("role", npTone === "error" || npTone === "warning" ? "alert" : "status");

    const iconWrap = node("span", "np-toast__icon");
    iconWrap.append(createIcon(npTone, 18));

    const msgBody = node("div", "np-toast__body");
    msgBody.append(node("span", "", text));

    const dismissBtn = node("button", "np-icon-btn np-icon-btn--sm");
    dismissBtn.type = "button";
    dismissBtn.setAttribute("aria-label", "关闭提示");
    dismissBtn.append(createIcon("close", 16));

    let timer = null;
    let gone = false;
    const stopTimer = () => {
      if (timer !== null) {
        clearTimeout(timer);
        toastTimers.delete(timer);
        timer = null;
      }
    };
    const dismissToast = () => {
      if (gone) return;
      gone = true;
      stopTimer();
      item.remove();
      if (toastStack && (!toastStack.children || toastStack.children.length === 0)) {
        hideToastPopover();
      }
    };
    const startTimer = () => {
      if (gone || duration <= 0) return;
      stopTimer();
      timer = setTimeout(dismissToast, duration);
      toastTimers.add(timer);
    };

    dismissBtn.addEventListener("click", dismissToast);
    item.addEventListener("pointerenter", stopTimer);
    item.addEventListener("pointerleave", startTimer);
    item.addEventListener("focusin", stopTimer);
    item.addEventListener("focusout", startTimer);
    item.addEventListener("dbo:toast-dismiss", dismissToast, { once: true });

    item.append(iconWrap, msgBody, dismissBtn);
    stack.append(item);
    startTimer();
  };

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
      clearToasts();
      dlg.remove();
      restoreFocus();
      opts.onAfterClose?.();
      if (dismissedFlag && typeof onDismiss === "function") {
        onDismiss();
      }
    });
  };

  const close = (dismissed = false, { force = false } = {}) => {
    if (closed || (!force && !canClose())) return;
    closed = true;
    dismissedFlag = dismissed === true;
    activeDialogs.delete(dismissHandler);
    if (dlg.open) dlg.close();
    schedulePostClose();
  };
  const dismissHandler = () => close(true, { force: true });
  activeDialogs.add(dismissHandler);

  closeBtn.addEventListener("click", () => close(true));
  dlg.addEventListener("pointerdown", (e) => {
    backdropPressed = e.target === dlg;
  });
  dlg.addEventListener("click", (e) => {
    if (backdropPressed && e.target === dlg) close(true);
    backdropPressed = false;
  });
  dlg.addEventListener("cancel", (e) => {
    if (!canClose()) {
      e.preventDefault();
      return;
    }
    dismissedFlag = true;
  });
  dlg.addEventListener(
    "close",
    () => {
      if (!closed) {
        closed = true;
        dismissedFlag = true;
        activeDialogs.delete(dismissHandler);
      }
      schedulePostClose();
    },
    { once: true }
  );
  return { dlg, body, foot, close, isClosed: () => closed, toast };
}

export function openConfirmDialog({
  title,
  message,
  detail = "",
  danger = false,
  confirmText = "确认执行",
  requireText = "",
}) {
  return new Promise((resolve) => {
    let settled = false;
    let result = false;
    const settle = (val) => {
      if (settled) return;
      settled = true;
      resolve(val);
    };
    const { dlg, body, foot, close } = createDialogShell(
      title,
      false,
      () => settle(false),
      { onAfterClose: () => settle(result) }
    );
    const finish = (val) => {
      result = Boolean(val);
      close(false);
    };

    body.append(node("p", "", message));
    if (detail) {
      body.append(node("pre", "dbo-code-block", detail));
    }

    let confirmInput = null;
    const okBtn = btn(confirmText, danger ? "np-btn--danger" : "np-btn--primary", () => finish(true));
    if (requireText) {
      const field = node("div", "dbo-field");
      field.style.marginTop = "12px";
      field.append(node("label", "dbo-field__label", `请输入「${requireText}」以确认操作`));
      confirmInput = node("input", "np-input");
      confirmInput.type = "text";
      confirmInput.placeholder = requireText;
      okBtn.disabled = true;
      confirmInput.addEventListener("input", () => {
        okBtn.disabled = confirmInput.value.trim() !== requireText;
      });
      field.append(confirmInput);
      body.append(field);
    }

    foot.append(btn("取消", "", () => finish(false)), okBtn);
    dlg.showModal();
    if (confirmInput) confirmInput.focus();
  });
}

const MAX_JSON_HL_CHARS = 50000;
const MAX_BLOB_UPLOAD_BYTES = 4 * 1024 * 1024;
const HEX_LUT = Array.from({ length: 256 }, (_, i) => i.toString(16).padStart(2, "0"));

function tokenizeJson(text) {
  const tokens = [];
  const len = text.length;
  let i = 0;
  while (i < len) {
    const ch = text[i];
    if (ch === '"') {
      let j = i + 1;
      while (j < len) {
        if (text[j] === "\\") {
          j += 2;
          continue;
        }
        if (text[j] === '"') {
          j++;
          break;
        }
        j++;
      }
      const end = Math.min(j, len);
      let k = end;
      while (k < len && (text[k] === " " || text[k] === "\t" || text[k] === "\r" || text[k] === "\n")) k++;
      tokens.push({ type: text[k] === ":" ? "key" : "str", text: text.slice(i, end) });
      i = end;
      continue;
    }
    if (ch === "-" || (ch >= "0" && ch <= "9")) {
      const m = /^-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?/.exec(text.slice(i));
      if (m) {
        tokens.push({ type: "num", text: m[0] });
        i += m[0].length;
        continue;
      }
    }
    if (text.startsWith("true", i) || text.startsWith("false", i)) {
      const lit = text.startsWith("true", i) ? "true" : "false";
      const after = text[i + lit.length];
      if (!after || !/[A-Za-z0-9_]/.test(after)) {
        tokens.push({ type: "bool", text: lit });
        i += lit.length;
        continue;
      }
    }
    if (text.startsWith("null", i)) {
      const after = text[i + 4];
      if (!after || !/[A-Za-z0-9_]/.test(after)) {
        tokens.push({ type: "null", text: "null" });
        i += 4;
        continue;
      }
    }
    if (ch === "{" || ch === "}" || ch === "[" || ch === "]" || ch === ":" || ch === ",") {
      tokens.push({ type: "punct", text: ch });
      i++;
      continue;
    }
    let j = i + 1;
    while (j < len) {
      const c = text[j];
      if (
        c === '"' || c === "-" || (c >= "0" && c <= "9") ||
        c === "t" || c === "f" || c === "n" ||
        c === "{" || c === "}" || c === "[" || c === "]" || c === ":" || c === ","
      ) {
        break;
      }
      j++;
    }
    tokens.push({ type: "plain", text: text.slice(i, j) });
    i = j;
  }
  return tokens;
}

function renderHighlightedJson(codeEl, text) {
  const safeText = text ?? "";
  const trailing = safeText.endsWith("\n") ? " " : "\n";
  if (safeText.length > MAX_JSON_HL_CHARS) {
    codeEl.textContent = safeText + trailing;
    return;
  }
  const frag = document.createDocumentFragment();
  for (const tok of tokenizeJson(safeText)) {
    if (tok.type === "plain") {
      frag.append(document.createTextNode(tok.text));
    } else {
      const sp = document.createElement("span");
      sp.className = `dbo-json-${tok.type}`;
      sp.textContent = tok.text;
      frag.append(sp);
    }
  }
  frag.append(document.createTextNode(trailing));
  codeEl.replaceChildren(frag);
}

function createJsonCodeEditor({ initialValue = "", onInput = null }) {
  const root = node("div", "dbo-json-editor");
  const hlPre = node("pre", "dbo-json-editor__hl");
  hlPre.setAttribute("aria-hidden", "true");
  const hlCode = document.createElement("code");
  hlPre.append(hlCode);

  const ta = node("textarea", "dbo-json-editor__input");
  ta.spellcheck = false;
  ta.setAttribute("autocomplete", "off");
  ta.setAttribute("autocorrect", "off");
  ta.setAttribute("autocapitalize", "off");
  ta.value = initialValue;

  const syncScroll = () => {
    hlPre.scrollTop = ta.scrollTop;
    hlPre.scrollLeft = ta.scrollLeft;
  };
  const refresh = () => {
    renderHighlightedJson(hlCode, ta.value);
    syncScroll();
  };

  ta.addEventListener("input", () => {
    refresh();
    onInput?.(ta.value);
  });
  ta.addEventListener("scroll", syncScroll);
  ta.addEventListener("keydown", (e) => {
    if (e.key === "Tab") {
      e.preventDefault();
      ta.setRangeText("  ", ta.selectionStart, ta.selectionEnd, "end");
      refresh();
      onInput?.(ta.value);
    }
  });

  root.append(hlPre, ta);
  refresh();

  return {
    el: root,
    getValue: () => ta.value,
    setValue(v) {
      ta.value = v ?? "";
      refresh();
      onInput?.(ta.value);
    },
    setDisabled(dis) {
      ta.disabled = Boolean(dis);
      root.classList.toggle("is-disabled", Boolean(dis));
    },
    focus: () => ta.focus(),
  };
}

function bytesToHex(bytes) {
  let out = "0x";
  for (let i = 0; i < bytes.length; i++) {
    out += HEX_LUT[bytes[i]];
  }
  return out;
}

function looksLikeJsonText(text) {
  if (typeof text !== "string") return false;
  const t = text.trim();
  if (!t || (t[0] !== "{" && t[0] !== "[")) return false;
  try {
    JSON.parse(t);
    return true;
  } catch {
    return false;
  }
}

export function openCellViewerDialog({
  title,
  value,
  isNull = false,
  isJson = false,
  isBinary = false,
  column = null,
  editable = false,
  onDownloadBlob = null,
  onSave = null,
}) {
  let saving = false;
  const { dlg, body, foot, close, isClosed, toast } = createDialogShell(title, true, null, { canClose: () => !saving });
  const statusSlot = node("div", "dbo-slot");
  body.append(statusSlot);

  const initNull = Boolean(isNull || value === null || value === undefined);
  const initVal = initNull ? "" : String(value);
  const isBinCol = Boolean(isBinary || column?.isBinary);
  const dtLower = (column?.dataType || "").toLowerCase();
  const canEdit = Boolean(editable && typeof onSave === "function");

  // 顶部元数据栏
  const metaBar = node("div", "dbo-cell-dlg__bar");
  const metaLeft = node("div", "dbo-row");
  if (column) {
    if (column.dataType) metaLeft.append(badge(column.dataType, ""));
    if (column.isPrimaryKey) metaLeft.append(badge("PK", "info"));
    metaLeft.append(badge(column.isNullable ? "可空" : "NOT NULL", ""));
    if (column.isGenerated) metaLeft.append(badge("生成列", "warning"));
    if (column.isSensitive) metaLeft.append(badge("敏感列", "danger"));
    if (isBinCol) metaLeft.append(badge("二进制", ""));
  }
  const sizeEl = node("span", "dbo-muted dbo-num");
  const updateSize = (nullFlag, text) => {
    if (nullFlag) sizeEl.textContent = "NULL";
    else if (isBinCol) sizeEl.textContent = initVal || "二进制";
    else sizeEl.textContent = `${String(text ?? "").length} 字符`;
  };
  updateSize(initNull, initVal);
  metaLeft.append(sizeEl);

  const metaRight = node("div", "dbo-row");
  let nullChk = null;
  if (canEdit && column?.isNullable) {
    const lbl = node("label", "np-check");
    nullChk = document.createElement("input");
    nullChk.type = "checkbox";
    nullChk.checked = initNull;
    lbl.append(nullChk, node("span", "np-check__text", "置为 NULL"));
    metaRight.append(lbl);
  }
  metaBar.append(metaLeft, metaRight);
  if (column || (canEdit && column?.isNullable) || !isBinCol) {
    body.append(metaBar);
  }

  // ========== 只读查看模式 ==========
  if (!canEdit) {
    if (isBinCol) {
      const binBox = node("div", "dbo-cell-dlg__binary");
      binBox.append(node("div", "dbo-mono", initNull ? "NULL" : (initVal || "[Binary]")));
      body.append(binBox);
      if (!initNull && onDownloadBlob) {
        foot.append(btn("下载原文件", "np-btn--primary", () => onDownloadBlob()));
      }
      foot.append(btn("关闭", "", () => close(false)));
      dlg.showModal();
      return;
    }

    const canParseJson = !initNull && (isJson || looksLikeJsonText(initVal));
    let formattedJson = "";
    let jsonValid = false;
    if (canParseJson) {
      try {
        formattedJson = JSON.stringify(JSON.parse(initVal), null, 2);
        jsonValid = true;
      } catch {
        jsonValid = false;
      }
    }

    let showingFormatted = jsonValid;
    let displayText = initNull ? "NULL" : (showingFormatted ? formattedJson : initVal);
    const pre = node("pre", jsonValid ? "dbo-code-block dbo-json-preview" : "dbo-code-block");
    const renderRoContent = () => {
      displayText = initNull ? "NULL" : (showingFormatted ? formattedJson : initVal);
      if (jsonValid && showingFormatted) {
        const codeEl = document.createElement("code");
        renderHighlightedJson(codeEl, displayText);
        pre.replaceChildren(codeEl);
      } else {
        pre.textContent = displayText;
      }
    };
    renderRoContent();
    body.append(pre);

    if (jsonValid && formattedJson !== initVal) {
      const toggleBtn = btn("原始文本", "", () => {
        showingFormatted = !showingFormatted;
        toggleBtn.textContent = showingFormatted ? "原始文本" : "格式化 JSON";
        renderRoContent();
      });
      foot.append(toggleBtn);
    }

    const copyBtn = btn("复制内容", "", async () => {
      try {
        await navigator.clipboard?.writeText(displayText);
        copyBtn.textContent = "已复制";
        setTimeout(() => (copyBtn.textContent = "复制内容"), 1500);
      } catch {
        // ignore clipboard restriction
      }
    });
    foot.append(copyBtn, btn("关闭", "np-btn--primary", () => close(false)));
    dlg.showModal();
    return;
  }

  // ========== 编辑模式 ==========
  let saveBtn = null;
  let cancelBtn = null;
  let getCopyText = () => initVal;
  let getNextValue = () => ({ dirty: false, value: initVal });
  let setEditorDisabled = () => {};
  let focusEditor = () => {};

  const doSave = async () => {
    if (saving) return;
    statusSlot.replaceChildren();
    let result;
    try {
      result = getNextValue();
    } catch (e) {
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
      return;
    }
    if (!result.dirty) {
      close(false);
      return;
    }

    saving = true;
    saveBtn.disabled = true;
    cancelBtn.disabled = true;
    setEditorDisabled(true);
    if (nullChk) nullChk.disabled = true;
    try {
      await onSave(result.value);
      saving = false;
      close(false);
    } catch (e) {
      saving = false;
      if (isClosed()) return;
      saveBtn.disabled = false;
      cancelBtn.disabled = false;
      if (nullChk) nullChk.disabled = false;
      setEditorDisabled(Boolean(nullChk?.checked));
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
      if (!nullChk?.checked) focusEditor();
    }
  };

  if (isBinCol) {
    // 分支 A：二进制 / BLOB
    const binBox = node("div", "dbo-cell-dlg__binary dbo-stack");
    const curRow = node("div", "dbo-row dbo-row--between");
    curRow.append(node("span", "dbo-mono", `当前值：${initNull ? "NULL" : (initVal || "[Binary]")}`));
    if (!initNull && onDownloadBlob) {
      curRow.append(btn("下载原文件", "np-btn--sm", () => onDownloadBlob()));
    }

    let uploadedHex = "";
    const fileField = node("div", "dbo-field");
    fileField.append(node("label", "dbo-field__label", "选择本地文件替换（上限 4 MB）"));
    const fileRow = node("div", "dbo-row");
    const fileInput = document.createElement("input");
    fileInput.type = "file";
    const fileStatus = node("span", "dbo-muted", "未选择替换文件");
    const clearFileBtn = btn("清除所选", "np-btn--sm", () => {
      uploadedHex = "";
      fileInput.value = "";
      fileStatus.textContent = "未选择替换文件";
      clearFileBtn.hidden = true;
    });
    clearFileBtn.hidden = true;
    fileInput.addEventListener("change", async () => {
      statusSlot.replaceChildren();
      const file = fileInput.files?.[0];
      if (!file) {
        uploadedHex = "";
        fileStatus.textContent = "未选择替换文件";
        clearFileBtn.hidden = true;
        return;
      }
      if (file.size > MAX_BLOB_UPLOAD_BYTES) {
        fileInput.value = "";
        uploadedHex = "";
        fileStatus.textContent = "文件超过 4 MB 上限";
        clearFileBtn.hidden = true;
        statusSlot.replaceChildren(inlineAlert(`所选文件（${formatBytes(file.size)}）超过 4 MB 限制。`, "warning"));
        return;
      }
      try {
        const buf = await file.arrayBuffer();
        uploadedHex = bytesToHex(new Uint8Array(buf));
        fileStatus.textContent = `已选文件：${file.name}（${formatBytes(file.size)}）`;
        clearFileBtn.hidden = false;
      } catch (e) {
        uploadedHex = "";
        statusSlot.replaceChildren(inlineAlert(`读取文件失败：${errMessage(e)}`, "danger"));
      }
    });
    fileRow.append(fileInput, clearFileBtn);
    fileField.append(fileRow, fileStatus);

    const hexField = node("div", "dbo-field");
    hexField.append(node("label", "dbo-field__label", "或直接输入十六进制字节"));
    const hexInput = node("textarea", "np-textarea dbo-mono dbo-cell-dlg__textarea");
    hexInput.rows = 4;
    hexInput.placeholder = "留空保持原二进制不变；输入 0x 开头的十六进制字节（如 0x48656C6C6F）";
    hexField.append(hexInput);

    binBox.append(curRow, fileField, hexField);
    body.append(binBox);

    setEditorDisabled = (dis) => {
      fileInput.disabled = dis;
      hexInput.disabled = dis;
      clearFileBtn.disabled = dis;
    };
    setEditorDisabled(initNull);
    focusEditor = () => hexInput.focus();
    getCopyText = () => uploadedHex || hexInput.value.trim() || initVal;
    getNextValue = () => {
      const curNull = Boolean(nullChk?.checked);
      if (curNull) {
        return { dirty: !initNull, value: null };
      }
      const hex = (uploadedHex || hexInput.value.trim()).trim();
      if (!hex) {
        if (initNull) {
          throw new Error("取消置空后，请选择要上传的文件或输入 0x 十六进制字节。");
        }
        return { dirty: false, value: null };
      }
      const stripped = hex.startsWith("0x") || hex.startsWith("0X") || hex.startsWith("\\x") ? hex.slice(2) : hex;
      if (!/^[0-9a-fA-F]*$/.test(stripped) || stripped.length % 2 !== 0) {
        throw new Error("十六进制格式无效：长度必须为偶数，且仅包含 0-9 / A-F。");
      }
      return { dirty: true, value: "0x" + stripped };
    };
  } else if (isJson || column?.isJson || looksLikeJsonText(initVal)) {
    // 分支 B：语法高亮 JSON 编辑器（打开时不自动重排，保留原格式）
    const tools = node("div", "dbo-cell-dlg__tools");
    const toolsLeft = node("div", "dbo-row");
    const statusPill = node("span", "dbo-cell-dlg__status");
    const updateJsonStatus = (nullFlag, raw) => {
      updateSize(nullFlag, raw);
      if (nullFlag) {
        statusPill.className = "dbo-cell-dlg__status dbo-muted";
        statusPill.textContent = "NULL";
        statusPill.title = statusPill.textContent;
        return;
      }
      if (!raw.trim()) {
        statusPill.className = "dbo-cell-dlg__status dbo-muted";
        statusPill.textContent = "空文本";
        statusPill.title = statusPill.textContent;
        return;
      }
      try {
        JSON.parse(raw);
        statusPill.className = "dbo-cell-dlg__status dbo-cell-dlg__status--ok";
        statusPill.textContent = "✓ JSON 有效";
      } catch (e) {
        statusPill.className = "dbo-cell-dlg__status dbo-cell-dlg__status--err";
        statusPill.textContent = `✕ JSON 语法错误：${e.message}`;
      }
      statusPill.title = statusPill.textContent;
    };

    const editor = createJsonCodeEditor({
      initialValue: initVal,
      onInput: (val) => updateJsonStatus(Boolean(nullChk?.checked), val),
    });

    const fmtBtn = btn("格式化", "np-btn--sm", () => {
      if (nullChk?.checked) return;
      const raw = editor.getValue();
      if (!raw.trim()) {
        toast("当前内容为空，无法格式化。", "warning");
        return;
      }
      try {
        editor.setValue(JSON.stringify(JSON.parse(raw), null, 2));
      } catch (e) {
        toast(`无法格式化，JSON 语法有误：${e.message}`, "warning");
      }
    });
    const minBtn = btn("压缩", "np-btn--sm", () => {
      if (nullChk?.checked) return;
      const raw = editor.getValue();
      if (!raw.trim()) {
        toast("当前内容为空，无法压缩。", "warning");
        return;
      }
      try {
        editor.setValue(JSON.stringify(JSON.parse(raw)));
      } catch (e) {
        toast(`无法压缩，JSON 语法有误：${e.message}`, "warning");
      }
    });
    toolsLeft.append(fmtBtn, minBtn);
    tools.append(toolsLeft, statusPill);
    body.append(tools, editor.el);

    setEditorDisabled = (dis) => {
      editor.setDisabled(dis);
      fmtBtn.disabled = dis;
      minBtn.disabled = dis;
      updateJsonStatus(dis, editor.getValue());
    };
    setEditorDisabled(initNull);
    focusEditor = () => editor.focus();
    getCopyText = () => (nullChk?.checked ? "NULL" : editor.getValue());
    getNextValue = () => {
      const curNull = Boolean(nullChk?.checked);
      const curVal = editor.getValue();
      if (curNull === initNull && (curNull || curVal === initVal)) {
        return { dirty: false, value: curNull ? null : curVal };
      }
      if (!curNull && curVal.trim() && column?.isJson) {
        try {
          JSON.parse(curVal);
        } catch (e) {
          throw new Error(`JSON 格式无效，无法保存：${e.message}`);
        }
      }
      return { dirty: true, value: curNull ? null : curVal };
    };
  } else {
    // 分支 C：布尔 / 日期时间 / 数值 UUID / 通用多行文本
    const isBool = dtLower.includes("bool") || dtLower === "tinyint(1)";
    const isDate = dtLower.startsWith("date") || dtLower.startsWith("time") || dtLower.includes("timestamp");
    const isCompactScalar =
      (isBool || isDate || dtLower.includes("int") || dtLower.includes("real") || dtLower.includes("float") || dtLower.includes("double") || dtLower.includes("dec") || dtLower.includes("num") || dtLower === "uuid")
      && !initVal.includes("\n");

    const tools = node("div", "dbo-cell-dlg__tools");
    const toolsLeft = node("div", "dbo-row");
    const input = isCompactScalar
      ? node("input", "np-input dbo-mono")
      : node("textarea", "np-textarea dbo-mono dbo-cell-dlg__textarea");
    if (isCompactScalar) {
      input.type = "text";
    } else {
      input.rows = 10;
    }
    input.value = initVal;

    const quickBtns = [];
    let fmtBtn = null;
    if (isBool) {
      const vals = dtLower === "tinyint(1)" ? ["1", "0"] : ["true", "false"];
      for (const v of vals) {
        const qb = btn(`设为 ${v}`, "np-btn--sm", () => {
          if (nullChk?.checked) {
            nullChk.checked = false;
            setEditorDisabled(false);
          }
          input.value = v;
          updateSize(false, v);
        });
        quickBtns.push(qb);
        toolsLeft.append(qb);
      }
    } else if (isDate) {
      const nowBtn = btn("填入当前 UTC", "np-btn--sm", () => {
        if (nullChk?.checked) {
          nullChk.checked = false;
          setEditorDisabled(false);
        }
        input.value = new Date().toISOString();
        updateSize(false, input.value);
      });
      quickBtns.push(nowBtn);
      toolsLeft.append(nowBtn);
    } else if (!isCompactScalar) {
      fmtBtn = btn("按 JSON 格式化", "np-btn--sm", () => {
        if (nullChk?.checked) return;
        const raw = input.value;
        if (!raw.trim()) {
          toast("当前内容为空，无法按 JSON 格式化。", "warning");
          return;
        }
        try {
          input.value = JSON.stringify(JSON.parse(raw), null, 2);
          updateSize(false, input.value);
        } catch (e) {
          toast(`JSON 语法错误：${e.message}`, "warning");
        }
      });
      quickBtns.push(fmtBtn);
      toolsLeft.append(fmtBtn);
    }

    input.addEventListener("input", () => updateSize(Boolean(nullChk?.checked), input.value));
    input.addEventListener("keydown", (e) => {
      if (!isCompactScalar && e.key === "Tab") {
        e.preventDefault();
        input.setRangeText("  ", input.selectionStart, input.selectionEnd, "end");
        updateSize(false, input.value);
      }
    });

    if (toolsLeft.childNodes.length) {
      tools.append(toolsLeft);
      body.append(tools);
    }
    body.append(input);

    setEditorDisabled = (dis) => {
      input.disabled = dis;
      if (fmtBtn) fmtBtn.disabled = dis;
      updateSize(dis, input.value);
    };
    setEditorDisabled(initNull);
    focusEditor = () => input.focus();
    getCopyText = () => (nullChk?.checked ? "NULL" : input.value);
    getNextValue = () => {
      const curNull = Boolean(nullChk?.checked);
      const curVal = input.value;
      if (curNull === initNull && (curNull || curVal === initVal)) {
        return { dirty: false, value: curNull ? null : curVal };
      }
      return { dirty: true, value: curNull ? null : curVal };
    };
  }

  if (nullChk) {
    nullChk.addEventListener("change", () => {
      setEditorDisabled(nullChk.checked);
      if (!nullChk.checked) focusEditor();
    });
  }

  const copyBtn = !isBinCol
    ? btn("复制内容", "", async () => {
        try {
          await navigator.clipboard?.writeText(getCopyText());
          copyBtn.textContent = "已复制";
          setTimeout(() => (copyBtn.textContent = "复制内容"), 1500);
        } catch {
          // ignore clipboard restriction
        }
      })
    : null;
  cancelBtn = btn("取消", "", () => close(false));
  saveBtn = btn("保存修改", "np-btn--primary", doSave);
  if (copyBtn) {
    const footStart = node("div", "np-dialog__foot-start");
    footStart.append(copyBtn);
    foot.append(footStart);
  }
  foot.append(cancelBtn, saveBtn);
  dlg.showModal();
  if (!initNull) focusEditor();
}

export function openRowFormDialog({ mode, tableName, columns, initialRow, isHighImpact, onDownloadBlob, onSubmit }) {
  const titleMap = { create: `新增行 · ${tableName}`, edit: `编辑行 · ${tableName}`, clone: `复制并新增 · ${tableName}` };
  const { dlg, body, foot, close, isClosed, toast } = createDialogShell(titleMap[mode] || tableName, true);
  const statusSlot = node("div", "dbo-slot");
  body.append(statusSlot);

  if (isHighImpact) {
    body.append(
      inlineAlert(
        "提示：当前表属于 NetPress 核心业务表，直接修改底层数据不会自动更新搜索索引与字段索引。",
        "warning"
      )
    );
  }

  const form = node("div", "dbo-dialog-form");
  const controls = [];
  const writableCols = columns.filter((c) => c.isWritable);

  for (const col of writableCols) {
    const field = node("div", "dbo-field");
    const head = node("div", "dbo-field__head");
    const labelWrap = node("div", "dbo-row");
    labelWrap.append(node("span", "dbo-field__label dbo-mono", col.name));
    labelWrap.append(badge(col.dataType, ""));
    if (col.isPrimaryKey) labelWrap.append(badge("PK", "info"));
    if (col.isAutoIncrement) labelWrap.append(badge("自增", ""));
    if (col.isBinary) labelWrap.append(badge("二进制", ""));
    head.append(labelWrap);

    const cell = initialRow?.cells?.[col.name];
    const isBinaryCell = Boolean(col.isBinary || cell?.isBinary);

    // 二进制列默认只读展示，禁止把 [Binary · N B] 占位符误写回库
    if (isBinaryCell) {
      field.append(head);
      const binRow = node("div", "dbo-row");
      if (mode === "edit" && cell && !cell.isNull) {
        binRow.append(node("span", "dbo-muted dbo-mono", cell.value || "[Binary]"));
        if (onDownloadBlob) {
          binRow.append(btn("下载原文件", "np-btn--sm", () => onDownloadBlob(col.name, initialRow)));
        }
        binRow.append(node("span", "dbo-muted", "（二进制列保持原值不变）"));
      } else if (mode === "clone") {
        binRow.append(node("span", "dbo-muted", "复制行不会复制二进制占位符，留空或 NULL；如需写入请输入 0x 十六进制。"));
        const hexInput = node("input", "np-input dbo-mono");
        hexInput.type = "text";
        hexInput.placeholder = col.isNullable ? "留空置 NULL，或输入 0x..." : "输入 0x 十六进制字节";
        field.append(binRow, hexInput);
        form.append(field);
        controls.push({ col, input: hexInput, nullCheck: null, isBinaryInput: true, initialVal: "", initialNull: col.isNullable });
        continue;
      } else {
        const hexInput = node("input", "np-input dbo-mono");
        hexInput.type = "text";
        hexInput.placeholder = "输入 0x 十六进制字节（留空为 NULL/空）";
        field.append(hexInput);
        form.append(field);
        controls.push({ col, input: hexInput, nullCheck: null, isBinaryInput: true, initialVal: "", initialNull: col.isNullable });
        continue;
      }
      field.append(binRow);
      form.append(field);
      continue;
    }

    let nullCheck = null;
    if (col.isNullable) {
      const lbl = node("label", "np-check");
      nullCheck = document.createElement("input");
      nullCheck.type = "checkbox";
      lbl.append(nullCheck, node("span", "np-check__text", "NULL"));
      head.append(lbl);
    }
    field.append(head);

    let initVal = cell && !cell.isNull ? cell.value ?? "" : "";
    let initNull = cell ? Boolean(cell.isNull) : col.isNullable && mode === "create";
    if (mode === "clone" && col.isAutoIncrement) {
      initVal = "";
      initNull = false;
    }

    // 保持原始字符串回显，绝不在打开时自动 JSON.parse/stringify 改写大整数或空白格式
    const useTextarea = col.isJson || initVal.length > 90 || initVal.includes("\n");
    const input = useTextarea ? node("textarea", "np-textarea dbo-mono") : node("input", "np-input");
    if (useTextarea) {
      input.rows = col.isJson ? 5 : 3;
    } else {
      input.type = "text";
    }
    input.value = initVal;
    if (col.isAutoIncrement && mode !== "edit") {
      input.placeholder = "留空由数据库自动生成";
    } else if (col.defaultValue) {
      input.placeholder = `默认：${col.defaultValue}`;
    }

    if (nullCheck) {
      nullCheck.checked = initNull;
      input.disabled = initNull;
      nullCheck.addEventListener("change", () => {
        input.disabled = nullCheck.checked;
      });
    }

    field.append(input);
    if (col.isJson) {
      const jsonBar = node("div", "dbo-row");
      const fmtBtn = btn("格式化 JSON", "np-btn--sm", () => {
        if (nullCheck?.checked) return;
        if (!input.value.trim()) {
          toast("当前内容为空，无法格式化。", "warning");
          return;
        }
        try {
          input.value = JSON.stringify(JSON.parse(input.value), null, 2);
          toast("JSON 已格式化。", "success");
        } catch (e) {
          toast(`JSON 语法错误：${e.message}`, "warning");
        }
      });
      jsonBar.append(fmtBtn);
      field.append(jsonBar);
    }

    form.append(field);
    controls.push({ col, input, nullCheck, isBinaryInput: false, initialVal: initVal, initialNull: initNull });
  }

  body.append(form);

  const collectValues = () => {
    const values = {};
    for (const { col, input, nullCheck, isBinaryInput, initialVal, initialNull } of controls) {
      if (isBinaryInput) {
        const trimmed = input.value.trim();
        if (!trimmed) {
          if (mode !== "edit" && col.isNullable) values[col.name] = null;
          continue;
        }
        values[col.name] = trimmed;
        continue;
      }

      const curNull = Boolean(nullCheck?.checked);
      const curVal = input.value;
      // 编辑模式仅提交实际发生变化的字段，避免静默覆盖未修改的 JSON / 大整数 / 原值
      if (mode === "edit") {
        if (curNull === initialNull && (curNull || curVal === initialVal)) {
          continue;
        }
      }

      if (curNull) {
        values[col.name] = null;
        continue;
      }
      if (col.isAutoIncrement && mode !== "edit" && curVal === "") {
        continue;
      }
      if (col.isJson && curVal.trim()) {
        try {
          JSON.parse(curVal);
        } catch (e) {
          throw new Error(`列 ${col.name} 的 JSON 格式无效：${e.message}`);
        }
      }
      values[col.name] = curVal;
    }

    if (mode === "edit" && Object.keys(values).length === 0) {
      throw new Error("未检测到任何字段修改。");
    }
    return values;
  };

  const handleSave = async (keepOpen) => {
    statusSlot.replaceChildren();
    let values;
    try {
      values = collectValues();
    } catch (e) {
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
      return;
    }
    saveBtn.disabled = true;
    if (saveNextBtn) saveNextBtn.disabled = true;
    try {
      await onSubmit(values);
      if (isClosed()) return;
      if (keepOpen) {
        for (const { col, input, nullCheck } of controls) {
          input.value = "";
          if (nullCheck) {
            nullCheck.checked = col.isNullable;
            input.disabled = col.isNullable;
          }
        }
        statusSlot.replaceChildren(inlineAlert("已保存，可继续录入下一行。", "success"));
      } else {
        close(false);
      }
    } catch (e) {
      if (isClosed()) return;
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    } finally {
      if (!isClosed()) {
        saveBtn.disabled = false;
        if (saveNextBtn) saveNextBtn.disabled = false;
      }
    }
  };

  const saveBtn = btn(mode === "edit" ? "保存修改" : "保存", "np-btn--primary", () => handleSave(false));
  const saveNextBtn = mode === "create" ? btn("保存并继续新增", "", () => handleSave(true)) : null;

  foot.append(btn("取消", "", () => close(false)));
  if (saveNextBtn) foot.append(saveNextBtn);
  foot.append(saveBtn);
  dlg.showModal();
}

export function openCreateTableDialog({ engine, onPreview, onSubmit }) {
  const { dlg, body, foot, close, isClosed } = createDialogShell("新建数据表", true);
  const statusSlot = node("div", "dbo-slot");
  const previewSlot = node("div", "dbo-slot");

  const nameRow = node("div", "dbo-field");
  nameRow.append(node("label", "dbo-field__label", "数据表名称"));
  const nameInput = node("input", "np-input dbo-mono");
  nameInput.placeholder = "例如：custom_notes";
  nameRow.append(nameInput);

  const presets = DATA_TYPE_PRESETS[engine] || DATA_TYPE_PRESETS.sqlite;
  const colsWrap = node("div", "dbo-dialog-form");
  const colRows = [];

  const addColRow = (preset = {}) => {
    const row = node("div", "dbo-filter-row");
    const cName = node("input", "np-input dbo-mono");
    cName.style.width = "140px";
    cName.placeholder = "列名";
    cName.value = preset.name || "";

    const cType = node("input", "np-input dbo-mono");
    cType.style.width = "150px";
    cType.setAttribute("list", "dbo-dtype-list");
    cType.value = preset.dataType || presets[0];

    const cDef = node("input", "np-input");
    cDef.style.width = "110px";
    cDef.placeholder = "默认值";
    cDef.value = preset.defaultValue || "";

    const mkChk = (text, checked) => {
      const l = node("label", "np-check");
      const i = document.createElement("input");
      i.type = "checkbox";
      i.checked = Boolean(checked);
      l.append(i, node("span", "np-check__text", text));
      return { l, i };
    };
    const pk = mkChk("主键", preset.primaryKey);
    const ai = mkChk("自增", preset.autoIncrement);
    const nl = mkChk("可空", preset.nullable ?? true);
    const uq = mkChk("唯一", preset.unique);
    const rmBtn = btn("移除", "np-btn--sm", () => {
      const idx = colRows.indexOf(entry);
      if (idx >= 0) colRows.splice(idx, 1);
      row.remove();
    });

    const entry = { cName, cType, cDef, pk: pk.i, ai: ai.i, nl: nl.i, uq: uq.i };
    colRows.push(entry);
    row.append(cName, cType, cDef, pk.l, ai.l, nl.l, uq.l, rmBtn);
    colsWrap.append(row);
  };

  const dataList = document.createElement("datalist");
  dataList.id = "dbo-dtype-list";
  for (const t of presets) {
    const opt = document.createElement("option");
    opt.value = t;
    dataList.append(opt);
  }

  addColRow({ name: "id", dataType: presets[0], primaryKey: true, autoIncrement: true, nullable: false });
  addColRow({ name: "title", dataType: engine === "sqlite" ? "TEXT" : "varchar(255)", nullable: false });

  const buildPayload = (previewOnly) => ({
    tableName: nameInput.value.trim(),
    columns: colRows.map((r) => ({
      name: r.cName.value.trim(),
      dataType: r.cType.value.trim(),
      nullable: r.nl.checked,
      primaryKey: r.pk.checked,
      autoIncrement: r.ai.checked,
      unique: r.uq.checked,
      defaultValue: r.cDef.value.trim() || null,
    })),
    previewOnly,
  });

  const addRowBtn = btn("添加列", "np-btn--sm", () => addColRow({ dataType: presets[1] || "TEXT" }));
  body.append(statusSlot, dataList, nameRow, node("div", "dbo-row dbo-row--between", ""), colsWrap, previewSlot);
  body.children[3].append(node("span", "dbo-field__label", "列定义"), addRowBtn);

  const prevBtn = btn("预览 SQL", "", async () => {
    statusSlot.replaceChildren();
    try {
      const res = await onPreview(buildPayload(true));
      if (isClosed()) return;
      previewSlot.replaceChildren(node("pre", "dbo-code-block", (res.statements || []).join("\n")));
    } catch (e) {
      if (isClosed()) return;
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    }
  });

  const submitBtn = btn("创建数据表", "np-btn--primary", async () => {
    statusSlot.replaceChildren();
    submitBtn.disabled = true;
    try {
      await onSubmit(buildPayload(false));
      close(false);
    } catch (e) {
      if (isClosed()) return;
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    } finally {
      if (!isClosed()) submitBtn.disabled = false;
    }
  });

  foot.append(btn("取消", "", () => close(false)), prevBtn, submitBtn);
  dlg.showModal();
  nameInput.focus();
}

export function openColumnDialog({ mode, tableName, engine, existingCol, onPreview, onSubmit, onOpenSql }) {
  const isEdit = mode === "edit";
  const { dlg, body, foot, close, isClosed } = createDialogShell(
    isEdit ? `修改列 · ${tableName}.${existingCol.name}` : `新增列 · ${tableName}`,
    false
  );
  const statusSlot = node("div", "dbo-slot");
  const previewSlot = node("div", "dbo-slot");

  const nameInput = node("input", "np-input dbo-mono");
  nameInput.value = isEdit ? existingCol.name : "";
  const typeInput = node("input", "np-input dbo-mono");
  typeInput.value = isEdit ? existingCol.dataType : (DATA_TYPE_PRESETS[engine]?.[1] || "TEXT");
  const defInput = node("input", "np-input");
  defInput.value = isEdit ? (existingCol.defaultValue ?? "") : "";
  defInput.placeholder = "例如：0 或 'active'（留空无默认）";

  const nullLabel = node("label", "np-check");
  const nullChk = document.createElement("input");
  nullChk.type = "checkbox";
  nullChk.checked = isEdit ? Boolean(existingCol.isNullable) : true;
  nullLabel.append(nullChk, node("span", "np-check__text", "允许为 NULL"));

  const f1 = node("div", "dbo-field");
  f1.append(node("label", "dbo-field__label", "列名"), nameInput);
  const f2 = node("div", "dbo-field");
  f2.append(node("label", "dbo-field__label", "数据类型"), typeInput);
  const f3 = node("div", "dbo-field");
  f3.append(node("label", "dbo-field__label", "默认值表达式"), defInput);

  body.append(statusSlot, f1, f2, f3, nullLabel, previewSlot);

  const buildPayload = (previewOnly) => ({
    column: {
      name: nameInput.value.trim(),
      dataType: typeInput.value.trim(),
      nullable: nullChk.checked,
      defaultValue: defInput.value.trim() || null,
    },
    previewOnly,
  });

  const handleRes = (res) => {
    if (res.requiresManualRebuild) {
      const openBtn = res.rebuildScript
        ? btn("在 SQL 控制台打开执行", "np-btn--primary np-btn--sm", () => {
            close(false);
            onOpenSql?.(res.rebuildScript);
          })
        : null;
      statusSlot.replaceChildren(inlineAlert(res.notice || "该列变更需在 SQL 控制台手动执行。", "warning", "", openBtn));
      if (res.rebuildScript) {
        previewSlot.replaceChildren(node("pre", "dbo-code-block", res.rebuildScript));
      } else {
        previewSlot.replaceChildren();
      }
      return false;
    }
    return true;
  };

  const prevBtn = btn("预览 SQL", "", async () => {
    statusSlot.replaceChildren();
    try {
      const res = await onPreview(buildPayload(true));
      if (isClosed()) return;
      if (handleRes(res)) {
        const previewText = res.rebuildScript || (res.statements || []).join("\n") || "无变更";
        previewSlot.replaceChildren(node("pre", "dbo-code-block", previewText));
        if (res.notice) {
          statusSlot.replaceChildren(inlineAlert(res.notice, "info"));
        }
      }
    } catch (e) {
      if (isClosed()) return;
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    }
  });

  const okBtn = btn(isEdit ? "保存变更" : "新增列", "np-btn--primary", async () => {
    statusSlot.replaceChildren();
    okBtn.disabled = true;
    try {
      const res = await onSubmit(buildPayload(false));
      if (isClosed()) return;
      if (handleRes(res)) {
        close(false);
      }
    } catch (e) {
      if (isClosed()) return;
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    } finally {
      if (!isClosed()) okBtn.disabled = false;
    }
  });

  foot.append(btn("取消", "", () => close(false)), prevBtn, okBtn);
  dlg.showModal();
  nameInput.focus();
}

export function openCreateIndexDialog({ tableName, columns, onPreview, onSubmit }) {
  const { dlg, body, foot, close, isClosed } = createDialogShell(`新建索引 · ${tableName}`, false);
  const statusSlot = node("div", "dbo-slot");
  const previewSlot = node("div", "dbo-slot");

  const nameInput = node("input", "np-input dbo-mono");
  nameInput.placeholder = `idx_${tableName}_col`;
  const uqLabel = node("label", "np-check");
  const uqChk = document.createElement("input");
  uqChk.type = "checkbox";
  uqLabel.append(uqChk, node("span", "np-check__text", "唯一索引（UNIQUE）"));

  const colBox = node("div", "dbo-check-grid");
  const selectedCols = [];
  for (const c of columns) {
    const lbl = node("label", "np-check");
    const chk = document.createElement("input");
    chk.type = "checkbox";
    chk.addEventListener("change", () => {
      if (chk.checked) selectedCols.push(c.name);
      else {
        const idx = selectedCols.indexOf(c.name);
        if (idx >= 0) selectedCols.splice(idx, 1);
      }
      if (!nameInput.dataset.touched && selectedCols.length > 0) {
        nameInput.value = `${uqChk.checked ? "ux" : "ix"}_${tableName}_${selectedCols.join("_")}`.slice(0, 60);
      }
    });
    lbl.append(chk, node("span", "np-check__text", c.name));
    colBox.append(lbl);
  }
  nameInput.addEventListener("input", () => (nameInput.dataset.touched = "1"));

  const f1 = node("div", "dbo-field");
  f1.append(node("label", "dbo-field__label", "索引名"), nameInput);
  const f2 = node("div", "dbo-field");
  f2.append(node("label", "dbo-field__label", "选择索引列（按勾选顺序）"), colBox);
  body.append(statusSlot, f1, uqLabel, f2, previewSlot);

  const payload = (previewOnly) => ({
    indexName: nameInput.value.trim(),
    columns: [...selectedCols],
    unique: uqChk.checked,
    previewOnly,
  });

  const prevBtn = btn("预览 SQL", "", async () => {
    statusSlot.replaceChildren();
    try {
      const res = await onPreview(payload(true));
      if (isClosed()) return;
      previewSlot.replaceChildren(node("pre", "dbo-code-block", (res.statements || []).join("\n")));
    } catch (e) {
      if (isClosed()) return;
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    }
  });
  const okBtn = btn("创建索引", "np-btn--primary", async () => {
    statusSlot.replaceChildren();
    okBtn.disabled = true;
    try {
      await onSubmit(payload(false));
      close(false);
    } catch (e) {
      if (isClosed()) return;
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    } finally {
      if (!isClosed()) okBtn.disabled = false;
    }
  });

  foot.append(btn("取消", "", () => close(false)), prevBtn, okBtn);
  dlg.showModal();
}

export function openViewDialog({ existingView, onSubmit }) {
  const isEdit = Boolean(existingView);
  const { dlg, body, foot, close, isClosed } = createDialogShell(isEdit ? `编辑视图 · ${existingView.name}` : "新建视图", true);
  const statusSlot = node("div", "dbo-slot");

  const nameInput = node("input", "np-input dbo-mono");
  nameInput.value = isEdit ? existingView.name : "";
  nameInput.readOnly = isEdit;

  const sqlInput = node("textarea", "np-textarea dbo-sql-editor");
  if (isEdit && existingView.definition) {
    const rawDef = existingView.definition.trim();
    // 仅当以 CREATE ... VIEW 开头时提取 AS 之后的 SELECT，避免截断 PG/MySQL 已返回的 SELECT col AS alias
    const m = /^CREATE\b[\s\S]*?\bVIEW\b[\s\S]*?\bAS\s+([\s\S]+)$/i.exec(rawDef);
    sqlInput.value = (m ? m[1] : rawDef).replace(/;\s*$/, "").trim();
  } else {
    sqlInput.placeholder = "SELECT id, title, status FROM contents WHERE status = 'published'";
  }

  const f1 = node("div", "dbo-field");
  f1.append(node("label", "dbo-field__label", "视图名称"), nameInput);
  const f2 = node("div", "dbo-field");
  f2.append(node("label", "dbo-field__label", "SELECT 定义语句"), sqlInput);
  body.append(statusSlot, f1, f2);

  const okBtn = btn(isEdit ? "更新视图" : "创建视图", "np-btn--primary", async () => {
    statusSlot.replaceChildren();
    okBtn.disabled = true;
    try {
      await onSubmit({ viewName: nameInput.value.trim(), selectSql: sqlInput.value.trim(), replaceExisting: true });
      close(false);
    } catch (e) {
      if (isClosed()) return;
      statusSlot.replaceChildren(inlineAlert(errMessage(e), "danger"));
    } finally {
      if (!isClosed()) okBtn.disabled = false;
    }
  });

  foot.append(btn("取消", "", () => close(false)), okBtn);
  dlg.showModal();
}

export function openStaleDraftsPreviewDialog(items, locale) {
  const { dlg, body, foot, close } = createDialogShell("长期废弃草稿预览（前 50 篇）", true);
  const wrap = node("div", "np-table-wrap");
  const table = node("table", "np-table np-table--middle");
  const thead = document.createElement("thead");
  const hr = document.createElement("tr");
  for (const h of ["ID", "类型", "标题", "最后更新", "关联评论 / 修订"]) {
    hr.append(node("th", "dbo-nowrap", h));
  }
  thead.append(hr);
  const tbody = document.createElement("tbody");
  for (const it of items) {
    const tr = document.createElement("tr");
    tr.append(
      node("td", "dbo-num dbo-nowrap", it.id),
      node("td", "dbo-nowrap", it.type),
      node("td", "", it.title),
      node("td", "dbo-nowrap dbo-num", formatDate(it.updatedAt, locale)),
      node("td", "dbo-nowrap dbo-num", `${it.commentCount} / ${it.revisionCount}`)
    );
    tbody.append(tr);
  }
  table.append(thead, tbody);
  wrap.append(table);
  body.append(wrap);
  foot.append(btn("关闭", "np-btn--primary", () => close(false)));
  dlg.showModal();
}
