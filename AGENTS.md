# NPlus 插件开发规范（AGENTS.md）

> 本文为 `NPlus` 仓库内所有 NetPress 第三方插件的统一开发、UI 交互与交付规范；用户对当前任务的明确指令优先。

---

## 1. 架构与工程红线

- **零宿主基座改动**：严禁修改 NetPress 宿主源码或核心数据表；插件仅依赖 `NetPress.Sdk`、`NetPress.Sdk.Data` 及标准托管库，保持主题无关，可直接打包为标准 `.nupkg` 安装到任意 NetPress 站点。
- **命名与数据隔离**：
  - 插件 ID 统一采用 `netpress.<plugin-slug>`（全小写、连字符分隔），数据库表前缀为 `netpress_<plugin_slug>_`。
  - 数据上下文继承 `PluginDbContext`，迁移统一使用 `PluginColumnTypes`，确保 SQLite / PostgreSQL / MySQL 三库共用一套迁移。
  - 高频流水/日志/对象追踪表须显式标记 `ExcludeFromPublicOutputRevision()`，避免无谓触发全站输出缓存失效。
- **动态卸载安全（ALC）**：
  - 优先纯托管依赖（无原生 C/C++ 绑定）；单例资源实现 `IDisposable`。
  - 后台 API 全部使用原生 `RequestDelegate` 与 `System.Text.Json` 源生成上下文（零运行时反射缓存）。
  - 禁止使用 `DateTime.Now` / `UtcNow`（统一注入 `TimeProvider`）；禁止同步阻塞调用（`.Result` / `.Wait()` / `Thread.Sleep`）。
- **代码结构优雅精炼**：
  - 追求高效精炼，避免过度抽象与极端边缘条件下的过度防御代码。
  - 后端按领域分目录（如 `Admin/`、`Data/`、`Settings/`、`Sync/`），避免千行上帝类。
  - 前端后台模块遵循 NetPress 官方插件（如 `SeoTools`、`Redirection`）的多模块组织方式，将路由壳（`<plugin>.js`）、公共基础件（`shared.js`）、弹窗组件（如 `preview.js`）及各独立 Tab 拆分为单一职责的原生 ES 模块（单文件控制在 150–400 行左右），禁止将全部界面堆砌进单个超大 `.js` 文件。

---

## 2. 后台页面间隔与布局标准（强约束）

所有插件后台页面必须与 NetPress 官方内置插件（如 `TurboCache`、`Mailer`）保持像素级一致的视觉节奏：

### 2.1 容器与垂直间距基准

| 区域 | 标准类名与实现要求 | 固定间距标准 |
| --- | --- | --- |
| 页面根容器 | `<div class="np-admin-page <prefix>-admin">`（最大宽度 `60rem` / `960px`） | 子项垂直间距固定 **`16px`**（`var(--npa-sp-4)`） |
| 页面标题 | 由宿主后台根据注册的 `AdminModulePage.Title` 自动渲染 | 插件内**禁止**再重复输出 `.np-page-header` 或 `<h1>` |
| 顶部分区标签栏 | `<nav class="np-tabs np-tabs--line" role="tablist">`（激活项用 `.is-current` + `aria-selected="true"` + `aria-current="page"`） | 自带 `margin-bottom: 16px` + 网格间距 `16px` = **Tabs 到首张卡片固定 `32px`** |
| 全局状态/通知槽 | `<div class="np-admin-status <prefix>-stack" aria-live="polite">` | 空状态由 `.np-admin-status:empty { display: none; }` 自动折叠，**不得占位** |
| 动态条件槽位 | 面板内条件渲染的容器（告警、活跃进度、异常表、诊断结果等）必须加空态折叠类（如 `.<prefix>-slot:empty { display: none !important; }`） | **严禁**空 `<div>` 留在 Grid 中造成 `32px`/`48px` 双倍空隙 |
| 面板与卡片间距 | `.<prefix>-panels` / `.<prefix>-panel` / `.<prefix>-form` 使用 `display: grid; gap: var(--npa-sp-4); min-width: 0;` | 卡片与卡片之间固定 **`16px`** |
| 卡片结构 | `<section class="np-card">` → `.np-card__head`（`.np-card__title` + 徽标/操作 + `.np-card__desc`）→ `.np-card__body`（全宽表格用 `.np-card__body--flush`） | 禁止在 `.np-card__body` 中直接裸放 `<h2>` |
| 指标与动作区 | 4 列 KPI 使用 `.np-kpi-grid` + `.np-kpi`（`__label` / `__value` / `__sub`）；卡片内操作行使用 `.np-card-actions` | 与宿主后台完全一致 |

### 2.2 导航与页面拆分原则

- **SPA 无刷新切换**：多 Tab 插件统一拦截 Tab 点击（`dataset.enhanceNav = "false"` + `history.pushState`），同时监听 `np:app-popstate` 与键盘左右/Home/End 切换；每个 Tab 路由均须在后端 `Admin.Pages.Module(...)` 注册，保证直接刷新和收藏链接可用。
- **大数据列表独立 Tab**：凡涉及搜索、筛选、分页的数据列表（如同步文件台账、日志、审计记录、风险列表），**必须拆分为独立 Tab 页签**并配备完整分页栏（总条数 + 页码 + 每页条数切换），禁止塞在「概览」仪表盘底部。

---

## 3. UI 组件、表单与交互体验规范

