import {
  OWNERSHIP_META,
  badge,
  btn,
  errMessage,
  formatNumber,
  inlineAlert,
  node,
  renderEmptyRow,
  renderSkelRows,
} from "./shared.js";

export function createSearchTab(panel, app) {
  let tables = [];
  let loadedTables = false;
  let lastQuery = "";
  const customTables = new Set();

  const card = node("section", "np-card");
  const head = node("div", "np-card__head");
  head.append(
    node("h2", "np-card__title", "全库关键词搜索"),
    node("p", "np-card__desc", "跨数据表检索文本与 JSON 列，按表汇总命中条数与命中列名，点击即可跳转定位记录。")
  );

  const formBody = node("div", "np-card__body dbo-stack");
  const bar = node("div", "dbo-toolbar");
  const kwInput = node("input", "np-input dbo-toolbar__search");
  kwInput.type = "search";
  kwInput.placeholder = "输入要搜索的关键词、旧域名或 ID...";

  const modeSel = node("select", "np-select");
  for (const [v, l] of [["contains", "包含匹配"], ["exact", "精确匹配"], ["prefix", "前缀匹配"]]) {
    modeSel.append(new Option(l, v));
  }

  const scopeSel = node("select", "np-select");
  for (const [v, l] of [["all", "全部业务表"], ["core", "仅核心表"], ["plugins", "仅插件表"], ["custom", "自定义勾选表"]]) {
    scopeSel.append(new Option(l, v));
  }

  const searchBtn = btn("开始搜索", "np-btn--primary", runSearch);
  bar.append(kwInput, modeSel, scopeSel, searchBtn);

  const customPickerSlot = node("div", "dbo-slot");
  const searchErrorSlot = node("div", "dbo-slot");
  formBody.append(bar, customPickerSlot, searchErrorSlot);

  const tblBody = node("div", "np-card__body np-card__body--flush");
  const wrap = node("div", "np-table-wrap");
  const tbl = node("table", "np-table np-table--middle");
  const thead = document.createElement("thead");
  const hr = document.createElement("tr");
  for (const h of ["表名", "归属", "命中行数", "命中列", "操作"]) hr.append(node("th", "dbo-nowrap", h));
  thead.append(hr);
  const tbody = document.createElement("tbody");
  tbl.append(thead, tbody);
  wrap.append(tbl);
  tblBody.append(wrap);

  const foot = node("div", "dbo-pager");
  const footInfo = node("span", "dbo-muted", "输入关键词后点击搜索");
  foot.append(footInfo);

  card.append(head, formBody, tblBody, foot);
  panel.append(card);

  kwInput.addEventListener("keydown", (e) => {
    if (e.key === "Enter") runSearch();
  });
  scopeSel.addEventListener("change", () => renderCustomPicker());

  function renderCustomPicker() {
    if (scopeSel.value !== "custom") {
      customPickerSlot.replaceChildren();
      return;
    }
    const grid = node("div", "dbo-check-grid");
    for (const t of tables) {
      const l = node("label", "np-check dbo-mono");
      const c = document.createElement("input");
      c.type = "checkbox";
      c.checked = customTables.has(t.name);
      c.addEventListener("change", () => {
        if (c.checked) customTables.add(t.name);
        else customTables.delete(t.name);
      });
      const labelText = node("span", "", t.name);
      labelText.title = t.name;
      l.append(c, labelText);
      grid.append(l);
    }
    customPickerSlot.replaceChildren(grid);
  }

  async function ensureTables() {
    if (loadedTables) return;
    try {
      const res = await app.req("/objects?kind=tables&ownership=all&sort=name");
      tables = (res.tables || []).filter((t) => t.kind === "table");
      loadedTables = true;
      renderCustomPicker();
    } catch (e) {
      if (scopeSel.value === "custom") {
        searchErrorSlot.replaceChildren(inlineAlert(`读取数据表清单失败：${errMessage(e)}`, "danger"));
      }
    }
  }

  let searchSeq = 0;

  async function runSearch() {
    const query = kwInput.value.trim();
    if (!query) {
      app.showNotice("请输入要搜索的关键词。", "warning");
      return;
    }
    if (scopeSel.value === "custom" && customTables.size === 0) {
      app.showNotice("请至少勾选一张要搜索的数据表。", "warning");
      return;
    }

    const mySeq = ++searchSeq;
    const matchMode = modeSel.value;
    lastQuery = query;
    searchBtn.disabled = true;
    searchErrorSlot.replaceChildren();
    renderSkelRows(tbody, 5, 5);
    footInfo.textContent = "正在扫描数据表...";

    try {
      const res = await app.req("/search", {
        method: "POST",
        body: {
          query,
          matchMode,
          scope: scopeSel.value === "custom" ? "all" : scopeSel.value,
          tables: scopeSel.value === "custom" ? [...customTables] : null,
        },
      });
      if (mySeq !== searchSeq || app.isDestroyed()) return;
      const failNote = res.failedTables > 0 ? ` · ${res.failedTables} 张表扫描超时/失败已跳过` : "";
      footInfo.textContent = `扫描 ${res.scannedTables} 张表，共命中 ${formatNumber(res.totalMatches)} 行（耗时 ${res.durationMs} ms${failNote}）`;
      if (res.failedTableErrors?.length) {
        searchErrorSlot.replaceChildren(
          inlineAlert(
            `部分数据表扫描失败（已跳过 ${res.failedTables} 张表）`,
            "warning",
            res.failedTableErrors.join("\n")
          )
        );
      }
      if (!res.hits?.length) {
        renderEmptyRow(tbody, 5, `未在所选范围内找到匹配「${query}」的记录。`);
        return;
      }

      const frag = document.createDocumentFragment();
      for (const hit of res.hits) {
        const tr = document.createElement("tr");
        const meta = OWNERSHIP_META[hit.ownership] || { label: hit.ownership, tone: "" };
        const tdOwn = node("td", "dbo-nowrap");
        tdOwn.append(badge(meta.label, meta.tone));
        const tdAct = node("td", "dbo-nowrap");
        tdAct.append(
          btn("查看命中行", "np-btn--sm np-btn--primary", () =>
            app.navigate("tables", { table: hit.tableName, view: "data", q: query, mode: matchMode }, true)
          )
        );
        tr.append(
          node("td", "dbo-mono", hit.tableName),
          tdOwn,
          node("td", "dbo-num dbo-nowrap", formatNumber(hit.matchCount)),
          node("td", "dbo-mono dbo-muted", (hit.matchedColumns || []).join(", ")),
          tdAct
        );
        frag.append(tr);
      }
      tbody.replaceChildren(frag);
    } catch (e) {
      if (mySeq !== searchSeq || app.isDestroyed()) return;
      renderEmptyRow(tbody, 5, `搜索失败：${errMessage(e)}`);
      footInfo.textContent = "搜索失败";
    } finally {
      if (mySeq === searchSeq) searchBtn.disabled = false;
    }
  }

  renderEmptyRow(tbody, 5, "输入关键词并点击「开始搜索」即可跨表检索。");

  return {
    activate() {
      ensureTables();
    },
  };
}
