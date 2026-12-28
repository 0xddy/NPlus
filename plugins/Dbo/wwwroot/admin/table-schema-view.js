import { openColumnDialog, openConfirmDialog, openCreateIndexDialog } from "./dialogs.js";
import { badge, btn, errMessage, node, renderEmptyRow, showWriteNotice } from "./shared.js";

/** 单表工作区子视图：表结构与索引 + 表级操作（从 table-workspace.js 独立拆分以保持单文件精炼）。 */
export function renderTableSchemaPanel(container, { schema, tableName, app, reloadSchema }) {
  if (!schema) return;
  const isTable = schema.kind === "table";

  const colCard = node("section", "np-card");
  const colHead = node("div", "np-card__head");
  const colRow = node("div", "dbo-row dbo-row--between");
  colRow.append(node("h2", "np-card__title", `列结构（${schema.columns.length}）`));
  if (isTable) {
    colRow.append(
      btn("新增列", "np-btn--primary np-btn--sm", () =>
        openColumnDialog({
          mode: "add",
          tableName,
          engine: app.state.engine,
          onPreview: (p) => app.req(`/tables/${encodeURIComponent(tableName)}/columns`, { method: "POST", body: p }),
          onSubmit: async (p) => {
            const res = await app.req(`/tables/${encodeURIComponent(tableName)}/columns`, { method: "POST", body: p });
            app.showNotice(`已新增列 ${p.column.name}。`, "success");
            void reloadSchema().catch(() => {});
            app.refreshTree?.();
            return res;
          },
        })
      )
    );
  }
  colHead.append(colRow);

  const colBody = node("div", "np-card__body np-card__body--flush");
  const colWrap = node("div", "np-table-wrap");
  const colTbl = node("table", "np-table np-table--middle");
  const cHead = document.createElement("thead");
  const cHr = document.createElement("tr");
  for (const h of ["列名", "类型", "可空", "默认值", "属性"]) cHr.append(node("th", "dbo-nowrap", h));
  cHr.append(node("th", "dbo-col-actions", "操作"));
  cHead.append(cHr);
  const cBody = document.createElement("tbody");

  for (const c of schema.columns) {
    const tr = document.createElement("tr");
    const attrTd = document.createElement("td");
    const attrs = node("div", "dbo-row");
    if (c.isPrimaryKey) attrs.append(badge("PK", "info"));
    if (c.isAutoIncrement) attrs.append(badge("自增", ""));
    if (c.isUnique) attrs.append(badge("唯一", ""));
    if (c.isGenerated) attrs.append(badge("生成列", "warning"));
    if (c.isSensitive) attrs.append(badge("敏感列", "danger"));
    attrTd.append(attrs);

    const actTd = node("td", "dbo-col-actions");
    if (isTable && !c.isGenerated) {
      const ar = node("div", "dbo-actions");
      ar.append(
        btn("编辑", "np-btn--sm", () =>
          openColumnDialog({
            mode: "edit",
            tableName,
            engine: app.state.engine,
            existingCol: c,
            onPreview: (p) => app.req(`/tables/${encodeURIComponent(tableName)}/columns/${encodeURIComponent(c.name)}`, { method: "PUT", body: p }),
            onSubmit: async (p) => {
              const res = await app.req(`/tables/${encodeURIComponent(tableName)}/columns/${encodeURIComponent(c.name)}`, { method: "PUT", body: p });
              if (!res.requiresManualRebuild) {
                app.showNotice(`列 ${c.name} 已更新。`, "success");
                void reloadSchema().catch(() => {});
                app.refreshTree?.();
              }
              return res;
            },
            onOpenSql: (script) => app.navigate("sql", { prefillSql: script }, true),
          })
        ),
        btn("删除", "np-btn--sm np-btn--danger", async () => {
          const ok = await openConfirmDialog({
            title: `删除列 · ${tableName}.${c.name}`,
            message: `确认从表 ${tableName} 永久删除列 ${c.name}？该列数据将无法恢复。`,
            danger: true,
          });
          if (!ok) return;
          try {
            await app.req(`/tables/${encodeURIComponent(tableName)}/columns/${encodeURIComponent(c.name)}`, { method: "DELETE" });
            app.showNotice(`已删除列 ${c.name}。`, "success");
            await reloadSchema();
            app.refreshTree?.();
          } catch (e) {
            app.showNotice(errMessage(e), "danger");
          }
        })
      );
      actTd.append(ar);
    } else {
      actTd.append(node("span", "dbo-muted", "—"));
    }

    tr.append(
      node("td", "dbo-mono", c.name),
      node("td", "dbo-mono dbo-nowrap", c.dataType),
      node("td", "dbo-nowrap", c.isNullable ? "YES" : "NO"),
      node("td", "dbo-mono dbo-muted", c.defaultValue ?? "—"),
      attrTd,
      actTd
    );
    cBody.append(tr);
  }
  colTbl.append(cHead, cBody);
  colWrap.append(colTbl);
  colBody.append(colWrap);
  colCard.append(colHead, colBody);

  // 索引卡片
  const idxCard = node("section", "np-card");
  const idxHead = node("div", "np-card__head");
  const idxRow = node("div", "dbo-row dbo-row--between");
  idxRow.append(node("h2", "np-card__title", `索引（${schema.indexes.length}）`));
  if (isTable) {
    idxRow.append(
      btn("新建索引", "np-btn--sm np-btn--primary", () =>
        openCreateIndexDialog({
          tableName,
          columns: schema.columns,
          onPreview: (p) => app.req(`/tables/${encodeURIComponent(tableName)}/indexes`, { method: "POST", body: p }),
          onSubmit: async (p) => {
            await app.req(`/tables/${encodeURIComponent(tableName)}/indexes`, { method: "POST", body: p });
            app.showNotice(`索引 ${p.indexName} 已创建。`, "success");
            void reloadSchema().catch(() => {});
            app.refreshTree?.();
          },
        })
      )
    );
  }
  idxHead.append(idxRow);

  const idxBody = node("div", "np-card__body np-card__body--flush");
  const idxTbl = node("table", "np-table np-table--middle");
  const iHead = document.createElement("thead");
  const iHr = document.createElement("tr");
  for (const h of ["索引名", "类型", "唯一性", "包含列"]) iHr.append(node("th", "dbo-nowrap", h));
  iHr.append(node("th", "dbo-col-actions", "操作"));
  iHead.append(iHr);
  const iBody = document.createElement("tbody");
  if (!schema.indexes.length) {
    renderEmptyRow(iBody, 5, "该表暂无索引。");
  } else {
    for (const idx of schema.indexes) {
      const tr = document.createElement("tr");
      const actTd = node("td", "dbo-col-actions");
      if (isTable && !idx.isPrimary) {
        const ar = node("div", "dbo-actions");
        ar.append(
          btn("删除", "np-btn--sm np-btn--danger", async () => {
            const ok = await openConfirmDialog({ title: `删除索引 · ${idx.name}`, message: `确认删除索引 ${idx.name}？`, danger: true });
            if (!ok) return;
            try {
              await app.req(`/tables/${encodeURIComponent(tableName)}/indexes/${encodeURIComponent(idx.name)}`, { method: "DELETE" });
              app.showNotice(`索引 ${idx.name} 已删除。`, "success");
              await reloadSchema();
              app.refreshTree?.();
            } catch (e) {
              app.showNotice(errMessage(e), "danger");
            }
          })
        );
        actTd.append(ar);
      } else {
        actTd.append(node("span", "dbo-muted", "—"));
      }
      tr.append(
        node("td", "dbo-mono", idx.name),
        node("td", "dbo-nowrap", idx.type),
        node("td", "dbo-nowrap", idx.isPrimary ? "PRIMARY" : idx.isUnique ? "UNIQUE" : "普通"),
        node("td", "dbo-mono", idx.columns.join(", ")),
        actTd
      );
      iBody.append(tr);
    }
  }
  idxTbl.append(iHead, iBody);
  const idxWrap = node("div", "np-table-wrap");
  idxWrap.append(idxTbl);
  idxBody.append(idxWrap);
  idxCard.append(idxHead, idxBody);

  // 外键与 DDL 卡片
  const ddlCard = node("section", "np-card");
  const ddlHead = node("div", "np-card__head");
  const ddlRow = node("div", "dbo-row dbo-row--between");
  ddlRow.append(node("h2", "np-card__title", "完整 DDL 定义"));
  const ddlActs = node("div", "dbo-head-actions");
  ddlActs.append(
    btn("在 SQL 控制台打开", "np-btn--sm", () => app.navigate("sql", { prefillSql: schema.ddl }, true)),
    btn("复制 DDL", "np-btn--sm", () => navigator.clipboard?.writeText(schema.ddl))
  );
  ddlRow.append(ddlActs);
  ddlHead.append(ddlRow);
  const ddlBody = node("div", "np-card__body dbo-stack");
  if (schema.foreignKeys?.length) {
    const fkLines = schema.foreignKeys.map(
      (fk) => `${fk.name}: (${fk.columns.join(", ")}) → ${fk.referencedTable}(${fk.referencedColumns.join(", ")}) [ON DELETE ${fk.onDelete} / ON UPDATE ${fk.onUpdate}]`
    );
    ddlBody.append(node("div", "dbo-muted", `外键约束：${fkLines.join("；")}`));
  }
  ddlBody.append(node("pre", "dbo-code-block", schema.ddl || "—"));
  ddlCard.append(ddlHead, ddlBody);

  container.replaceChildren(colCard, idxCard, ddlCard);
}