### 3.1 原生 NPUI 与设计变量

- **100% 复用 NPUI 组件与真实 `--npa-*` Token**：严禁使用未定义变量名（如 `--npa-line`、`--npa-ink`、`--npa-radius`）或硬编码浅色色值，统一使用 `--npa-border`、`--npa-border-subtle`、`--npa-surface`、`--npa-surface-subtle`、`--npa-surface-sunken`、`--npa-text-heading`、`--npa-text-body`、`--npa-text-2`、`--npa-text-3`、`--npa-accent`、`--npa-r-*`、`--npa-sp-*`，确保亮/暗主题及站点皮肤完美一致。
- **禁止裸原生控件与浏览器弹窗**：控件全部套用 `.np-input` / `.np-select` / `.np-textarea` / `.np-switch` / `.np-check` / `.np-btn`；二次确认与文件预览统一使用原生 `<dialog class="np-dialog">`，禁止使用 `window.confirm` / `window.alert`。
- **原生 `<dialog>` 必须非阻塞关闭（详见 [plugins/GEMINI.md](plugins/GEMINI.md)）**：点击 `×` / 取消 / 遮罩 / `Esc` 时同步路径只允许调用 `dialog.close()`；`dialog.remove()`、回焦（`focus({ preventScroll: true })`）、请求中止、媒体/图片清理（禁用 `img.src = ""`）及 Promise `resolve` / `onDismiss` 一律延后至 `rAF(() => setTimeout(fn, 0))` 绘制帧后执行；`<dialog>` 挂在 `document.body`，保存成功后立即关窗并将列表/详情刷新改为非阻塞后台执行。

### 3.2 表单、默认值与文案

- **可扩展枚举用下拉框**：服务商、类型、策略等超过 3 项且未来会持续扩充的选择项，**一律使用原生 `<select class="np-select">` 下拉框**，禁止横向平铺卡片阵列。
- **设置表单结构**：统一使用 `<fieldset class="np-fieldset np-settings">` + `.np-settings__row`（桌面端 `200px` 左标签 + `var(--npa-sp-8)` 列距，移动端 `<=782px` 自动单列堆叠）；主开关用 `.np-switch`。
- **全表单如实回显**：设置表单所有字段（含 `Secret Access Key` / `API Key` 等凭证字段）面向有管理权限的管理员**如实完整回显真实值，提交什么即保存什么**，禁止设计“留空即不修改”黑盒（数据库持久化仍须 DataProtection 加密，审计日志须登记敏感字段脱敏）。
- **默认勾选与分层克制**：
  - 高风险、不可逆或易掩盖错误的选项（如删除附件联动删云端、异常静默降级）**默认关闭**。
  - 主界面只保留用户最常决策的 3–4 个核心项；底层协议兼容、兜底与低频参数收进原生折叠面板 `<details class="np-box">`（右侧展示默认/已自定义徽标与一键恢复推荐值）。
- **文案产品化、去废话**：
  - 禁止暴露内部字段名、协议字段或工程术语（如 `PublicBaseUrl`、`RemoteKey`、`HeadObject`、`零拷贝`）。
  - 语义自明的开关（如「启用云存储」）不堆砌整行废话说明；不在复选框下方混放不相关的全局限制提示。

### 3.3 加载态与表格对齐

- **先出完整框架，再在列表内展示骨架 Loading 与空态（全周期不换框架）**：
  - 凡请求列表/远端目录的页面，无论处于**加载中、空目录/无数据、还是请求失败**，都**必须保持完整卡片壳、工具条、路径栏、表头（`<thead>`）与底部分页栏始终在位不隐藏、不塌陷**。
  - 加载中仅在 `<tbody>` 内展示 5 行原生 `.np-skel` 骨架条并在状态位展示轻量 `.np-spinner`；空态/失败态仅在 `<tbody>` 内渲染 `<tr class="np-table__empty"><td colspan="...">`（附 `.np-table__empty-actions` 轻量快捷操作），严禁隐藏表格替换整块视图。
  - 目录浏览的面包屑路径栏独立承担当前路径与「上一级」导航，工具条的前缀跳转输入框不与目录点击联动回填，避免信息重复与过多解释文案。
  - 异步请求须带请求序号（或 `AbortController`）防快速点击导致的乱序覆盖。
- **表格垂直居中与复选框对齐**：
  - 数据表格统一加 `.np-table--middle`，并对 `.np-col-check` 使用对称上下内边距 + `vertical-align: middle; line-height: 0;` 与 `input { display: block; margin: 0; }`，确保表头全选框、行复选框与文件名、图标、徽标严格垂直居中对齐。
  - 类型、体积、时间、状态、操作等短列统一加 `white-space: nowrap` 防止难看折行。

---

## 4. 测试与自动部署纪律

- **构建与单测隔离**：在开发容器内执行测试时，将源码打包到容器临时目录并在该目录内运行 `dotnet test`（`-w "$stage"`），避免受 NetPress 宿主目录 `global.json` 干扰；前端 JS 模块改动后至少通过 Node.js 语法检查与核心交互冒烟。
- **自动部署验证**：每次完成插件代码或 UI 修改并通过测试后，**自动执行对应部署脚本**（如 `scripts/deploy-cloud-media.sh`）打包安装到测试站，并确认 `/health`、静态资源（含拆分的子模块）字节级一致及后台 API 挂载正常，无需等待用户再次提醒。
