// 零依赖原生 SQL 编辑器：行号栏 + 同步高亮层 + 当前库实时元数据感知补全

const MAX_HIGHLIGHT_CHARS = 50000;
const MAX_SUGGESTIONS = 30;

const COMMON_KEYWORDS = [
  "SELECT", "FROM", "WHERE", "JOIN", "LEFT", "RIGHT", "INNER", "OUTER", "CROSS", "FULL",
  "NATURAL", "ON", "USING", "AS", "AND", "OR", "NOT", "IN", "IS", "NULL", "TRUE", "FALSE",
  "GROUP", "BY", "ORDER", "ASC", "DESC", "HAVING", "LIMIT", "OFFSET", "INSERT", "INTO",
  "VALUES", "UPDATE", "SET", "DELETE", "CREATE", "ALTER", "DROP", "TABLE", "VIEW", "INDEX",
  "TRIGGER", "IF", "EXISTS", "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "UNIQUE", "CHECK",
  "DEFAULT", "CONSTRAINT", "ADD", "COLUMN", "RENAME", "TO", "CASE", "WHEN", "THEN", "ELSE",
  "END", "BETWEEN", "LIKE", "ESCAPE", "CAST", "DISTINCT", "UNION", "ALL", "EXCEPT",
  "INTERSECT", "WITH", "RECURSIVE", "BEGIN", "COMMIT", "ROLLBACK", "TRANSACTION", "EXPLAIN",
  "ANALYZE", "REPLACE", "CONFLICT", "DO", "NOTHING", "RETURNING", "OVER", "PARTITION",
  "WINDOW", "FILTER", "TEMP", "TEMPORARY", "INTEGER", "INT", "BIGINT", "SMALLINT", "TEXT",
  "VARCHAR", "CHAR", "REAL", "FLOAT", "DOUBLE", "DECIMAL", "NUMERIC", "BLOB", "BOOLEAN",
  "BOOL", "DATE", "DATETIME", "TIMESTAMP", "JSON", "UUID", "VACUUM",
];

const DIALECT_KEYWORDS = {
  sqlite: ["PRAGMA", "QUERY", "PLAN", "GLOB", "AUTOINCREMENT"],
  postgresql: ["ILIKE", "JSONB", "SHOW", "TRUNCATE", "SERIAL", "BIGSERIAL", "SIMILAR", "MATERIALIZED"],
  mysql: ["SHOW", "DESCRIBE", "TRUNCATE", "AUTO_INCREMENT", "ENGINE", "UNSIGNED", "FULLTEXT"],
};

const ALL_KEYWORD_SET = new Set([
  ...COMMON_KEYWORDS,
  ...DIALECT_KEYWORDS.sqlite,
  ...DIALECT_KEYWORDS.postgresql,
  ...DIALECT_KEYWORDS.mysql,
]);

const COMMON_FUNCTIONS = [
  "COUNT", "SUM", "AVG", "MIN", "MAX", "COALESCE", "IFNULL", "NULLIF", "LENGTH",
  "LOWER", "UPPER", "TRIM", "LTRIM", "RTRIM", "SUBSTR", "SUBSTRING", "REPLACE",
  "ROUND", "ABS", "RANDOM", "HEX", "GROUP_CONCAT", "JSON_EXTRACT", "DATETIME",
  "DATE", "TIME", "CURRENT_TIMESTAMP", "CURRENT_DATE", "NOW", "EXTRACT",
  "ROW_NUMBER", "RANK", "DENSE_RANK", "LAG", "LEAD", "CONCAT", "CONCAT_WS",
];

const DIALECT_FUNCTIONS = {
  sqlite: ["INSTR", "PRINTF", "TYPEOF", "JSON_TYPE", "JSON_VALID", "JSON_ARRAY_LENGTH", "STRFTIME", "SQLITE_VERSION"],
  postgresql: ["OCTET_LENGTH", "CHAR_LENGTH", "STRING_AGG", "DATE_TRUNC", "TO_CHAR", "PG_SIZE_PRETTY", "PG_TABLE_SIZE", "PG_DATABASE_SIZE", "PG_TOTAL_RELATION_SIZE", "VERSION", "CURRENT_DATABASE"],
  mysql: ["OCTET_LENGTH", "CHAR_LENGTH", "INSTR", "FORMAT", "JSON_VALID", "VERSION", "DATABASE"],
};

const ALL_FUNCTION_SET = new Set([
  ...COMMON_FUNCTIONS,
  ...DIALECT_FUNCTIONS.sqlite,
  ...DIALECT_FUNCTIONS.postgresql,
  ...DIALECT_FUNCTIONS.mysql,
]);

const SQLITE_PRAGMAS = [
  "table_list", "table_info", "table_xinfo", "index_list", "foreign_key_list",
  "journal_mode", "page_size", "page_count", "freelist_count", "wal_checkpoint",
  "integrity_check", "quick_check", "foreign_key_check", "optimize", "cache_size",
  "busy_timeout", "synchronous",
];

const TABLE_CLAUSE_KEYWORDS = new Set([
  "FROM", "JOIN", "INTO", "UPDATE", "TABLE", "TRUNCATE", "DESC", "DESCRIBE",
]);

