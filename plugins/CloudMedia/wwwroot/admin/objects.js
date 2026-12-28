import {
  ROLE_LABELS,
  badge,
  button,
  contentCard,
  errorMessage,
  formatBytes,
  loadingInline,
  node,
  renderTableEmpty,
  renderTableSkeleton,
  setButtonLoading,
} from "./shared.js";
import { getPreviewKind, openPreviewDialog, previewKindIcon } from "./preview.js";

export function createObjectsTab({
  container,
  root,
  apiBase,
  req,
  locale,
  canManage,
  objState,
  isDestroyed,
  showNotice,
  updateObjectsTabCount,
  onDataChanged = null,
}) {
  let mounted = false;
  let hasData = false;
  let reqSeq = 0;
  let activeAbort = null;

  const countBadge = badge("0 条");
  const refreshBtn = button("刷新", "ghost", "button", "sm");

  const toolbar = node("div", "np-toolbar cm-toolbar");
  const filterSelect = node("select", "np-select");
  for (const [val, label] of [
    ["all", "全部状态"],
    ["cloud-only", "仅云端（已释放本地）"],
    ["dual", "双活（云端+本地）"],
    ["external", "外部桶导入"],
    ["failed", "核验异常"],
  ]) {
    const opt = document.createElement("option");
    opt.value = val;
    opt.textContent = label;
    filterSelect.append(opt);
  }

  const searchInput = node("input", "np-input cm-toolbar__search");
  searchInput.type = "search";
  searchInput.placeholder = "搜索本地路径或云端对象路径…";
  const searchBtn = button("筛选", "", "button", "sm");
  const resetBtn = button("重置", "ghost", "button", "sm");
  resetBtn.hidden = true;
  toolbar.append(filterSelect, searchInput, searchBtn, resetBtn);

  const tableWrap = node("div", "np-table-wrap");
  const table = node("table", "np-table np-table--middle");
  table.innerHTML =
    "<thead><tr><th>媒体与本地路径</th><th>类型</th><th>云端对象路径</th><th>大小</th><th>副本状态</th><th>操作</th></tr></thead>";
  const tbody = document.createElement("tbody");
  table.append(tbody);
  tableWrap.append(table);

  const pager = node("div", "cm-pager");
  const pagerInfo = node("span", "cm-muted cm-num");
  const pagerRight = node("div", "cm-pager__right");
  const sizeSel = node("select", "np-select np-select--sm cm-pager__size");
  sizeSel.setAttribute("aria-label", "每页显示条数");
  for (const n of [20, 50, 100]) {
    const opt = document.createElement("option");
    opt.value = String(n);
    opt.textContent = `每页 ${n} 条`;
    sizeSel.append(opt);
  }
  const prevBtn = button("上一页", "", "button", "sm");
  const nextBtn = button("下一页", "", "button", "sm");
  pagerRight.append(sizeSel, prevBtn, nextBtn);
  pager.append(pagerInfo, pagerRight);

  function syncControls() {
    filterSelect.value = objState.filter;
    searchInput.value = objState.search;
    sizeSel.value = String(objState.pageSize);
    resetBtn.hidden = objState.filter === "all" && !objState.search;
  }

  async function loadObjects() {
    if (activeAbort) {
      activeAbort.abort();
      activeAbort = null;
    }
    const abortCtrl = typeof AbortController !== "undefined" ? new AbortController() : null;
    activeAbort = abortCtrl;
    const seq = ++reqSeq;
    syncControls();
    tableWrap.setAttribute("aria-busy", "true");
    if (!hasData) {
      tbody.classList.remove("cm-table-loading");
      renderTableSkeleton(tbody, ["68%", "48px", "82%", "56px", "54px", "64px"], 5);
    } else {
      tbody.classList.add("cm-table-loading");
    }
    pagerInfo.replaceChildren(loadingInline("正在加载同步文件…"));
    prevBtn.disabled = true;
    nextBtn.disabled = true;

    const qs = new URLSearchParams({
      filter: objState.filter,
      search: objState.search,
      page: String(objState.page),
      pageSize: String(objState.pageSize),
    });

    try {
      const data = await req(`/objects?${qs}`, { signal: abortCtrl?.signal });
      if (isDestroyed() || seq !== reqSeq) return;
      if (activeAbort === abortCtrl) activeAbort = null;

      const totalPages = Math.max(1, Math.ceil(data.total / data.pageSize));
      if (data.total > 0 && data.items.length === 0 && objState.page > totalPages) {
        objState.page = totalPages;
        return loadObjects();
      }
      if (objState.filter === "all" && !objState.search) {
        updateObjectsTabCount(data.total);
      }
      countBadge.textContent = `${data.total} 条`;
      tbody.classList.remove("cm-table-loading");
      tableWrap.removeAttribute("aria-busy");
      hasData = true;

      if (data.items.length === 0) {
        const hasFilter = objState.filter !== "all" || Boolean(objState.search);
        let actionEl = null;
        if (hasFilter) {
          actionEl = button("重置筛选", "link", "button", "xs");
          actionEl.addEventListener("click", () => {
            objState.filter = "all";
            objState.search = "";
            objState.page = 1;
            loadObjects();
          });
        }
        renderTableEmpty(tbody, 6, hasFilter ? "无匹配的同步文件" : "暂无同步文件", actionEl);
        pagerInfo.textContent = "共 0 条 · 第 1 / 1 页";
        prevBtn.disabled = true;
        nextBtn.disabled = true;
        return;
      }

      // 构造本页可预览列表，便于弹窗内键盘 ← / → 连续翻看
      const previewItems = data.items
        .filter((item) => item.syncState !== "failed" && getPreviewKind(item.remoteKey))
        .map((item) => ({
          key: item.remoteKey,
          fileName: item.localPath.split("/").pop() || item.remoteKey,
          sizeBytes: item.sizeBytes,
          lastModified: item.syncedAt,
          publicUrl: item.publicUrl,
          canImport: false,
        }));
      const previewIndexByKey = new Map(previewItems.map((p, idx) => [p.key, idx]));

      const rows = [];
      for (const item of data.items) {
        const tr = document.createElement("tr");

        const localCell = node("td", "cm-table-cell-wrap");
        if (item.mediaId) {
          const link = node("a", "np-cell-title", `媒体 #${item.mediaId}`);
          link.href = `/admin/media?media=${item.mediaId}`;
          localCell.append(link);
        }
        localCell.append(node("div", "cm-mono cm-muted", item.localPath));

        const roleCell = node("td", "cm-nowrap");
        const roleRow = node("div", "cm-row");
        roleRow.append(badge(ROLE_LABELS[item.role] || item.role));
        if (item.isExternalImport) {
          roleRow.append(badge("外部导入", "info"));
        }
        roleCell.append(roleRow);

        const remoteCell = node("td", "cm-mono cm-table-cell-wrap");
        const previewIdx = previewIndexByKey.get(item.remoteKey);
        if (previewIdx !== undefined) {
          const pBtn = node("button", "cm-file-btn");
          pBtn.type = "button";
          pBtn.dataset.npUi = "custom";
          pBtn.title = "点击在线预览";
          const ico = previewKindIcon(getPreviewKind(item.remoteKey));
          if (ico) pBtn.append(ico);
          pBtn.append(node("span", "cm-file-btn__name", item.remoteKey));
          pBtn.addEventListener("click", () =>
            openPreviewDialog({
              mountRoot: root,
              apiBase,
              req,
              items: previewItems,
              initialIndex: previewIdx,
              locale,
            })
          );
          remoteCell.append(pBtn);
        } else {
          remoteCell.textContent = item.remoteKey;
        }

        const sizeCell = node("td", "cm-num cm-nowrap", formatBytes(item.sizeBytes));

        const stateCell = node("td", "cm-nowrap");
        if (item.syncState === "failed") {
          stateCell.append(badge("云端缺失", "danger"));
        } else if (item.localExists) {
          stateCell.append(badge("双活", "success"));
        } else {
          stateCell.append(badge("仅云端", "warning"));
        }

        const actCell = node("td", "np-col-actions cm-nowrap");
        if (canManage && item.mediaId) {
          if (!item.localExists) {
            const recallBtn = button("拉回本地", "", "button", "xs");
            recallBtn.addEventListener("click", async () => {
              setButtonLoading(recallBtn, true, "拉回中…");
              try {
                const res = await req(`/objects/${item.mediaId}/recall`, { method: "POST" });
                showNotice(`媒体 #${item.mediaId} 已拉回 ${res.affectedFiles} 个文件到本地。`, "success");
                onDataChanged?.();
                await loadObjects();
              } catch (e) {
                showNotice(errorMessage(e), "danger");
              } finally {
                setButtonLoading(recallBtn, false);
              }
            });
            actCell.append(recallBtn);
          } else {
            const syncBtn = button("重传上云", "", "button", "xs");
            syncBtn.addEventListener("click", async () => {
              setButtonLoading(syncBtn, true, "同步中…");
              try {
                const res = await req(`/objects/${item.mediaId}/offload`, { method: "POST" });
                showNotice(`媒体 #${item.mediaId} 处理完成（新同步 ${res.affectedFiles} 个文件）。`, "success");
                onDataChanged?.();
                await loadObjects();
              } catch (e) {
                showNotice(errorMessage(e), "danger");
              } finally {
                setButtonLoading(syncBtn, false);
              }
            });
            actCell.append(syncBtn);
          }
        }

        tr.append(localCell, roleCell, remoteCell, sizeCell, stateCell, actCell);
        rows.push(tr);
      }

      tbody.replaceChildren(...rows);
      pagerInfo.textContent = `共 ${data.total} 条 · 第 ${data.page} / ${totalPages} 页`;
      prevBtn.disabled = data.page <= 1;
      nextBtn.disabled = data.page >= totalPages;
    } catch (e) {
      if (isDestroyed() || seq !== reqSeq || abortCtrl?.signal?.aborted) return;
      if (activeAbort === abortCtrl) activeAbort = null;
      tbody.classList.remove("cm-table-loading");
      tableWrap.removeAttribute("aria-busy");
      hasData = false;
      renderTableEmpty(tbody, 6, errorMessage(e));
      pagerInfo.textContent = "共 0 条 · 第 1 / 1 页";
      prevBtn.disabled = true;
      nextBtn.disabled = true;
    }
  }

  filterSelect.addEventListener("change", () => {
    objState.filter = filterSelect.value;
    objState.page = 1;
    loadObjects();
  });
  searchBtn.addEventListener("click", () => {
    objState.search = searchInput.value.trim();
    objState.page = 1;
    loadObjects();
  });
  searchInput.addEventListener("keydown", (e) => {
    if (e.key === "Enter") {
      e.preventDefault();
      searchBtn.click();
    }
  });
  resetBtn.addEventListener("click", () => {
    objState.filter = "all";
    objState.search = "";
    objState.page = 1;
    loadObjects();
  });
  sizeSel.addEventListener("change", () => {
    objState.pageSize = Number(sizeSel.value) || 20;
    objState.page = 1;
    loadObjects();
  });
  prevBtn.addEventListener("click", () => {
    objState.page = Math.max(1, objState.page - 1);
    loadObjects();
  });
  nextBtn.addEventListener("click", () => {
    objState.page += 1;
    loadObjects();
  });
  refreshBtn.addEventListener("click", async () => {
    setButtonLoading(refreshBtn, true, "刷新中…");
    try {
      await loadObjects();
    } finally {
      setButtonLoading(refreshBtn, false);
    }
  });

  return {
    load() {
      if (!mounted) {
        mounted = true;
        container.replaceChildren(
          contentCard("已同步文件", [toolbar, tableWrap, pager], {
            headerBadges: [countBadge],
            actions: [refreshBtn],
          })
        );
      }
      loadObjects();
    },
  };
}