export function renderTableOpsPanel(container, { schema, tableName, app, reloadSchema, onBack, onTableChanged }) {
  if (!schema) return;
  const card = node("section", "np-card");
  const head = node("div", "np-card__head");
  head.append(node("h2", "np-card__title", `表级操作 · ${tableName}`), node("p", "np-card__desc", "重命名、复制表、单表维护以及高危清空与删表操作。"));
  const body = node("div", "np-card__body dbo-stack");
  const grid = node("div", "dbo-tile-grid");

  // 重命名
  const renameTile = node("div", "dbo-tile");
  renameTile.append(node("div", "dbo-tile__title", "重命名数据表"));
  const rnInput = node("input", "np-input dbo-mono");
  rnInput.value = `${tableName}_renamed`;
  renameTile.append(rnInput);
  const rnFoot = node("div", "dbo-tile__foot");
  rnFoot.append(
    btn("执行重命名", "np-btn--primary", async () => {
      const nextName = rnInput.value.trim();
      try {
        await app.req(`/tables/${encodeURIComponent(tableName)}/rename`, { method: "POST", body: { newName: nextName } });
        app.showNotice(`表已重命名为 ${nextName}。`, "success");
        app.refreshTree?.();
        if (app.renameTableTab) {
          app.renameTableTab(tableName, nextName);
        } else {
          app.navigate("tables", { table: nextName, view: "ops" }, true);
        }
      } catch (e) {
        app.showNotice(errMessage(e), "danger");
      }
    })
  );
  renameTile.append(rnFoot);

  // 复制表
  const copyTile = node("div", "dbo-tile");
  copyTile.append(node("div", "dbo-tile__title", "复制数据表"));
  const cpInput = node("input", "np-input dbo-mono");
  cpInput.value = `${tableName}_copy`;
  const cpDataLbl = node("label", "np-check");
  const cpDataChk = document.createElement("input");
  cpDataChk.type = "checkbox";
  cpDataChk.checked = true;
  cpDataLbl.append(cpDataChk, document.createTextNode("同时复制表内数据"));
  copyTile.append(cpInput, cpDataLbl);
  const cpFoot = node("div", "dbo-tile__foot");
  cpFoot.append(
    btn("复制表", "np-btn--primary", async () => {
      try {
        await app.req(`/tables/${encodeURIComponent(tableName)}/copy`, {
          method: "POST",
          body: { targetTable: cpInput.value.trim(), copyData: cpDataChk.checked },
        });
        app.showNotice(`已复制至新表 ${cpInput.value.trim()}。`, "success");
        app.refreshTree?.();
        onTableChanged?.();
      } catch (e) {
        app.showNotice(errMessage(e), "danger");
      }
    })
  );
  copyTile.append(cpFoot);

  // 按当前引擎支持的单表维护动作动态渲染（含 SQLite ANALYZE / PG ANALYZE+VACUUM+REINDEX / MySQL ANALYZE+CHECK+OPTIMIZE）
  const tableMaintActions = (app.state.maintenanceActions || []).filter((a) => a.supportsTableScope);
  const maintList = tableMaintActions.length
    ? tableMaintActions
    : [{ id: "analyze", label: "单表分析（ANALYZE）", description: "针对当前表刷新优化器统计信息。", dangerous: false }];

  const maintTile = node("div", "dbo-tile");
  maintTile.append(
    node("div", "dbo-tile__title", "单表引擎维护"),
    node("p", "dbo-tile__desc", "针对当前表执行引擎支持的维护操作（统计分析、索引重建或碎片整理）。")
  );
  const mtFoot = node("div", "dbo-tile__foot");
  for (const act of maintList) {
    const actBtn = btn(act.label, act.dangerous ? "" : "", async () => {
      if (act.dangerous) {
        const ok = await openConfirmDialog({
          title: `确认执行 · ${act.label}`,
          message: `将对数据表 ${tableName} 执行「${act.label}」：${act.description}`,
          danger: true,
          confirmText: "确认执行",
        });
        if (!ok) return;
      }
      actBtn.disabled = true;
      try {
        const res = await app.req("/maintenance/execute", { method: "POST", body: { action: act.id, tableName } });
        app.showNotice(res.summary, res.succeeded ? "success" : "warning");
      } catch (e) {
        app.showNotice(errMessage(e), "danger");
      } finally {
        actBtn.disabled = false;
      }
    });
    mtFoot.append(actBtn);
  }
  maintTile.append(mtFoot);

  // 清空表
  const truncTile = node("div", "dbo-tile dbo-tile--danger");
  truncTile.append(node("div", "dbo-tile__title", "清空表数据（TRUNCATE）"), node("p", "dbo-tile__desc", "保留表结构，永久清空该表全部数据行。"));
  const resetLbl = node("label", "np-check");
  const resetChk = document.createElement("input");
  resetChk.type = "checkbox";
  resetLbl.append(resetChk, document.createTextNode("重置自增主键序号"));
  truncTile.append(resetLbl);
  const trFoot = node("div", "dbo-tile__foot");
  trFoot.append(
    btn("清空数据表", "np-btn--danger", async () => {
      const ok = await openConfirmDialog({
        title: `清空表 · ${tableName}`,
        message: `确定永久清空表 ${tableName} 的所有记录？此操作不可恢复。`,
        danger: true,
        confirmText: "确认清空",
        requireText: schema.isHighImpact ? tableName : "",
      });
      if (!ok) return;
      try {
        const res = await app.req(`/tables/${encodeURIComponent(tableName)}/truncate`, { method: "POST", body: { resetIdentity: resetChk.checked } });
        showWriteNotice(app, `已清空表 ${tableName}。`, res.cacheWarnings);
        app.refreshTree?.();
        await reloadSchema();
      } catch (e) {
        app.showNotice(errMessage(e), "danger");
      }
    })
  );
  truncTile.append(trFoot);

  // 删除表
  const dropTile = node("div", "dbo-tile dbo-tile--danger");
  dropTile.append(node("div", "dbo-tile__title", "删除数据表（DROP TABLE）"), node("p", "dbo-tile__desc", "彻底删除表结构及全部数据，删除核心表会导致站点不可用。"));
  const drFoot = node("div", "dbo-tile__foot");
  drFoot.append(
    btn("永久删除数据表", "np-btn--danger", async () => {
      const ok = await openConfirmDialog({
        title: `删除数据表 · ${tableName}`,
        message: `即将执行 DROP TABLE ${tableName}，该表结构与数据将彻底销毁。`,
        danger: true,
        confirmText: "永久删除",
        requireText: tableName,
      });
      if (!ok) return;
      try {
        const res = await app.req(`/tables/${encodeURIComponent(tableName)}`, { method: "DELETE", body: { confirmTableName: tableName } });
        showWriteNotice(app, `已永久删除数据表 ${tableName}。`, res.cacheWarnings);
        app.refreshTree?.();
        onBack();
      } catch (e) {
        app.showNotice(errMessage(e), "danger");
      }
    })
  );
  dropTile.append(drFoot);

  grid.append(renameTile, copyTile, maintTile, truncTile, dropTile);
  body.append(grid);
  card.append(head, body);
  container.replaceChildren(card);
}