const COLUMN_CLAUSE_KEYWORDS = new Set([
  "SELECT", "WHERE", "AND", "OR", "ON", "SET", "BY", "HAVING", "DISTINCT",
  "WHEN", "THEN", "ELSE", "IN", "LIKE", "ILIKE", "IS", "NOT", "CASE",
  "BETWEEN", "RETURNING", "VALUES",
]);

const CLAUSE_STOP_WORDS = new Set([
  "WHERE", "ON", "USING", "JOIN", "LEFT", "RIGHT", "INNER", "OUTER", "CROSS",
  "FULL", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "SET", "VALUES",
  "SELECT", "UNION", "EXCEPT", "INTERSECT", "AS", "AND", "OR", "INTO",
  "NATURAL", "WINDOW", "RETURNING", "FOR", "FROM", "WHEN", "THEN", "ELSE",
]);

const MULTI_OPS = ["->>", "->", "<=", ">=", "<>", "!=", "||", "::"];
const SINGLE_OPS = new Set(["=", "<", ">", "+", "-", "*", "/", "%", ";", ",", "(", ")", "."]);

const MIRROR_PROPS = [
  "boxSizing", "fontFamily", "fontSize", "fontWeight", "fontStyle", "fontVariant",
  "letterSpacing", "lineHeight", "paddingTop", "paddingRight", "paddingBottom",
  "paddingLeft", "tabSize", "textIndent", "textTransform", "wordSpacing",
  "borderTopWidth", "borderRightWidth", "borderBottomWidth", "borderLeftWidth",
];

function isIdentStart(ch) {
  return (ch >= "A" && ch <= "Z") || (ch >= "a" && ch <= "z") || ch === "_";
}

function isIdentPart(ch) {
  return isIdentStart(ch) || (ch >= "0" && ch <= "9");
}

function isDigit(ch) {
  return ch >= "0" && ch <= "9";
}

function isHex(ch) {
  return isDigit(ch) || (ch >= "a" && ch <= "f") || (ch >= "A" && ch <= "F");
}

function readDollarTag(text, pos) {
  if (text[pos] !== "$") return null;
  let i = pos + 1;
  if (i < text.length && isIdentStart(text[i])) {
    i++;
    while (i < text.length && isIdentPart(text[i])) i++;
  }
  if (i < text.length && text[i] === "$") {
    return text.slice(pos, i + 1);
  }
  return null;
}

function unquoteIdent(raw) {
  if (!raw) return "";
  if (raw.length >= 2 && raw[0] === '"' && raw[raw.length - 1] === '"') {
    return raw.slice(1, -1).replace(/""/g, '"');
  }
  if (raw.length >= 2 && raw[0] === "`" && raw[raw.length - 1] === "`") {
    return raw.slice(1, -1).replace(/``/g, "`");
  }
  if (raw.length >= 2 && raw[0] === "[" && raw[raw.length - 1] === "]") {
    return raw.slice(1, -1);
  }
  return raw;
}

