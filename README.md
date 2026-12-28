# NPlus — NetPress 第三方扩展插件仓库

`NPlus` 用于统一管理面向 **NetPress** 的通用第三方非核心插件。仓库内所有插件均保持**主题无关**、**零宿主基座改动**，可直接打包为标准 `.nupkg` 安装到任意 NetPress 站点，并通过脚本直接上架/更新到 [NetPress 应用市场](https://github.com/0xddy/NetPress-Marketplace)。

## 目录结构

```text
NPlus/
├── README.md                        # 仓库总览与使用说明
├── Directory.Build.props            # 多插件共享构建属性（net10.0、忽略 AppleDouble）
├── NPlus.slnx                       # 解决方案文件
├── plugins/
│   ├── marketplace.json             # NPlus 扩展市场台账（元数据、版本与分类）
│   ├── LoginGuard/                  # 登录异常监测与账号共享研判插件（netpress.login-guard）
│   ├── CloudMedia/                  # S3 兼容云存储媒体接管插件（netpress.cloud-media）
│   └── Dbo/                         # NP-DBO 数据库优化与底层管理工具（netpress.dbo）
├── tests/                           # 各插件单元测试与集成测试
└── scripts/
    ├── marketplace.py               # 市场管理工具（status / bump / pack / audit / export-catalog / publish）
    ├── publish-marketplace.sh       # 一键上架/更新到应用市场的入口脚本
    ├── deploy-login-guard.sh        # 本地测试站部署脚本
    ├── deploy-cloud-media.sh        # 本地测试站部署脚本
    └── deploy-dbo.sh                # 本地测试站部署脚本
```

## 插件清单

| 插件 ID | 目录 | 当前版本 | 定位 | 状态 |
| :--- | :--- | :--- | :--- | :--- |
| `netpress.login-guard` | `plugins/LoginGuard` | `1.1.8` | 账号登录异常监测、疑似共享账号风险评分与管理员人工研判工作台 | 已实现并通过测试 |
| `netpress.cloud-media` | `plugins/CloudMedia` | `1.0.0` | S3 兼容云存储媒体接管、多云预设、存量双向同步与本地释放、URL 双向重写及桶零拷贝导入 | 已实现并通过测试 |
| `netpress.dbo` | `plugins/Dbo` | `1.0.0` | NP-DBO 数据库优化与底层管理工具：NetPress 智能清理、三库引擎维护、表结构与数据 CRUD、全库搜索、SQL 控制台与流式导入导出 | 已实现并通过测试 |

## 通用工程规范

- **插件 ID 约定**：统一采用 `netpress.<plugin-slug>` 两段式反向域名风格（全小写、连字符分隔），例如 `netpress.login-guard`。
- **数据与缓存隔离**：所有插件继承 `NetPress.Data.PluginDbContext`，且高频日志/追踪类表必须显式标记 `ExcludeFromPublicOutputRevision()` 以避免触发整站公开页面缓存失效。
- **动态卸载安全（ALC）**：优先选用纯托管 .NET 依赖（无原生 C/C++ 绑定），Minimal API 统一使用原生 `RequestDelegate` 签名与 `System.Text.Json` 源生成上下文，单例资源实现 `IDisposable`。
- **多库兼容**：插件迁移统一基于 `NetPress.Data.PluginColumnTypes` 编写，保持 SQLite / PostgreSQL / MySQL 三库共用一套迁移。
- **非阻塞主流程**：所有挂在登录或请求热路径的分析/监控钩子严禁执行数据库、远端缓存或磁盘 I/O，统一通过有界内存通道投递给后台 `IHostedService` 异步攒批消费，队列满载时自动降级丢弃而不阻塞主请求。
- **原生 UI 一致性**：后台独立页面与原生注入区域 100% 复用 NetPress 原生 NPUI 组件类名与 `--npa-*` 设计变量，不自造视觉风格；所有设置项明文显式回显真实配置值。

## 上架与更新到应用市场

插件发布目标为公开市场仓库 `0xddy/NetPress-Marketplace`，扩展目录独立写入 `catalog/extra/nplus.json`（与官方 `catalog/marketplace.json` 隔离，互不覆盖），已发布的 `(kind, id, version)` 严格遵循不可变约束。

### 凭证与环境

- **GitHub 凭证**：自动读取 `MARKETPLACE_RELEASE_TOKEN` / `GH_TOKEN` / `GITHUB_TOKEN`，或自动调用已登录的 `gh auth token`。
- **构建环境**：本机有 `dotnet` 且存在 `NETPRESS_RUNTIME_DIR` 时直接本机构建；否则自动将源码打包至 Docker 容器（默认 `NETPRESS_CONTAINER=netpress-tt5-dev-1`、`NETPRESS_RUNTIME_DIR=/lab/sites/tt5/runtime`）执行测试、打包与依赖漏洞检查。

### 常用命令

```bash
# 1. 查看三处版本号一致性与线上应用市场状态
python3 scripts/marketplace.py status --online

# 2. 同步递增版本（同步更新 plugins/marketplace.json、plugin.json、.csproj）
python3 scripts/marketplace.py bump dbo --mode patch
# 或指定版本：python3 scripts/marketplace.py bump login-guard --to 1.2.0

# 3. 本地演练上架（测试 + 打包 + 漏洞检查 + 静态审计，不写 GitHub）
./scripts/publish-marketplace.sh all --dry-run

# 4. 正式上架/更新到应用市场并等待 GitHub Pages 静态索引上线
./scripts/publish-marketplace.sh all --wait-pages
# 仅上架单个插件：./scripts/publish-marketplace.sh dbo --wait-pages
```
