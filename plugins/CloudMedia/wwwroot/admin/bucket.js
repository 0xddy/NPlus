import {
  badge,
  button,
  contentCard,
  errorMessage,
  formatBytes,
  formatTime,
  loadingInline,
  node,
  npCheck,
  renderTableEmpty,
  renderTableSkeleton,
  setButtonLoading,
  svgIcon,
} from "./shared.js";
import { getPreviewKind, openPreviewDialog, previewKindIcon } from "./preview.js";

export function createBucketTab({
  container,
  root,
  apiBase,
  req,
  locale,
  canManage,
  isDestroyed,
  showNotice,
  navigate,
}) {
  let mounted = false;
  let hasData = false;
  let dirty = true;
  let reqSeq = 0;
  let activeAbort = null;

  const viewState = {
    prefix: "",
    untrackedOnly: true,
    tokenStack: [""],
    selected: new Set(),
    nextToken: null,
    isTruncated: false,
    importableKeys: [],
    checkboxByKey: new Map(),
  };

  const limitBadge = badge("", "");
  limitBadge.hidden = true;
  const refreshBtn = button("刷新", "ghost", "button", "sm");

  const toolbar = node("div", "np-toolbar cm-toolbar");
  const prefixInput = node("input", "np-input cm-toolbar__search");
  prefixInput.type = "search";
  prefixInput.placeholder = "输入路径前缀跳转";

  const goBtn = button("前往", "", "button", "sm");
  const untrackedToggle = npCheck("cm-untracked-only", "仅显示未入库", viewState.untrackedOnly);

  const endWrap = node("div", "np-toolbar__end");
  const importBtn = button("导入选中项（0）", "primary", "button", "sm");
  endWrap.append(importBtn);
  toolbar.append(prefixInput, goBtn, untrackedToggle.wrap, endWrap);

  const pathBar = node("div", "cm-pathbar");
  pathBar.dataset.npUi = "custom";
  const upBtn = node("button", "cm-pathbar__up");
  upBtn.type = "button";
  upBtn.disabled = true;
  upBtn.append(svgIcon("M8 12.5V4M4.5 7.5L8 4l3.5 3.5"), document.createTextNode("上一级"));
  const pathSep = node("span", "cm-pathbar__sep");
  pathSep.setAttribute("aria-hidden", "true");
  const crumbs = node("nav", "np-crumbs cm-crumbs");
  crumbs.setAttribute("aria-label", "当前目录路径");
  pathBar.append(upBtn, pathSep, crumbs);

  const tableWrap = node("div", "np-table-wrap");
  const table = node("table", "np-table np-table--middle");
  const thead = document.createElement("thead");
  const headTr = document.createElement("tr");

  const checkTh = node("th", "np-col-check");
  const selectAllCb = document.createElement("input");
  selectAllCb.type = "checkbox";
  selectAllCb.setAttribute("aria-label", "全选本页可导入项");
  selectAllCb.disabled = true;
  checkTh.append(selectAllCb);

  headTr.append(
    checkTh,
    node("th", "", "对象 / 目录"),
    node("th", "", "大小"),
    node("th", "", "最后修改"),
    node("th", "", "状态")
  );
  thead.append(headTr);
  const tbody = document.createElement("tbody");
  table.append(thead, tbody);
  tableWrap.append(table);

  const pager = node("div", "cm-pager");
  const pagerInfo = node("span", "cm-muted cm-num");
  const pbtns = node("div", "cm-row");
  const prevBtn = button("上一页", "", "button", "sm");
  const nextBtn = button("下一页", "", "button", "sm");
  pbtns.append(prevBtn, nextBtn);
  pager.append(pagerInfo, pbtns);

  function refreshImportBtn() {
    const label = `导入选中项（${viewState.selected.size}）`;
    importBtn.dataset.npLabel = label;
    importBtn.textContent = label;
    importBtn.disabled = !canManage || viewState.selected.size === 0;
  }

  function syncSelectAll() {
    if (!canManage || viewState.importableKeys.length === 0) {
      selectAllCb.checked = false;
      selectAllCb.indeterminate = false;
      selectAllCb.disabled = true;
      return;
    }
    selectAllCb.disabled = false;
    const selectedCount = viewState.importableKeys.filter((k) => viewState.selected.has(k)).length;
    selectAllCb.checked = selectedCount === viewState.importableKeys.length;
    selectAllCb.indeterminate = selectedCount > 0 && selectedCount < viewState.importableKeys.length;
  }

  function toggleSelection(key) {
    if (viewState.selected.has(key)) viewState.selected.delete(key);
    else viewState.selected.add(key);
    const cb = viewState.checkboxByKey.get(key);
    if (cb) cb.checked = viewState.selected.has(key);
    syncSelectAll();
    refreshImportBtn();
  }

  function renderCrumbs() {
    crumbs.replaceChildren();
    const parts = viewState.prefix.split("/").filter(Boolean);
    upBtn.disabled = parts.length === 0;

    const rootBtn = node("button", "cm-crumb-btn", "根目录");
    rootBtn.type = "button";
    if (parts.length === 0) {
      rootBtn.setAttribute("aria-current", "location");
    } else {
      rootBtn.addEventListener("click", () => openPrefix(""));
    }
    crumbs.append(rootBtn);

    let acc = "";
    parts.forEach((seg, idx) => {
      acc += `${seg}/`;
      const target = acc;
      crumbs.append(node("span", "np-crumbs__sep", "›"));
      const sb = node("button", "cm-crumb-btn", seg);
      sb.type = "button";
      sb.title = target;
      if (idx === parts.length - 1) {
        sb.setAttribute("aria-current", "location");
      } else {
        sb.addEventListener("click", () => openPrefix(target));
      }
      crumbs.append(sb);
    });
  }

  function openPrefix(nextPrefix) {
    viewState.prefix = nextPrefix;
    viewState.tokenStack = [""];
    viewState.selected.clear();
    refreshImportBtn();
    loadBucket("");
  }

  async function loadBucket(continuationToken = "", { forceSkeleton = false } = {}) {
    if (activeAbort) {
      activeAbort.abort();
      activeAbort = null;
    }
    const abortCtrl = typeof AbortController !== "undefined" ? new AbortController() : null;
    activeAbort = abortCtrl;
    const seq = ++reqSeq;
    renderCrumbs();
    tableWrap.setAttribute("aria-busy", "true");
    selectAllCb.checked = false;
    selectAllCb.indeterminate = false;
    selectAllCb.disabled = true;
    viewState.importableKeys = [];
    viewState.checkboxByKey.clear();

    if (!hasData || forceSkeleton) {
      tbody.classList.remove("cm-table-loading");
      renderTableSkeleton(tbody, ["check", "56%", "52px", "124px", "54px"], 5);
    } else {
      tbody.classList.add("cm-table-loading");
    }
    pagerInfo.replaceChildren(loadingInline("正在读取目录…"));
    prevBtn.disabled = true;
    nextBtn.disabled = true;

    const qs = new URLSearchParams({
      prefix: viewState.prefix,
      continuationToken,
      untrackedOnly: String(viewState.untrackedOnly),
      pageSize: "50",
    });

    try {
      const data = await req(`/bucket/objects?${qs}`, { signal: abortCtrl?.signal });
      if (isDestroyed() || seq !== reqSeq) return;
      if (activeAbort === abortCtrl) activeAbort = null;
      tbody.classList.remove("cm-table-loading");
      tableWrap.removeAttribute("aria-busy");
      hasData = true;
      dirty = false;

      if (data.siteMaxSizeBytes > 0) {
        limitBadge.textContent = `单文件上限 ${formatBytes(data.siteMaxSizeBytes)}`;
        limitBadge.hidden = false;
      }

      const folders = data.folders || [];
      const objects = data.objects || [];
      viewState.nextToken = data.nextContinuationToken || null;
      viewState.isTruncated = Boolean(data.isTruncated);
      viewState.importableKeys = objects.filter((o) => o.canImport).map((o) => o.key);
      viewState.checkboxByKey.clear();

      if (folders.length === 0 && objects.length === 0) {
        let actionEl = null;
        if (viewState.untrackedOnly) {
          actionEl = button("显示全部", "link", "button", "xs");
          actionEl.addEventListener("click", () => {
            viewState.untrackedOnly = false;
            untrackedToggle.input.checked = false;
            viewState.tokenStack = [""];
            loadBucket("");
          });
        }
        renderTableEmpty(tbody, 5, viewState.untrackedOnly ? "当前目录暂无未入库文件" : "当前目录为空", actionEl);
        pagerInfo.textContent = "本页 0 个文件 · 0 个目录";
        prevBtn.disabled = viewState.tokenStack.length <= 1;
        nextBtn.disabled = !viewState.isTruncated || !viewState.nextToken;
        syncSelectAll();
        refreshImportBtn();
        return;
      }

      const previewItems = objects
        .filter((o) => getPreviewKind(o.key))
        .map((o) => ({
          key: o.key,
          fileName: o.fileName || o.key.split("/").pop() || o.key,
          sizeBytes: o.sizeBytes,
          lastModified: o.lastModified,
          publicUrl: o.publicUrl,
          canImport: o.canImport,
        }));
      const previewIndexByKey = new Map(previewItems.map((p, idx) => [p.key, idx]));

      const rows = [];
      for (const folder of folders) {
        const tr = document.createElement("tr");
        tr.append(node("td", "np-col-check"));
        const nameCell = node("td");
        const displayFolder =
          viewState.prefix && folder.startsWith(viewState.prefix) ? folder.slice(viewState.prefix.length) : folder;
        const fbtn = node("button", "cm-folder-btn");
        fbtn.type = "button";
        fbtn.dataset.npUi = "custom";
        fbtn.append(
          svgIcon(
            "M2 4.5A1.5 1.5 0 013.5 3h2.8l1.4 1.5h4.8A1.5 1.5 0 0114 6v6a1.5 1.5 0 01-1.5 1.5h-9A1.5 1.5 0 012 12V4.5z",
            "cm-folder-ico"
          ),
          document.createTextNode(displayFolder)
        );
        fbtn.addEventListener("click", () => openPrefix(folder));
        nameCell.append(fbtn);
        tr.append(
          nameCell,
          node("td", "cm-muted cm-nowrap", "目录"),
          node("td", "cm-muted cm-nowrap", "—"),
          node("td", "cm-muted cm-nowrap", "—")
        );
        rows.push(tr);
      }

      for (const obj of objects) {
        const tr = document.createElement("tr");
        const checkTd = node("td", "np-col-check");
        if (obj.canImport && canManage) {
          const cb = document.createElement("input");
          cb.type = "checkbox";
          cb.checked = viewState.selected.has(obj.key);
          cb.addEventListener("change", () => {
            if (cb.checked) viewState.selected.add(obj.key);
            else viewState.selected.delete(obj.key);
            syncSelectAll();
            refreshImportBtn();
          });
          viewState.checkboxByKey.set(obj.key, cb);
          checkTd.append(cb);
        }

        const displayName =
          viewState.prefix && obj.key.startsWith(viewState.prefix) ? obj.key.slice(viewState.prefix.length) : obj.key;
        const keyTd = node("td", "cm-mono cm-table-cell-wrap");
        keyTd.title = obj.key;

        const previewIdx = previewIndexByKey.get(obj.key);
        if (previewIdx !== undefined) {
          const pBtn = node("button", "cm-file-btn");
          pBtn.type = "button";
          pBtn.dataset.npUi = "custom";
          const ico = previewKindIcon(getPreviewKind(obj.key));
          if (ico) pBtn.append(ico);
          pBtn.append(node("span", "cm-file-btn__name", displayName));
          pBtn.addEventListener("click", () =>
            openPreviewDialog({
              mountRoot: root,
              apiBase,
              req,
              items: previewItems,
              initialIndex: previewIdx,
              locale,
              canSelect: canManage,
              isSelected: (k) => viewState.selected.has(k),
              onToggleSelect: toggleSelection,
            })
          );
          keyTd.append(pBtn);
        } else {
          keyTd.textContent = displayName;
        }

        const sizeTd = node("td", "cm-num cm-nowrap", formatBytes(obj.sizeBytes));
        const modTd = node("td", "cm-num cm-nowrap", formatTime(obj.lastModified, locale));
        const statusTd = node("td", "cm-nowrap");

        if (obj.isTracked) {
          const row = node("div", "cm-row");
          row.append(badge(obj.mediaId ? `已入库 #${obj.mediaId}` : "已入库", "success"));
          if (obj.mediaId) {
            const link = node("a", "", "查看");
            link.href = `/admin/media?media=${obj.mediaId}`;
            row.append(link);
          }
          statusTd.append(row);
        } else if (obj.canImport) {
          statusTd.append(badge("可导入", "info"));
        } else {
          statusTd.append(badge(obj.ineligibleReason || "不可导入", "warning"));
        }

        tr.append(checkTd, keyTd, sizeTd, modTd, statusTd);
        rows.push(tr);
      }

      tbody.replaceChildren(...rows);
      syncSelectAll();
      refreshImportBtn();

      pagerInfo.textContent = `本页 ${objects.length} 个文件 · ${folders.length} 个目录`;
      prevBtn.disabled = viewState.tokenStack.length <= 1;
      nextBtn.disabled = !viewState.isTruncated || !viewState.nextToken;
    } catch (e) {
      if (isDestroyed() || seq !== reqSeq || abortCtrl?.signal?.aborted) return;
      if (activeAbort === abortCtrl) activeAbort = null;
      tbody.classList.remove("cm-table-loading");
      tableWrap.removeAttribute("aria-busy");
      hasData = false;
      dirty = true;
      const goSettings = button("前往设置", "link", "button", "xs");
      goSettings.addEventListener("click", () => navigate("settings", true));
      renderTableEmpty(tbody, 5, errorMessage(e), goSettings);
      pagerInfo.textContent = "本页 0 个文件 · 0 个目录";
      prevBtn.disabled = viewState.tokenStack.length <= 1;
      nextBtn.disabled = true;
    }
  }

  upBtn.addEventListener("click", () => {
    const parts = viewState.prefix.split("/").filter(Boolean);
    if (parts.length === 0) return;
    parts.pop();
    openPrefix(parts.length > 0 ? `${parts.join("/")}/` : "");
  });

  selectAllCb.addEventListener("change", () => {
    for (const [key, cb] of viewState.checkboxByKey) {
      cb.checked = selectAllCb.checked;
      if (selectAllCb.checked) viewState.selected.add(key);
      else viewState.selected.delete(key);
    }
    syncSelectAll();
    refreshImportBtn();
  });

  goBtn.addEventListener("click", () => openPrefix(prefixInput.value.trim().replace(/^\/+/, "")));
  prefixInput.addEventListener("keydown", (e) => {
    if (e.key === "Enter") {
      e.preventDefault();
      goBtn.click();
    }
  });
  untrackedToggle.input.addEventListener("change", () => {
    viewState.untrackedOnly = untrackedToggle.input.checked;
    viewState.tokenStack = [""];
    viewState.selected.clear();
    refreshImportBtn();
    loadBucket("");
  });

  importBtn.addEventListener("click", async () => {
    const keys = Array.from(viewState.selected);
    if (keys.length === 0) return;
    setButtonLoading(importBtn, true, "提交导入中…");
    try {
      const run = await req("/bucket/import", { method: "POST", body: { keys } });
      viewState.selected.clear();
      syncSelectAll();
      refreshImportBtn();
      const goOverview = button("查看任务进度", "", "button", "sm");
      goOverview.addEventListener("click", () => navigate("overview", true));
      showNotice(
        `已提交导入任务 #${run.id}（共 ${keys.length} 个文件），完成后将出现在媒体库中。`,
        "success",
        "",
        goOverview
      );
      const curToken = viewState.tokenStack[viewState.tokenStack.length - 1] || "";
      loadBucket(curToken);
    } catch (e) {
      showNotice(errorMessage(e), "danger");
    } finally {
      setButtonLoading(importBtn, false, "", !canManage || viewState.selected.size === 0);
    }
  });

  prevBtn.addEventListener("click", () => {
    if (viewState.tokenStack.length <= 1) return;
    viewState.tokenStack.pop();
    const prevToken = viewState.tokenStack[viewState.tokenStack.length - 1] || "";
    loadBucket(prevToken);
  });
  nextBtn.addEventListener("click", () => {
    if (!viewState.isTruncated || !viewState.nextToken) return;
    viewState.tokenStack.push(viewState.nextToken);
    loadBucket(viewState.nextToken);
  });
  refreshBtn.addEventListener("click", async () => {
    setButtonLoading(refreshBtn, true, "刷新中…");
    try {
      const curToken = viewState.tokenStack[viewState.tokenStack.length - 1] || "";
      await loadBucket(curToken);
    } finally {
      setButtonLoading(refreshBtn, false);
    }
  });

  return {
    reset() {
      if (activeAbort) {
        activeAbort.abort();
        activeAbort = null;
      }
      viewState.prefix = "";
      viewState.tokenStack = [""];
      viewState.selected.clear();
      viewState.nextToken = null;
      viewState.isTruncated = false;
      hasData = false;
      dirty = true;
      refreshImportBtn();
    },
    markDirty() {
      dirty = true;
    },
    load() {
      if (!mounted) {
        mounted = true;
        refreshImportBtn();
        container.replaceChildren(
          contentCard("云端桶文件", [toolbar, pathBar, tableWrap, pager], {
            headerBadges: [limitBadge],
            actions: [refreshBtn],
          })
        );
      }
      if (!hasData || dirty) {
        const curToken = viewState.tokenStack[viewState.tokenStack.length - 1] || "";
        loadBucket(curToken);
      }
    },
  };
}