function quoteIfNeeded(ident, engine) {
  if (/^[A-Za-z_][A-Za-z0-9_]*$/.test(ident)) return ident;
  if (engine === "mysql") {
    return "`" + ident.replace(/`/g, "``") + "`";
  }
  return '"' + ident.replace(/"/g, '""') + '"';
}

function getKeywordsForEngine(engine) {
  const extra = DIALECT_KEYWORDS[engine] || DIALECT_KEYWORDS.sqlite;
  return [...COMMON_KEYWORDS, ...extra];
}

function getFunctionsForEngine(engine) {
  const extra = DIALECT_FUNCTIONS[engine] || DIALECT_FUNCTIONS.sqlite;
  return [...COMMON_FUNCTIONS, ...extra];
}

function tokenizeSql(text, engine, tableNameSet) {
  const tokens = [];
  const len = text.length;
  let i = 0;

  while (i < len) {
    const ch = text[i];
    const next = text[i + 1];

    // 行注释 --
    if (ch === "-" && next === "-") {
      let j = i + 2;
      while (j < len && text[j] !== "\n") j++;
      tokens.push({ type: "comment", text: text.slice(i, j) });
      i = j;
      continue;
    }

    // MySQL 行注释 #
    if (ch === "#" && engine === "mysql") {
      let j = i + 1;
      while (j < len && text[j] !== "\n") j++;
      tokens.push({ type: "comment", text: text.slice(i, j) });
      i = j;
      continue;
    }

    // 块注释 /* ... */
    if (ch === "/" && next === "*") {
      const end = text.indexOf("*/", i + 2);
      const j = end >= 0 ? end + 2 : len;
      tokens.push({ type: "comment", text: text.slice(i, j) });
      i = j;
      continue;
    }

    // 单引号字符串
    if (ch === "'") {
      let j = i + 1;
      while (j < len) {
        if (engine === "mysql" && text[j] === "\\") {
          j += 2;
          continue;
        }
        if (text[j] === "'") {
          if (text[j + 1] === "'") {
            j += 2;
            continue;
          }
          j++;
          break;
        }
        j++;
      }
      tokens.push({ type: "string", text: text.slice(i, Math.min(j, len)) });
      i = Math.min(j, len);
      continue;
    }

    // PostgreSQL dollar-quoted 字符串
    if (ch === "$" && engine === "postgresql") {
      const tag = readDollarTag(text, i);
      if (tag) {
        const closeIdx = text.indexOf(tag, i + tag.length);
        const j = closeIdx >= 0 ? closeIdx + tag.length : len;
        tokens.push({ type: "string", text: text.slice(i, j) });
        i = j;
        continue;
      }
    }

    // 双引号 / 反引号标识符
    if (ch === '"' || ch === "`") {
      let j = i + 1;
      while (j < len) {
        if (text[j] === ch) {
          if (text[j + 1] === ch) {
            j += 2;
            continue;
          }
          j++;
          break;
        }
        j++;
      }
      tokens.push({ type: "ident", text: text.slice(i, j) });
      i = j;
      continue;
    }

    // SQLite 方括号标识符
    if (ch === "[" && engine === "sqlite") {
      const end = text.indexOf("]", i + 1);
      const j = end >= 0 ? end + 1 : len;
      tokens.push({ type: "ident", text: text.slice(i, j) });
      i = j;
      continue;
    }

    // 数值
    if (isDigit(ch) || (ch === "." && next && isDigit(next))) {
      let j = i;
      if (ch === "0" && (next === "x" || next === "X")) {
        j += 2;
        while (j < len && isHex(text[j])) j++;
      } else {
        while (j < len && isDigit(text[j])) j++;
        if (j < len && text[j] === ".") {
          j++;
          while (j < len && isDigit(text[j])) j++;
        }
        if (j < len && (text[j] === "e" || text[j] === "E")) {
          const e = j;
          j++;
          if (j < len && (text[j] === "+" || text[j] === "-")) j++;
          if (j < len && isDigit(text[j])) {
            while (j < len && isDigit(text[j])) j++;
          } else {
            j = e;
          }
        }
      }
      tokens.push({ type: "num", text: text.slice(i, j) });
      i = j;
      continue;
    }

    // 标识符 / 关键字 / 函数 / 实时库表名
    if (isIdentStart(ch)) {
      let j = i + 1;
      while (j < len && isIdentPart(text[j])) j++;
      const word = text.slice(i, j);
      const upper = word.toUpperCase();
      if (ALL_KEYWORD_SET.has(upper)) {
        tokens.push({ type: "kw", text: word });
      } else {
        let k = j;
        while (k < len && (text[k] === " " || text[k] === "\t")) k++;
        if (ALL_FUNCTION_SET.has(upper) || text[k] === "(") {
          tokens.push({ type: "fn", text: word });
        } else if (tableNameSet.has(word.toLowerCase())) {
          tokens.push({ type: "table", text: word });
        } else {
          tokens.push({ type: "plain", text: word });
        }
      }
      i = j;
      continue;
    }

    // 多字符操作符
    let matchedMulti = "";
    for (const op of MULTI_OPS) {
      if (text.startsWith(op, i)) {
        matchedMulti = op;
        break;
      }
    }
    if (matchedMulti) {
      tokens.push({ type: "op", text: matchedMulti });
      i += matchedMulti.length;
      continue;
    }

    // 单字符操作符与标点
    if (SINGLE_OPS.has(ch)) {
      tokens.push({ type: "op", text: ch });
      i++;
      continue;
    }

    // 空白及其他普通字符合并输出，减少 DOM 节点数
    let j = i + 1;
    while (j < len) {
      const c = text[j];
      if (
        c === "-" || c === "#" || c === "/" || c === "'" || c === "$" ||
        c === '"' || c === "`" || c === "[" || isDigit(c) || isIdentStart(c) ||
        SINGLE_OPS.has(c) || c === "!" || c === "<" || c === ">" || c === "|" || c === ":"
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

// 切分当前光标所在语句，并判断是否位于注释/字符串字面量内部；同时生成等长脱敏串（屏蔽注释与字符串）
function analyzeCurrentStatement(text, caret, engine) {
  const len = text.length;
  let stmtStart = 0;
  let stmtEnd = len;
  let foundCaretStmt = false;
  let inProtected = false;
  const maskedChars = new Array(len);

  let i = 0;
  while (i < len) {
    const ch = text[i];
    const next = text[i + 1];

    // 行注释 --
    if (ch === "-" && next === "-") {
      let j = i + 2;
      while (j < len && text[j] !== "\n") j++;
      if (caret > i && caret <= j) inProtected = true;
      for (let k = i; k < j; k++) maskedChars[k] = " ";
      i = j;
      continue;
    }

    // MySQL # 注释
    if (ch === "#" && engine === "mysql") {
      let j = i + 1;
      while (j < len && text[j] !== "\n") j++;
      if (caret > i && caret <= j) inProtected = true;
      for (let k = i; k < j; k++) maskedChars[k] = " ";
      i = j;
      continue;
    }

    // 块注释 /* ... */
    if (ch === "/" && next === "*") {
      const end = text.indexOf("*/", i + 2);
      const j = end >= 0 ? end + 2 : len;
      if (caret > i && (end < 0 ? caret <= len : caret < j)) inProtected = true;
      for (let k = i; k < j; k++) maskedChars[k] = text[k] === "\n" ? "\n" : " ";
      i = j;
      continue;
    }

    // 单引号字符串
    if (ch === "'") {
      let j = i + 1;
      let closed = false;
      while (j < len) {
        if (engine === "mysql" && text[j] === "\\") {
          j += 2;
          continue;
        }
        if (text[j] === "'") {
          if (text[j + 1] === "'") {
            j += 2;
            continue;
          }
          j++;
          closed = true;
          break;
        }
        j++;
      }
      const endPos = Math.min(j, len);
      if (caret > i && (closed ? caret < endPos : caret <= endPos)) inProtected = true;
      for (let k = i; k < endPos; k++) maskedChars[k] = text[k] === "\n" ? "\n" : " ";
      i = endPos;
      continue;
    }

    // PostgreSQL dollar-quoted 字符串
    if (ch === "$" && engine === "postgresql") {
      const tag = readDollarTag(text, i);
      if (tag) {
        const closeIdx = text.indexOf(tag, i + tag.length);
        const j = closeIdx >= 0 ? closeIdx + tag.length : len;
        if (caret > i && (closeIdx < 0 ? caret <= len : caret < j)) inProtected = true;
        for (let k = i; k < j; k++) maskedChars[k] = text[k] === "\n" ? "\n" : " ";
        i = j;
        continue;
      }
    }

    // 引号标识符（保留给表名/别名解析）
    if (ch === '"' || ch === "`") {
      let j = i + 1;
      while (j < len) {
        if (text[j] === ch) {
          if (text[j + 1] === ch) {
            j += 2;
            continue;
          }
          j++;
          break;
        }
        j++;
      }
      for (let k = i; k < j; k++) maskedChars[k] = text[k];
      i = j;
      continue;
    }

    if (ch === "[" && engine === "sqlite") {
      const end = text.indexOf("]", i + 1);
      const j = end >= 0 ? end + 1 : len;
      for (let k = i; k < j; k++) maskedChars[k] = text[k];
      i = j;
      continue;
    }

    if (ch === ";") {
      maskedChars[i] = ";";
      if (!foundCaretStmt) {
        if (caret <= i) {
          stmtEnd = i;
          foundCaretStmt = true;
        } else {
          stmtStart = i + 1;
        }
      }
      i++;
      continue;
    }

    maskedChars[i] = ch;
    i++;
  }

  const maskedStmt = maskedChars.slice(stmtStart, stmtEnd).join("");
  const relCaret = Math.max(0, Math.min(maskedStmt.length, caret - stmtStart));
  return { stmtStart, maskedStmt, relCaret, inProtected };
}

function extractTableReferences(maskedStmt, catalogMap) {
  const referenced = [];
  const referencedSet = new Set();
  const aliasMap = new Map();

  const registerRef = (rawTable, rawAlias) => {
    let name = unquoteIdent(rawTable);
    if (name.includes(".")) {
      const parts = name.split(".");
      name = unquoteIdent(parts[parts.length - 1]);
    }
    const obj = catalogMap.get(name.toLowerCase());
    if (!obj) return;
    if (!referencedSet.has(obj.name.toLowerCase())) {
      referencedSet.add(obj.name.toLowerCase());
      referenced.push(obj);
    }
    if (rawAlias) {
      const alias = unquoteIdent(rawAlias);
      if (alias && !CLAUSE_STOP_WORDS.has(alias.toUpperCase())) {
        aliasMap.set(alias.toLowerCase(), obj);
      }
    }
  };

  const identRe = `(?:"[^"]+"|\`[^\`]+\`|\\[[^\\]]+\\]|[A-Za-z_][A-Za-z0-9_]*)`;
  const tableRefRe = `((?:${identRe}\\s*\\.\\s*)?${identRe})`;
  const aliasOptRe = `(?:\\s+(?:AS\\s+)?(${identRe}))?`;

  // 解析 JOIN / UPDATE / INTO
  const singleClause = new RegExp(`\\b(?:JOIN|UPDATE|INTO)\\s+${tableRefRe}${aliasOptRe}`, "gi");
  let m;
  while ((m = singleClause.exec(maskedStmt)) !== null) {
    registerRef(m[1].replace(/\s*\.\s*/g, "."), m[2]);
  }

  // 解析 FROM 后支持逗号多表（如 FROM contents c, terms t）
  const fromClause = new RegExp(`\\bFROM\\s+`, "gi");
  while ((m = fromClause.exec(maskedStmt)) !== null) {
    let pos = m.index + m[0].length;
    const itemRe = new RegExp(`^\\s*${tableRefRe}${aliasOptRe}`, "i");
    while (pos < maskedStmt.length) {
      const slice = maskedStmt.slice(pos);
      const im = itemRe.exec(slice);
      if (!im) break;
      const tbl = im[1].replace(/\s*\.\s*/g, ".");
      if (CLAUSE_STOP_WORDS.has(tbl.toUpperCase())) break;
      registerRef(tbl, im[2]);
      pos += im[0].length;
      const commaMatch = /^\s*,\s*/.exec(maskedStmt.slice(pos));
      if (!commaMatch) break;
      pos += commaMatch[0].length;
    }
  }

  return { referenced, aliasMap };
}

function findPrecedingKeyword(maskedBefore) {
  const tokens = maskedBefore.match(/[A-Za-z_][A-Za-z0-9_]*|[(),.]/g);
  if (!tokens || !tokens.length) return { immediate: "", nearestClause: "" };
  const immediate = tokens[tokens.length - 1].toUpperCase();
  let nearestClause = "";
  for (let i = tokens.length - 1; i >= 0; i--) {
    const t = tokens[i].toUpperCase();
    if (TABLE_CLAUSE_KEYWORDS.has(t) || COLUMN_CLAUSE_KEYWORDS.has(t) || t === "PRAGMA") {
      nearestClause = t;
      break;
    }
  }
  return { immediate, nearestClause };
}

function matchScore(candidate, query) {
  if (!query) return 100;
  const c = candidate.toLowerCase();
  const q = query.toLowerCase();
  if (c === q) return 400;
  if (c.startsWith(q)) return 300;
  if (c.includes(`_${q}`)) return 200;
  if (c.includes(q)) return 100;
  return 0;
}

function dedupeAndSort(items, limit) {
  const seen = new Set();
  const out = [];
  for (const it of items) {
    const key = `${it.kind}:${it.insertText.toLowerCase()}:${it.meta}`;
    if (seen.has(key)) continue;
    seen.add(key);
    out.push(it);
  }
  out.sort((a, b) => {
    if (b.score !== a.score) return b.score - a.score;
    if (a.label.length !== b.label.length) return a.label.length - b.label.length;
    return a.label.localeCompare(b.label);
  });
  return out.slice(0, limit);
}

export function createSqlEditor(options = {}) {
  const {
    placeholder = "",
    onRun = null,
    onSelectionChange = null,
    getCatalog = () => null,
    getEngine = () => "sqlite",
  } = options;

  const root = document.createElement("div");
  root.className = "dbo-code-editor";

  const gutter = document.createElement("div");
  gutter.className = "dbo-code-editor__gutter";
  gutter.setAttribute("aria-hidden", "true");

  const canvas = document.createElement("div");
  canvas.className = "dbo-code-editor__canvas";

  const hlPre = document.createElement("pre");
  hlPre.className = "dbo-code-editor__hl";
  hlPre.setAttribute("aria-hidden", "true");
  const hlCode = document.createElement("code");
  hlPre.append(hlCode);

  const ta = document.createElement("textarea");
  ta.className = "dbo-code-editor__input";
  ta.placeholder = placeholder;
  ta.spellcheck = false;
  ta.setAttribute("autocomplete", "off");
  ta.setAttribute("autocorrect", "off");
  ta.setAttribute("autocapitalize", "off");

  canvas.append(hlPre, ta);
  root.append(gutter, canvas);

  // 自动补全弹窗挂载到 body，避免被卡片 overflow 裁切
  const popup = document.createElement("div");
  popup.className = "dbo-ac";
  popup.hidden = true;
  popup.setAttribute("role", "listbox");

  const popupList = document.createElement("div");
  popupList.className = "dbo-ac__list";

  const popupFoot = document.createElement("div");
  popupFoot.className = "dbo-ac__foot";
  const footHint = document.createElement("span");
  footHint.textContent = "↑↓ 选择 · Tab / Enter 补全 · Esc 关闭";
  const footMeta = document.createElement("span");
  popupFoot.append(footHint, footMeta);
  popup.append(popupList, popupFoot);
  document.body.append(popup);

  // 离屏镜像节点用于精准测量光标像素位置
  const mirror = document.createElement("div");
  mirror.className = "dbo-code-editor__mirror";
  mirror.setAttribute("aria-hidden", "true");
  document.body.append(mirror);

  let disposed = false;
  let composing = false;
  let lastLineCount = 0;
  let acOpen = false;
  let acItems = [];
  let acIndex = 0;
  let acReplaceStart = 0;
  let acReplaceEnd = 0;

  function getCatalogIndex() {
    const catalog = getCatalog?.();
    const objects = Array.isArray(catalog?.objects) ? catalog.objects : [];
    const map = new Map();
    for (const obj of objects) {
      map.set(obj.name.toLowerCase(), obj);
    }
    return { objects, map, loaded: Boolean(catalog) };
  }

  function syncScroll() {
    hlPre.scrollTop = ta.scrollTop;
    hlPre.scrollLeft = ta.scrollLeft;
    gutter.scrollTop = ta.scrollTop;
  }

  function renderGutter(value) {
    let lines = 1;
    for (let i = 0; i < value.length; i++) {
      if (value.charCodeAt(i) === 10) lines++;
    }
    if (lines === lastLineCount) return;
    lastLineCount = lines;
    const frag = document.createDocumentFragment();
    for (let n = 1; n <= lines; n++) {
      const div = document.createElement("div");
      div.textContent = String(n);
      frag.append(div);
    }
    gutter.replaceChildren(frag);
  }

  function renderHighlight() {
    const value = ta.value;
    const engine = (getEngine?.() || "sqlite").toLowerCase();
    const { map } = getCatalogIndex();
    renderGutter(value);

    const padded = value.endsWith("\n") ? value + " " : value + "\n";
    if (value.length > MAX_HIGHLIGHT_CHARS) {
      hlCode.textContent = padded;
      syncScroll();
      return;
    }

    const tokens = tokenizeSql(value, engine, map);
    const frag = document.createDocumentFragment();
    for (const tok of tokens) {
      if (tok.type === "plain") {
        frag.append(document.createTextNode(tok.text));
      } else {
        const sp = document.createElement("span");
        sp.className = `dbo-tok-${tok.type}`;
        sp.textContent = tok.text;
        frag.append(sp);
      }
    }
    frag.append(document.createTextNode(value.endsWith("\n") ? " " : "\n"));
    hlCode.replaceChildren(frag);
    syncScroll();
  }

  function notifySelection() {
    onSelectionChange?.(ta.selectionEnd > ta.selectionStart);
  }

  function closeAutocomplete() {
    if (!acOpen && popup.hidden) return;
    acOpen = false;
    acItems = [];
    acIndex = 0;
    popup.hidden = true;
  }

  function measureCaretRect(caretPos) {
    const cs = getComputedStyle(ta);
    const taRect = ta.getBoundingClientRect();
    for (const prop of MIRROR_PROPS) {
      mirror.style[prop] = cs[prop];
    }
    mirror.style.width = `${ta.clientWidth}px`;
    mirror.style.whiteSpace = "pre";
    mirror.style.overflowWrap = "normal";
    mirror.style.wordBreak = "normal";

    const before = ta.value.slice(0, caretPos);
    const marker = document.createElement("span");
    marker.textContent = "\u200b";
    mirror.replaceChildren(document.createTextNode(before), marker);

    const left = taRect.left + marker.offsetLeft - ta.scrollLeft;
    const top = taRect.top + marker.offsetTop - ta.scrollTop;
    const lineHeight = parseFloat(cs.lineHeight) || 21;
    return { left, top, bottom: top + lineHeight };
  }

  function positionPopup(caretPos) {
    const rect = measureCaretRect(caretPos);
    const popWidth = Math.min(380, Math.max(260, popup.offsetWidth || 320));
    const popHeight = popup.offsetHeight || 220;
    const vw = window.innerWidth;
    const vh = window.innerHeight;

    let left = Math.round(rect.left);
    if (left + popWidth > vw - 12) left = Math.max(12, vw - popWidth - 12);
    if (left < 12) left = 12;

    let top = Math.round(rect.bottom + 4);
    if (top + popHeight > vh - 12 && rect.top - popHeight - 4 >= 12) {
      top = Math.round(rect.top - popHeight - 4);
    }

    popup.style.left = `${left}px`;
    popup.style.top = `${Math.max(8, top)}px`;
  }

  function buildCompletions(manual) {
    const caret = ta.selectionStart ?? ta.value.length;
    if (ta.selectionEnd !== caret) return null;

    const engine = (getEngine?.() || "sqlite").toLowerCase();
    const { objects, map: catalogMap, loaded } = getCatalogIndex();
    const { stmtStart, maskedStmt, relCaret, inProtected } = analyzeCurrentStatement(ta.value, caret, engine);
    if (inProtected) return null;

    const before = maskedStmt.slice(0, relCaret);
    const { referenced, aliasMap } = extractTableReferences(maskedStmt, catalogMap);

    // 1. 点号列补全：alias. / table.
    const dotMatch = /("[^"]+"|`[^`]+`|\[[^\]]+\]|[A-Za-z_][A-Za-z0-9_]*)\s*\.\s*([A-Za-z0-9_]*)$/.exec(before);
    if (dotMatch) {
      const qual = unquoteIdent(dotMatch[1]).toLowerCase();
      const prefix = dotMatch[2] || "";
      const targetObj = aliasMap.get(qual) || catalogMap.get(qual);
      if (targetObj && Array.isArray(targetObj.columns)) {
        const candidates = [];
        for (const col of targetObj.columns) {
          const ms = matchScore(col.name, prefix);
          if (ms <= 0) continue;
          candidates.push({
            kind: col.isPrimaryKey ? "pk" : "col",
            kindLabel: col.isPrimaryKey ? "PK" : "列",
            label: col.name,
            insertText: col.name,
            insertType: "ident",
            meta: col.dataType || targetObj.name,
            score: ms + (col.isPrimaryKey ? 20 : 10),
          });
        }
        return {
          items: dedupeAndSort(candidates, MAX_SUGGESTIONS),
          replaceStart: caret - prefix.length,
          replaceEnd: caret,
          catalogCount: objects.length,
          catalogLoaded: loaded,
        };
      }
      return null;
    }

    // 2. 非点号前缀提取
    const wordMatch = /([A-Za-z_][A-Za-z0-9_]*)$/.exec(before);
    const prefix = wordMatch ? wordMatch[1] : "";
    if (!manual && prefix.length < 1) return null;

    const beforeWord = before.slice(0, before.length - prefix.length);
    const { immediate, nearestClause } = findPrecedingKeyword(beforeWord);
    const candidates = [];

    const pushTables = (bonus) => {
      for (const obj of objects) {
        const ms = matchScore(obj.name, prefix);
        if (ms <= 0) continue;
        const kindLabel = obj.kind === "view" ? "视图" : obj.kind === "virtual" ? "虚表" : "表";
        candidates.push({
          kind: obj.kind === "view" ? "view" : "table",
          kindLabel,
          label: obj.name,
          insertText: obj.name,
          insertType: "ident",
          meta: `${(obj.columns || []).length} 列`,
          score: ms + bonus,
        });
      }
    };

    const pushKeywords = (bonus) => {
      for (const kw of getKeywordsForEngine(engine)) {
        const ms = matchScore(kw, prefix);
        if (ms <= 0) continue;
        candidates.push({
          kind: "kw",
          kindLabel: "关键字",
          label: kw,
          insertText: kw,
          insertType: "kw",
          meta: "",
          score: ms + bonus,
        });
      }
    };

    const pushFunctions = (bonus) => {
      for (const fn of getFunctionsForEngine(engine)) {
        const ms = matchScore(fn, prefix);
        if (ms <= 0) continue;
        candidates.push({
          kind: "fn",
          kindLabel: "函数",
          label: `${fn}()`,
          insertText: fn,
          insertType: "fn",
          meta: "",
          score: ms + bonus,
        });
      }
    };

    const pushReferencedColumnsAndAliases = (bonus) => {
      for (const [alias, obj] of aliasMap.entries()) {
        const ms = matchScore(alias, prefix);
        if (ms <= 0) continue;
        candidates.push({
          kind: "alias",
          kindLabel: "别名",
          label: alias,
          insertText: alias,
          insertType: "ident",
          meta: `→ ${obj.name}`,
          score: ms + bonus + 15,
        });
      }
      for (const tbl of referenced) {
        for (const col of tbl.columns || []) {
          const ms = matchScore(col.name, prefix);
          if (ms <= 0) continue;
          candidates.push({
            kind: col.isPrimaryKey ? "pk" : "col",
            kindLabel: col.isPrimaryKey ? "PK" : "列",
            label: col.name,
            insertText: col.name,
            insertType: "ident",
            meta: col.dataType ? `${tbl.name} · ${col.dataType}` : tbl.name,
            score: ms + bonus + (col.isPrimaryKey ? 8 : 0),
          });
        }
      }
    };

    if (engine === "sqlite" && immediate === "PRAGMA") {
      for (const pr of SQLITE_PRAGMAS) {
        const ms = matchScore(pr, prefix);
        if (ms <= 0) continue;
        candidates.push({
          kind: "kw",
          kindLabel: "PRAGMA",
          label: pr,
          insertText: pr,
          insertType: "kw",
          meta: "SQLite",
          score: ms + 60,
        });
      }
    } else if (TABLE_CLAUSE_KEYWORDS.has(immediate)) {
      pushTables(70);
      pushKeywords(10);
    } else if (COLUMN_CLAUSE_KEYWORDS.has(nearestClause) && referenced.length > 0) {
      pushReferencedColumnsAndAliases(65);
      pushFunctions(30);
      pushKeywords(25);
      pushTables(10);
    } else {
      pushKeywords(50);
      pushFunctions(40);
      pushTables(35);
    }

    // 避免用户已完整键入唯一匹配的关键字且没有更多选择时强行弹出
    const sorted = dedupeAndSort(candidates, MAX_SUGGESTIONS);
    if (!manual && sorted.length === 1 && sorted[0].insertText.toLowerCase() === prefix.toLowerCase()) {
      return null;
    }

    return {
      items: sorted,
      replaceStart: stmtStart + (relCaret - prefix.length),
      replaceEnd: caret,
      catalogCount: objects.length,
      catalogLoaded: loaded,
    };
  }

  function renderPopup() {
    const frag = document.createDocumentFragment();
    acItems.forEach((item, idx) => {
      const row = document.createElement("div");
      row.className = idx === acIndex ? "dbo-ac__item is-active" : "dbo-ac__item";
      row.setAttribute("role", "option");
      row.setAttribute("aria-selected", idx === acIndex ? "true" : "false");

      const badgeEl = document.createElement("span");
      badgeEl.className = `dbo-ac__kind dbo-ac__kind--${item.kind}`;
      badgeEl.textContent = item.kindLabel;

      const labelEl = document.createElement("span");
      labelEl.className = "dbo-ac__label";
      labelEl.textContent = item.label;

      const metaEl = document.createElement("span");
      metaEl.className = "dbo-ac__meta";
      metaEl.textContent = item.meta;

      row.append(badgeEl, labelEl, metaEl);
      row.addEventListener("mousedown", (e) => {
        e.preventDefault();
        acIndex = idx;
        acceptActiveCompletion();
      });
      frag.append(row);
    });
    popupList.replaceChildren(frag);
    const activeEl = popupList.children[acIndex];
    if (activeEl) activeEl.scrollIntoView({ block: "nearest" });
  }

  function triggerAutocomplete(manual = false) {
    if (disposed || composing) return;
    const res = buildCompletions(manual);
    if (!res || !res.items.length) {
      closeAutocomplete();
      return;
    }
    acItems = res.items;
    acIndex = 0;
    acReplaceStart = res.replaceStart;
    acReplaceEnd = res.replaceEnd;
    footMeta.textContent = res.catalogLoaded ? `当前库 ${res.catalogCount} 对象` : "正在读取库结构...";
    acOpen = true;
    popup.hidden = false;
    renderPopup();
    positionPopup(ta.selectionStart ?? ta.value.length);
  }

  function acceptActiveCompletion() {
    const item = acItems[acIndex];
    if (!item) return;
    const engine = (getEngine?.() || "sqlite").toLowerCase();
    let replacement = item.insertText;
    let cursorOffset = replacement.length;

    if (item.insertType === "fn") {
      replacement = `${item.insertText}()`;
      cursorOffset = replacement.length - 1;
    } else if (item.insertType === "ident") {
      replacement = quoteIfNeeded(item.insertText, engine);
      cursorOffset = replacement.length;
    } else if (item.insertType === "kw") {
      replacement = item.insertText;
      cursorOffset = replacement.length;
    }

    ta.setRangeText(replacement, acReplaceStart, acReplaceEnd, "end");
    const nextPos = acReplaceStart + cursorOffset;
    ta.setSelectionRange(nextPos, nextPos);
    closeAutocomplete();
    renderHighlight();
    notifySelection();
    ta.focus();
  }

  function onInput() {
    renderHighlight();
    notifySelection();
    if (!composing) {
      triggerAutocomplete(false);
    }
  }

  function onKeydown(e) {
    if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
      e.preventDefault();
      closeAutocomplete();
      onRun?.();
      return;
    }
    if (e.ctrlKey && !e.metaKey && !e.altKey && (e.code === "Space" || e.key === " ")) {
      e.preventDefault();
      triggerAutocomplete(true);
      return;
    }
    if (acOpen) {
      if (e.key === "ArrowDown") {
        e.preventDefault();
        acIndex = (acIndex + 1) % acItems.length;
        renderPopup();
        return;
      }
      if (e.key === "ArrowUp") {
        e.preventDefault();
        acIndex = (acIndex - 1 + acItems.length) % acItems.length;
        renderPopup();
        return;
      }
      if (e.key === "Enter" || e.key === "Tab") {
        e.preventDefault();
        acceptActiveCompletion();
        return;
      }
      if (e.key === "Escape") {
        e.preventDefault();
        closeAutocomplete();
        return;
      }
    }
    if (e.key === "Tab") {
      e.preventDefault();
      const s = ta.selectionStart;
      const end = ta.selectionEnd;
      ta.setRangeText("  ", s, end, "end");
      renderHighlight();
      notifySelection();
      return;
    }
    if (e.key === "ArrowLeft" || e.key === "ArrowRight" || e.key === "Home" || e.key === "End") {
      closeAutocomplete();
    }
  }

  const onBlur = () => closeAutocomplete();
  const onDocMouseDown = (e) => {
    if (acOpen && !popup.contains(e.target) && e.target !== ta) {
      closeAutocomplete();
    }
  };
  const onViewportChange = () => {
    if (acOpen) closeAutocomplete();
  };
  const onScroll = () => {
    syncScroll();
    if (acOpen) closeAutocomplete();
  };

  ta.addEventListener("input", onInput);
  ta.addEventListener("keydown", onKeydown);
  ta.addEventListener("scroll", onScroll);
  ta.addEventListener("select", notifySelection);
  ta.addEventListener("keyup", notifySelection);
  ta.addEventListener("mouseup", () => {
    notifySelection();
    closeAutocomplete();
  });
  ta.addEventListener("blur", onBlur);
  ta.addEventListener("compositionstart", () => {
    composing = true;
    closeAutocomplete();
  });
  ta.addEventListener("compositionend", () => {
    composing = false;
    onInput();
  });
  document.addEventListener("mousedown", onDocMouseDown);
  window.addEventListener("resize", onViewportChange);
  window.addEventListener("scroll", onViewportChange, true);

  renderHighlight();

  return {
    el: root,
    getValue: () => ta.value,
    setValue(text) {
      ta.value = text ?? "";
      closeAutocomplete();
      renderHighlight();
      notifySelection();
    },
    hasSelection: () => ta.selectionEnd > ta.selectionStart,
    getSelectedText: () => (ta.selectionEnd > ta.selectionStart ? ta.value.slice(ta.selectionStart, ta.selectionEnd) : ""),
    insertText(text) {
      const start = ta.selectionStart ?? ta.value.length;
      const end = ta.selectionEnd ?? ta.value.length;
      ta.setRangeText(text, start, end, "end");
      closeAutocomplete();
      renderHighlight();
      notifySelection();
      ta.focus();
    },
    focus: () => ta.focus(),
    refreshHighlight: () => renderHighlight(),
    closeAutocomplete,
    dispose() {
      disposed = true;
      closeAutocomplete();
      document.removeEventListener("mousedown", onDocMouseDown);
      window.removeEventListener("resize", onViewportChange);
      window.removeEventListener("scroll", onViewportChange, true);
      popup.remove();
      mirror.remove();
    },
  };
}
