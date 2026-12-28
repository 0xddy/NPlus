# 插件弹窗与前端交互规则（GEMINI.md）

> 适用范围：`plugins/` 下全部插件的后台前端模块。

## 原生 `<dialog>` 关闭与取消红线（强约束）

为避免关闭、取消或按 `Esc` 时主线程同步阻塞导致弹窗延迟消失，所有 `<dialog class="np-dialog">` 必须遵守以下规则：

1. **同步路径仅做视觉关窗**
   - 点击 `×`、点击「取消」、点击遮罩或按 `Esc` 时，同步回调**只允许**更新幂等标志、从活动弹窗集合注销，并调用 `if (dialog.open) dialog.close()`。
   - **禁止**在 `dialog.close()` 之前或同栈同步执行 `dialog.remove()`、`previous.focus()`、`AbortController.abort()`、媒体 `pause()`/`load()`、图片清理、`onDismiss()` 或 `Promise.resolve(...)`。
   - **禁止**在可关闭状态下对 `cancel` 事件调用 `e.preventDefault(); close();`；应放行浏览器原生 `Esc` 立即关窗，在 `close` 事件（`{ once: true }`）中调度关窗后的异步清理。

2. **清理、拆树、回焦与回调统一延后到绘制帧之后**
   - 统一使用 `afterDialogPaint(fn)` 调度收尾工作（`rAF(() => setTimeout(fn, 0))`，当 `document.visibilityState === "hidden"` 或无 `requestAnimationFrame` 时退化为 `setTimeout(fn, 0)`）。
   - 仅 `requestAnimationFrame` 本身仍处于绘制前阶段，必须再串联 `setTimeout(fn, 0)` 才能确保 `dialog:not([open])` 已先上屏。
   - 以下动作全部放进 `afterDialogPaint`（且做好一次性幂等守卫）：
     - `activeAbort.abort()`（中止进行中的预览/上传/下载请求）
     - 图片清理使用 `img.removeAttribute("src")`（**严禁** `img.src = ""`，空串会触发当前页面 URL 的无效重请求）
     - 音视频清理：`pause()` → `removeAttribute("src")` → `load()`
     - `dialog.remove()`（避免大段 JSON 高亮 `<span>`、表格或媒体子树销毁卡住关闭帧）
     - 回焦：`if (previous?.isConnected && !document.querySelector("dialog[open]")) previous.focus({ preventScroll: true })`（防止强制同步回流与滚动跳动）
     - `onAfterClose()` / `onDismiss()` / `openConfirmDialog` 的 `resolve(val)`（防止调用方微任务抢在关闭帧绘制前阻塞主线程）

3. **挂载位置、遮罩安全与宿主委托去重**
   - `<dialog>` 一律挂载到 `document.body`（仅在缺失 `document.body` 时回退到 `mountRoot`），**禁止**直接挂入 `.np-admin-page` 等 CSS Grid 页面容器，避免移除节点引发整页布局失效与重排。
   - 点击遮罩关闭必须同时校验 `pointerdown` 与 `click` 的 `e.target === dialog`，防止弹窗内划选文本拖到遮罩外松开时误关弹窗。
   - 自托管弹窗按钮**不要**额外挂载 `data-np-dialog-close`，以免冒泡触发 NetPress 宿主全局委托导致重复关闭。
   - 当 `close(dismissed)` 带布尔参数时，禁止直接把 `close` 传给事件绑定（如 `btn("取消", "", close)`），必须包一层箭头函数 `() => close(false)`，避免把 `PointerEvent` 误当作布尔参数。

4. **长操作可取消、关闭与后台刷新解耦**
   - 写操作 API 成功后应**立即关窗**，列表/详情/表结构刷新改为非阻塞后台触发（如 `void loadRows()`、`Promise.resolve(onDone()).catch(() => {})`），禁止在弹窗关闭前 `await` 全页刷新请求。
   - 长耗时操作（如大文件上传、远程拉取 MMDB 等）应绑定独立 `AbortController`，保持「取消 / `×` / `Esc`」可用，并在 `afterDialogPaint` 中中止请求；`finally` 与 `catch` 中须检查 `closed` 与 `signal.aborted`，避免关闭后继续回写 DOM。
   - 每个插件维护活动弹窗注册表（如 `activeDialogs`），在 `mount()` 返回的卸载清理函数里统一调用 `closeAllDialogs()`。
