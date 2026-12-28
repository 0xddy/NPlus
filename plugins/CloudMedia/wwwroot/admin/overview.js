import {
  ERROR_CODE_LABELS,
  RUN_STATUS_META,
  RUN_TYPE_LABELS,
  badge,
  button,
  contentCard,
  errorMessage,
  formatBytes,
  formatTime,
  inlineAlert,
  node,
  openConfirmDialog,
  renderCardSkeleton,
  setButtonLoading,
} from "./shared.js";

export function createOverviewTab({
  container,
  root,
  req,
  locale,
  canManage,
  isDestroyed,
  isActiveTab,
  showNotice,
  navigate,
  openObjectsWithFilter,
  updateObjectsTabCount,
  onDataChanged = null,
}) {
  let mounted = false;
  let pollTimer = null;
  let overviewSeq = 0;
  let hadActiveRun = false;

  const statusAlertHost = node("div", "cm-stack cm-slot");
  const kpiHost = node("div", "np-kpi-grid");
  const activeRunHost = node("div", "cm-stack cm-slot");
  const actionsHost = node("div", "cm-slot");
  const errorsHost = node("div", "cm-slot");

  function clearPoll() {
    if (pollTimer !== null) {
      clearInterval(pollTimer);
      pollTimer = null;
    }
  }

  function mountSkeleton() {
    kpiHost.replaceChildren(
      ...["已同步媒体", "待同步（仅本地）", "已释放本地（仅云端）", "云端已用体积"].map((label) => {
        const sk = node("div", "np-kpi");
        const valBar = node("span", "np-skel cm-skel-kpi");
        const subBar = node("span", "np-skel cm-skel-bar");
        subBar.style.width = "70%";
        sk.append(node("span", "np-kpi__label", label), valBar, subBar);
        return sk;
      })
    );
    actionsHost.replaceChildren(renderCardSkeleton("批量同步工具", 3));
    container.replaceChildren(statusAlertHost, kpiHost, activeRunHost, actionsHost, errorsHost);
  }

  async function loadOverview() {
    const seq = ++overviewSeq;
    const data = await req("/overview");
    if (isDestroyed() || seq !== overviewSeq) return;
    const hasActiveNow = Boolean(data.activeRun);
    if (hadActiveRun && !hasActiveNow) {
      onDataChanged?.();
      loadErrors().catch(() => {});
    }
    hadActiveRun = hasActiveNow;
    updateObjectsTabCount(data.trackedObjectCount || 0);

    statusAlertHost.replaceChildren();
    if (!data.configured) {
      const goBtn = button("前往配置", "primary", "button", "sm");
      goBtn.addEventListener("click", () => navigate("settings", true));
      statusAlertHost.append(
        inlineAlert("尚未完成 S3 云存储连接配置，媒体库当前使用本地存储。", "warning", "", goBtn)
      );
    } else if (!data.enabled) {
      const goBtn = button("打开设置", "", "button", "sm");
      goBtn.addEventListener("click", () => navigate("settings", true));
      statusAlertHost.append(
        inlineAlert("云存储连接已保存，但「启用云存储」开关尚未开启。", "info", "", goBtn)
      );
    }

    if (data.cloudOnlyObjectCount > 0) {
      statusAlertHost.append(
        inlineAlert(
          `当前共有 ${data.cloudOnlyObjectCount} 个仅云端对象（未保留本地副本）。`,
          "warning",
          "计划停用插件或更换存储桶前，请先执行下方「云端拉回本地」以确保本地文件完整无断链。"
        )
      );
    }

    if (data.unresolvedErrorCount > 0) {
      statusAlertHost.append(
        inlineAlert(
          `有 ${data.unresolvedErrorCount} 条异常记录待处理，可在下方「待处理异常」中一键重试。`,
          "danger"
        )
      );
    }

    const kpis = [
      {
        label: "已同步媒体",
        value: `${data.syncedMediaCount} / ${data.totalMediaCount}`,
        sub: `共追踪 ${data.trackedObjectCount} 个物理对象`,
        filter: "all",
      },
      {
        label: "待同步（仅本地）",
        value: String(data.pendingLocalMediaCount),
        sub: data.pendingLocalMediaCount > 0 ? "可一键执行存量上云" : "全部存量已同步",
        filter: null,
      },
      {
        label: "已释放本地（仅云端）",
        value: String(data.cloudOnlyObjectCount),
        sub: `双活 ${data.dualCopyObjectCount} · 外部导入 ${data.externalImportCount}`,
        filter: "cloud-only",
      },
      {
        label: "云端已用体积",
        value: formatBytes(data.totalCloudBytes),
        sub: data.bucket ? `存储桶：${data.bucket}` : "未绑定存储桶",
        filter: null,
      },
    ];

    kpiHost.replaceChildren(
      ...kpis.map((item) => {
        const elCard = item.filter ? node("button", "np-kpi cm-kpi-btn") : node("div", "np-kpi");
        if (item.filter) {
          elCard.type = "button";
          elCard.addEventListener("click", () => openObjectsWithFilter(item.filter));
        }
        elCard.append(
          node("span", "np-kpi__label", item.label),
          node("span", "np-kpi__value cm-num", item.value),
          node("span", "np-kpi__sub", item.sub)
        );
        return elCard;
      })
    );

    renderActiveRun(data.activeRun);
    renderBatchActions(data);

    if (isActiveTab() && data.activeRun && ["running", "cancelling"].includes(data.activeRun.status)) {
      if (pollTimer === null) {
        pollTimer = setInterval(() => {
          if (!isDestroyed() && isActiveTab()) {
            loadOverview().catch(() => {});
          }
        }, 2000);
      }
    } else {
      clearPoll();
    }
  }

  function renderActiveRun(active) {
    activeRunHost.replaceChildren();
    if (!active) return;

    const meta = RUN_STATUS_META[active.status] || { label: active.status, tone: "" };
    const actions = [];
    if (canManage) {
      if (active.status === "running") {
        const pauseBtn = button("暂停", "", "button", "sm");
        pauseBtn.addEventListener("click", async () => {
          setButtonLoading(pauseBtn, true, "暂停中…");
          try {
            await req(`/sync/runs/${active.id}/pause`, { method: "POST" });
            await loadOverview();
          } catch (e) {
            showNotice(errorMessage(e), "danger");
          } finally {
            setButtonLoading(pauseBtn, false);
          }
        });
        actions.push(pauseBtn);
      } else if (active.status === "paused") {
        const resumeBtn = button("继续执行", "primary", "button", "sm");
        resumeBtn.addEventListener("click", async () => {
          setButtonLoading(resumeBtn, true, "恢复中…");
          try {
            await req(`/sync/runs/${active.id}/resume`, { method: "POST" });
            await loadOverview();
          } catch (e) {
            showNotice(errorMessage(e), "danger");
          } finally {
            setButtonLoading(resumeBtn, false);
          }
        });
        actions.push(resumeBtn);
      }

      const cancelBtn = button("取消任务", "danger-quiet", "button", "sm");
      cancelBtn.addEventListener("click", async () => {
        setButtonLoading(cancelBtn, true, "取消中…");
        try {
          await req(`/sync/runs/${active.id}/cancel`, { method: "POST" });
          await loadOverview();
        } catch (e) {
          showNotice(errorMessage(e), "danger");
        } finally {
          setButtonLoading(cancelBtn, false);
        }
      });
      actions.push(cancelBtn);
    }

    const total = Math.max(active.totalItems || 0, active.processedItems || 0, 1);
    const pct = Math.min(100, Math.round((active.processedItems / total) * 100));
    const prog = node("div", "np-progress cm-run-progress");
    const bar = node("div", "np-progress__bar");
    bar.style.width = `${pct}%`;
    prog.append(bar);

    const metaLine = node(
      "div",
      "cm-muted cm-num",
      `${active.summaryMessage} · 已传输 ${formatBytes(active.bytesTransferred)} · 更新于 ${formatTime(active.updatedAt, locale)}`
    );

    activeRunHost.append(
      contentCard(
        `当前任务 #${active.id} · ${RUN_TYPE_LABELS[active.runType] || active.runType}`,
        [prog, metaLine],
        { headerBadges: [badge(meta.label, meta.tone)], actions }
      )
    );
  }

  function renderBatchActions(data) {
    const hasActive = Boolean(data.activeRun);
    const disabledAll = !canManage || hasActive;
    const lastRun = !hasActive && data.recentRuns?.length > 0 ? data.recentRuns[0] : null;
    const headerBadges = [];
    let desc = "所有批处理任务均在后台分片执行，可随时暂停、恢复或取消。";
    if (lastRun) {
      const meta = RUN_STATUS_META[lastRun.status] || { label: lastRun.status, tone: "" };
      headerBadges.push(badge(`最近：${RUN_TYPE_LABELS[lastRun.runType] || lastRun.runType} · ${meta.label}`, meta.tone));
      const cleanSummary = (lastRun.summaryMessage || "")
        .replace(/^(已完成|已取消|失败|运行中|已暂停)[：:]\s*/, "")
        .replace(/[。.]$/, "");
      desc = `最近任务 #${lastRun.id} · ${cleanSummary} · ${formatTime(lastRun.finishedAt || lastRun.updatedAt, locale)}`;
    }

    const refreshBtn = button("刷新状态", "ghost", "button", "sm");
    refreshBtn.addEventListener("click", async () => {
      setButtonLoading(refreshBtn, true, "刷新中…");
      try {
        await Promise.all([loadOverview(), loadErrors()]);
      } finally {
        setButtonLoading(refreshBtn, false);
      }
    });

    const grid = node("div", "cm-action-grid");
    const defs = [
      {
        type: "offload",
        title: "存量上云",
        desc: "将本地未同步的媒体原件、派生缩略图及编辑原图批量上传至云端，默认保留本地副本。",
        btnLabel: "启动存量上云",
        variant: "primary",
        needConn: true,
      },
      {
        type: "remove_local",
        title: "校验并释放本地",
        desc: "逐条向云端核验对象完整存在且体积一致后，安全清理对应本地副本释放磁盘空间。",
        btnLabel: "释放本地副本",
        variant: "",
        needConn: true,
        needEnabled: true,
      },
      {
        type: "recall",
        title: "云端拉回本地",
        desc: "将仅云端文件原子写回本地磁盘；更换存储桶或停用卸载插件前请先执行此项。",
        btnLabel: "启动拉回本地",
        variant: "",
        needConn: true,
      },
      {
        type: "verify",
        title: "一致性核验",
        desc: "核对对象台账与本地磁盘、云端存储是否一致，刷新副本状态并检出缺失异常。",
        btnLabel: "开始核验",
        variant: "",
        needConn: false,
      },
    ];

    for (const d of defs) {
      const tile = node("div", "cm-action-tile");
      const head = node("div", "cm-action-tile__head");
      head.append(node("div", "cm-action-tile__title", d.title), node("p", "cm-action-tile__desc", d.desc));

      const foot = node("div", "cm-action-tile__foot");
      const btn = button(d.btnLabel, d.variant, "button", "sm");
      btn.disabled = disabledAll || (d.needConn && !data.configured) || (d.needEnabled && !data.enabled);

      const startRun = async () => {
        setButtonLoading(btn, true, "启动中…");
        try {
          await req("/sync/start", { method: "POST", body: { runType: d.type } });
          onDataChanged?.();
          await Promise.all([loadOverview(), loadErrors()]);
        } catch (e) {
          showNotice(errorMessage(e), "danger");
        } finally {
          setButtonLoading(btn, false);
        }
      };

      btn.addEventListener("click", () => {
        if (d.type === "remove_local") {
          openConfirmDialog(root, {
            title: "确认校验并释放本地副本？",
            description:
              "任务会逐条向云端核验对象存在且体积一致后，再删除对应的本地磁盘副本。释放后如需停用插件或换桶，需先执行「云端拉回本地」。",
            confirmLabel: "开始释放本地",
            confirmVariant: "danger",
            loadingLabel: "启动中…",
            onConfirm: async () => {
              await req("/sync/start", { method: "POST", body: { runType: d.type } });
              onDataChanged?.();
              Promise.all([loadOverview(), loadErrors()]).catch(() => {});
            },
          });
          return;
        }
        startRun();
      });

      foot.append(btn);
      tile.append(head, foot);
      grid.append(tile);
    }

    actionsHost.replaceChildren(
      contentCard("批量同步工具", [grid], { headerBadges, desc, actions: [refreshBtn] })
    );
  }

  async function loadErrors() {
    const data = await req("/sync/errors?page=1&pageSize=20");
    if (isDestroyed()) return;
    if (!data.total) {
      errorsHost.replaceChildren();
      return;
    }

    const actions = [];
    if (canManage) {
      const retryAllBtn = button("重试全部异常", "primary", "button", "sm");
      retryAllBtn.addEventListener("click", async () => {
        setButtonLoading(retryAllBtn, true, "重试中…");
        try {
          const res = await req("/sync/errors/retry", { method: "POST", body: {} });
          showNotice(
            `已重试 ${res.retried} 项：成功 ${res.succeeded}，仍失败 ${res.failed}。`,
            res.failed > 0 ? "warning" : "success"
          );
          onDataChanged?.();
          await Promise.all([loadOverview(), loadErrors()]);
        } catch (e) {
          showNotice(errorMessage(e), "danger");
        } finally {
          setButtonLoading(retryAllBtn, false);
        }
      });
      actions.push(retryAllBtn);
    }

    const wrap = node("div", "np-table-wrap");
    const table = node("table", "np-table np-table--middle");
    table.innerHTML = "<thead><tr><th>时间</th><th>类型</th><th>文件路径</th><th>失败原因</th><th>重试</th></tr></thead>";
    const tbody = document.createElement("tbody");
    for (const item of data.items) {
      const tr = document.createElement("tr");
      const typeTd = node("td");
      typeTd.append(badge(ERROR_CODE_LABELS[item.errorCode] || item.errorCode, "danger"));
      tr.append(
        node("td", "cm-num cm-nowrap", formatTime(item.createdAt, locale)),
        typeTd,
        node("td", "cm-mono cm-table-cell-wrap", item.targetPath),
        node("td", "cm-table-cell-wrap", item.errorMessage),
        node("td", "cm-num cm-nowrap", String(item.retryCount))
      );
      tbody.append(tr);
    }
    table.append(tbody);
    wrap.append(table);

    errorsHost.replaceChildren(
      contentCard("待处理异常", [wrap], {
        headerBadges: [badge(`${data.total} 条`, "danger")],
        actions,
        flush: true,
      })
    );
  }

  return {
    load() {
      if (!mounted) {
        mounted = true;
        mountSkeleton();
      }
      Promise.all([loadOverview(), loadErrors()]).catch((e) => {
        if (!isDestroyed()) showNotice(errorMessage(e), "danger");
      });
    },
    clearPoll,
  };
}
