import {
  afterDialogPaint,
  badge,
  button,
  copyText,
  emptyState,
  errorMessage,
  formatBytes,
  formatTime,
  inlineAlert,
  loadingInline,
  node,
  registerDialog,
  svgIcon,
} from "./shared.js";

const IMAGE_EXTS = new Set(["png", "jpg", "jpeg", "webp", "gif", "avif", "bmp", "ico", "svg"]);
const TEXT_EXTS = new Set([
  "txt", "md", "markdown", "json", "xml", "csv", "tsv", "log",
  "yml", "yaml", "ini", "conf", "toml", "css", "js", "mjs", "ts",
  "html", "htm", "sql", "sh", "env",
]);
const AUDIO_EXTS = new Set(["mp3", "wav", "ogg", "m4a", "aac", "flac"]);
const VIDEO_EXTS = new Set(["mp4", "webm", "mov", "ogv"]);

const MAX_BINARY_PROXY_BYTES = 25 * 1024 * 1024;

export function getPreviewKind(key) {
  const clean = String(key || "").split(/[?#]/)[0];
  const dot = clean.lastIndexOf(".");
  if (dot < 0 || dot === clean.length - 1) return null;
  const ext = clean.slice(dot + 1).toLowerCase();
  if (IMAGE_EXTS.has(ext)) return "image";
  if (TEXT_EXTS.has(ext)) return "text";
  if (AUDIO_EXTS.has(ext)) return "audio";
  if (VIDEO_EXTS.has(ext)) return "video";
  return null;
}

export function previewKindIcon(kind) {
  switch (kind) {
    case "image":
      return svgIcon("M2.5 3.5h11a1 1 0 011 1v7a1 1 0 01-1 1h-11a1 1 0 01-1-1v-7a1 1 0 011-1zM3 11l3-3 2.2 2.2L10.5 8 13 11", "cm-file-ico");
    case "text":
      return svgIcon("M4 2.5h5.5L13 6v7.5a1 1 0 01-1 1H4a1 1 0 01-1-1v-10a1 1 0 011-1zM5.5 8h5M5.5 10.8h3.5", "cm-file-ico");
    case "audio":
      return svgIcon("M6 11.5V4.5l7-1.5v7M6 11.5a1.5 1.5 0 11-3 0 1.5 1.5 0 013 0zM13 10a1.5 1.5 0 11-3 0 1.5 1.5 0 013 0z", "cm-file-ico");
    case "video":
      return svgIcon("M2.5 4h11a1 1 0 011 1v6a1 1 0 01-1 1h-11a1 1 0 01-1-1V5a1 1 0 011-1zM6.5 6.2l3.8 1.8-3.8 1.8V6.2z", "cm-file-ico");
    default:
      return null;
  }
}

export function openPreviewDialog({
  mountRoot,
  apiBase,
  req,
  items,
  initialIndex = 0,
  locale = "zh-CN",
  canSelect = false,
  isSelected = null,
  onToggleSelect = null,
}) {
  if (!items || items.length === 0) return;

  const previous = typeof document !== "undefined" ? document.activeElement : null;
  const dialog = node("dialog", "np-dialog np-dialog--lg cm-preview-dialog");
  let index = Math.max(0, Math.min(initialIndex, items.length - 1));
  let loadSeq = 0;
  let closed = false;
  let cleanupScheduled = false;
  let backdropPressed = false;
  let activeAbort = null;
  let activeImg = null;
  let unregister = () => {};

  const head = node("div", "np-dialog__head");
  const titles = node("div", "np-dialog__titles");
  const titleEl = node("h2", "np-dialog__title");
  titleEl.id = `cm-preview-title-${Math.random().toString(36).slice(2, 8)}`;
  dialog.setAttribute("aria-labelledby", titleEl.id);
  const subEl = node("div", "np-dialog__sub cm-num");
  titles.append(titleEl, subEl);

  const headCtrl = node("div", "cm-row");
  const counterEl = node("span", "cm-muted cm-num");
  const prevBtn = node("button", "np-icon-btn", "‹");
  prevBtn.type = "button";
  prevBtn.setAttribute("aria-label", "上一个文件");
  const nextBtn = node("button", "np-icon-btn", "›");
  nextBtn.type = "button";
  nextBtn.setAttribute("aria-label", "下一个文件");
  const closeBtn = node("button", "np-icon-btn", "×");
  closeBtn.type = "button";
  closeBtn.setAttribute("aria-label", "关闭预览");

  if (items.length > 1) {
    headCtrl.append(counterEl, prevBtn, nextBtn);
  }
  headCtrl.append(closeBtn);
  head.append(titles, headCtrl);

  const body = node("div", "np-dialog__body cm-preview-body");
  const stage = node("div", "cm-preview-stage");
  const keyBar = node("div", "cm-preview-keybar");
  const keyText = node("span", "cm-mono cm-muted");
  keyBar.append(keyText);
  body.append(stage, keyBar);

  const foot = node("div", "np-dialog__foot cm-preview-foot");
  const footStart = node("div", "np-dialog__foot-start");
  const selectBtn = button("", "", "button", "sm");
  selectBtn.hidden = true;
  footStart.append(selectBtn);

  const footEnd = node("div", "cm-row");
  const copyUrlBtn = button("复制公开链接", "", "button", "sm");
  const openLink = node("a", "np-btn np-btn--sm", "新标签打开");
  openLink.target = "_blank";
  openLink.rel = "noopener noreferrer";
  const doneBtn = button("关闭", "ghost", "button", "sm");
  footEnd.append(copyUrlBtn, openLink, doneBtn);
  foot.append(footStart, footEnd);

  dialog.append(head, body, foot);

  function clearActiveImage() {
    if (!activeImg) return;
    activeImg.onload = null;
    activeImg.onerror = null;
    activeImg.removeAttribute?.("src");
    activeImg = null;
  }

  function clearAllImages() {
    clearActiveImage();
    const imgs = Array.from(stage.querySelectorAll?.("img") || []);
    for (const img of imgs) {
      img.onload = null;
      img.onerror = null;
      img.removeAttribute?.("src");
    }
  }

  function releaseAllMediaNow() {
    const mediaEls = Array.from(stage.querySelectorAll?.("audio,video") || []);
    for (const m of mediaEls) {
      try {
        m.pause?.();
        m.removeAttribute?.("src");
        m.load?.();
      } catch {
        // ignore detached cleanup errors
      }
    }
  }

  function detachActiveMedia() {
    const mediaEls = Array.from(stage.querySelectorAll?.("audio,video") || []);
    for (const m of mediaEls) {
      m.pause?.();
    }
    if (mediaEls.length > 0) {
      setTimeout(() => {
        for (const m of mediaEls) {
          try {
            m.removeAttribute?.("src");
            m.load?.();
          } catch {
            // ignore detached cleanup errors
          }
        }
      }, 0);
    }
  }

  function abortPendingRequest() {
    if (activeAbort) {
      activeAbort.abort();
      activeAbort = null;
    }
  }

  function cancelPendingLoad() {
    abortPendingRequest();
    clearActiveImage();
    detachActiveMedia();
  }

  function restoreFocus() {
    if (previous?.isConnected && !(typeof document !== "undefined" && document.querySelector?.("dialog[open]"))) {
      try {
        previous.focus?.({ preventScroll: true });
      } catch {
        previous.focus?.();
      }
    }
  }

  function schedulePostClose() {
    if (cleanupScheduled) return;
    cleanupScheduled = true;
    afterDialogPaint(() => {
      abortPendingRequest();
      clearAllImages();
      releaseAllMediaNow();
      dialog.remove();
      restoreFocus();
    });
  }

  function close() {
    if (closed) return;
    closed = true;
    loadSeq++;
    unregister();
    if (dialog.open) dialog.close();
    schedulePostClose();
  }

  unregister = registerDialog(close);

  function buildRawUrl(item) {
    if (item.sizeBytes > MAX_BINARY_PROXY_BYTES && item.publicUrl) {
      return item.publicUrl;
    }
    return `${apiBase}/bucket/preview/raw?key=${encodeURIComponent(item.key)}`;
  }

  function syncSelectButton(item) {
    if (!canSelect || !item.canImport || typeof isSelected !== "function" || typeof onToggleSelect !== "function") {
      selectBtn.hidden = true;
      return;
    }
    selectBtn.hidden = false;
    const checked = Boolean(isSelected(item.key));
    selectBtn.className = checked ? "np-btn np-btn--sm np-btn--primary" : "np-btn np-btn--sm";
    selectBtn.textContent = checked ? "已勾选导入（点击取消）" : "勾选导入到媒体库";
  }

  function updateSub(item, extra = "") {
    const parts = [];
    if (item.sizeBytes !== undefined && item.sizeBytes !== null) parts.push(formatBytes(item.sizeBytes));
    if (extra) parts.push(extra);
    if (item.lastModified) parts.push(formatTime(item.lastModified, locale));
    subEl.textContent = parts.join(" · ");
  }

  async function renderCurrent() {
    const seq = ++loadSeq;
    cancelPendingLoad();
    const item = items[index];
    const kind = getPreviewKind(item.key);
    const name = item.fileName || item.key.split("/").pop() || item.key;

    titleEl.textContent = name;
    updateSub(item);
    keyText.textContent = item.key;

    counterEl.textContent = `${index + 1} / ${items.length}`;
    prevBtn.disabled = index <= 0;
    nextBtn.disabled = index >= items.length - 1;

    const hasPublicUrl = Boolean(item.publicUrl);
    copyUrlBtn.hidden = !hasPublicUrl;
    openLink.hidden = !hasPublicUrl;
    if (hasPublicUrl) openLink.href = item.publicUrl;
    copyUrlBtn.textContent = "复制公开链接";
    syncSelectButton(item);

    stage.className = "cm-preview-stage";
    stage.replaceChildren(loadingInline("正在加载预览…"));

    if (kind === "image") {
      stage.classList.add("cm-preview-stage--image");
      const img = document.createElement("img");
      img.className = "cm-preview-img";
      img.alt = name;
      img.decoding = "async";
      activeImg = img;
      img.onload = () => {
        if (closed || seq !== loadSeq) return;
        activeImg = null;
        const dims = img.naturalWidth && img.naturalHeight ? `${img.naturalWidth} × ${img.naturalHeight} px` : "";
        updateSub(item, dims);
        stage.replaceChildren(img);
      };
      img.onerror = () => {
        if (closed || seq !== loadSeq) return;
        activeImg = null;
        stage.className = "cm-preview-stage";
        stage.replaceChildren(
          emptyState("图片加载失败", "文件可能过大、已损坏或已从存储桶中删除。")
        );
      };
      img.src = buildRawUrl(item);
      return;
    }

    if (kind === "audio") {
      stage.classList.add("cm-preview-stage--media");
      const audio = document.createElement("audio");
      audio.className = "cm-preview-audio";
      audio.controls = true;
      audio.preload = "metadata";
      audio.src = buildRawUrl(item);
      stage.replaceChildren(audio);
      return;
    }

    if (kind === "video") {
      stage.classList.add("cm-preview-stage--video");
      const video = document.createElement("video");
      video.className = "cm-preview-video";
      video.controls = true;
      video.playsInline = true;
      video.preload = "metadata";
      video.src = buildRawUrl(item);
      stage.replaceChildren(video);
      return;
    }

    if (kind === "text") {
      const abortCtrl = typeof AbortController !== "undefined" ? new AbortController() : null;
      activeAbort = abortCtrl;
      try {
        const res = await req(`/bucket/preview/text?key=${encodeURIComponent(item.key)}`, {
          signal: abortCtrl?.signal,
        });
        if (closed || seq !== loadSeq) return;
        if (activeAbort === abortCtrl) activeAbort = null;
        stage.classList.add("cm-preview-stage--text");

        const rawText = res.text ?? "";
        // 默认严格展示原文，避免 JSON.parse 改写 64 位大整数精度；复制始终复制原文。
        let prettyText = null;
        if (res.isJson && !res.truncated) {
          try {
            prettyText = JSON.stringify(JSON.parse(rawText), null, 2);
          } catch {
            prettyText = null;
          }
        }
        let showingPretty = false;

        const bar = node("div", "cm-preview-textbar");
        const leftMeta = node("div", "cm-row");
        leftMeta.append(badge(res.isJson ? "JSON" : "UTF-8 文本"));
        if (res.truncated) {
          leftMeta.append(badge(`已截断 · 仅预览前 ${formatBytes(res.previewBytes)}`, "warning"));
        }

        const rightBtns = node("div", "cm-row");
        const pre = node("pre", "cm-preview-code", rawText);

        if (prettyText !== null && prettyText !== rawText) {
          const toggleFmtBtn = button("格式化预览", "ghost", "button", "xs");
          toggleFmtBtn.addEventListener("click", () => {
            showingPretty = !showingPretty;
            pre.textContent = showingPretty ? prettyText : rawText;
            toggleFmtBtn.textContent = showingPretty ? "查看原文" : "格式化预览";
          });
          rightBtns.append(toggleFmtBtn);
        }

        const copyTextBtn = button("复制原文", "ghost", "button", "xs");
        copyTextBtn.addEventListener("click", async () => {
          try {
            await copyText(rawText);
            copyTextBtn.textContent = "已复制";
            setTimeout(() => {
              if (copyTextBtn.isConnected) copyTextBtn.textContent = "复制原文";
            }, 1500);
          } catch {
            copyTextBtn.textContent = "复制失败";
          }
        });
        rightBtns.append(copyTextBtn);
        bar.append(leftMeta, rightBtns);

        const nodes = [bar];
        if (res.truncated) {
          nodes.push(
            inlineAlert(
              `原文件共 ${formatBytes(res.sizeBytes)}，为保证页面流畅仅加载前 ${formatBytes(res.previewBytes)} 内容。`,
              "info"
            )
          );
        }
        nodes.push(pre);
        stage.replaceChildren(...nodes);
      } catch (e) {
        if (closed || seq !== loadSeq || abortCtrl?.signal?.aborted) return;
        stage.className = "cm-preview-stage";
        stage.replaceChildren(emptyState("无法读取文本内容", errorMessage(e)));
      }
      return;
    }

    stage.replaceChildren(emptyState("暂不支持在线预览此文件类型", "可通过下方公开链接直接下载查看。"));
  }

  prevBtn.addEventListener("click", () => {
    if (index > 0) {
      index--;
      renderCurrent();
    }
  });
  nextBtn.addEventListener("click", () => {
    if (index < items.length - 1) {
      index++;
      renderCurrent();
    }
  });
  closeBtn.addEventListener("click", () => close());
  doneBtn.addEventListener("click", () => close());

  selectBtn.addEventListener("click", () => {
    const item = items[index];
    if (!item || typeof onToggleSelect !== "function") return;
    onToggleSelect(item.key);
    syncSelectButton(item);
  });

  copyUrlBtn.addEventListener("click", async () => {
    const item = items[index];
    if (!item?.publicUrl) return;
    try {
      await copyText(item.publicUrl);
      copyUrlBtn.textContent = "已复制链接";
      setTimeout(() => {
        if (copyUrlBtn.isConnected) copyUrlBtn.textContent = "复制公开链接";
      }, 1500);
    } catch {
      copyUrlBtn.textContent = "复制失败";
    }
  });

  const onKeyDown = (e) => {
    if (items.length <= 1) return;
    if (e.key === "ArrowLeft" && index > 0) {
      e.preventDefault();
      index--;
      renderCurrent();
    } else if (e.key === "ArrowRight" && index < items.length - 1) {
      e.preventDefault();
      index++;
      renderCurrent();
    }
  };
  dialog.addEventListener("keydown", onKeyDown);

  dialog.addEventListener("pointerdown", (e) => {
    backdropPressed = e.target === dialog;
  });
  dialog.addEventListener("click", (e) => {
    if (backdropPressed && e.target === dialog) close();
    backdropPressed = false;
  });

  dialog.addEventListener("close", close, { once: true });

  ((typeof document !== "undefined" && document.body) || mountRoot).append(dialog);
  dialog.showModal?.();
  renderCurrent();
}
