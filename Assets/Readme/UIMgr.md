# UIMgr - 工程化 UI 管理框架

## 1. 概念 (Concept)
`UIMgr` 是一个基于“分层思想”和“自动化渲染控制”的 UI 框架。它解决了 UI 渲染顺序错乱（Z 轴冲突）、资源回收策略以及多层 UI 间的互斥逻辑。

## 2. 逻辑 (Logic)
*   **分层架构 (UILayer)**：
    *   定义了 `Main`, `Normal`, `PopUp`, `Top`, `System` 五大基础层级。
    *   `GetTopUI()` 比较各层顶部界面的显示顺序。指定层级时只查询该层。
    *   每一层都有独立的容器 (Root)，确保 UI 始终处于正确的显示深度。
*   **自动化渲染控制**：
    *   **SortingOrder 自动化**：框架会根据层级基础值 + 栈深自动分配 `SortingOrder`，无需在 Prefab 上手动设置。
    *   **PlaneDistance 自动化**：针对 `ScreenSpaceCamera` 模式，自动计算 `PlaneDistance`，防止不同 UI 间的模型穿插。
*   **实例和资源**：
    *   首次打开和关闭后重开会创建实例并执行 `OnInit`。重复打开已显示的界面会将原实例移到同层顶部，保留滚动位置等业务状态。需要更新数据时可调用 `OnRefresh`。
    *   关闭时执行 `OnClose`，回收特效并销毁实例，`OnDestroy` 释放动态绑定。初始化异常时立即清理两类定时器和托管特效。
    *   请求加载时预留层内位置，取消或失败会归还位置。关闭或置顶后按当前顺序重新计算受影响界面的排序和距离。
    *   `ResMgr` 持有 Prefab。默认每 60 秒扫描一次，关闭满 60 秒的界面可在下次扫描时卸载。重新打开会清除关闭记录。
    *   `KeepCached` 只保留模板到域清理。低内存触发的强制清理会跳过这类界面和正在使用的界面。
*   **拦截与托管加载**：
    *   `OpenUIAsync` 允许不同界面并行加载，按完成顺序显示。
    *   同一个 `UIHandle` 可多次调用 `SetCallback`。完成前注册的回调按顺序各执行一次，完成后注册的立即执行。一个回调抛错不会中断后续回调。
    *   从切换流程开始到关键界面就绪，三个普通入口只放行 `System` 层。业务流程在场景就绪后用内部接口 `OpenEntryUIAsync` 打开入口界面。全局资源缓存不授予跨流程打开权限。
    *   `OpenUIQueueAsync` 按入队顺序执行，上一项完成后立即处理下一项，无需等待界面关闭。
    *   `TryOpenUIAsync` 忙碌期间只拦截其他 `TryOpenUIAsync` 请求。缓存命中时可能同步完成。
    *   失败、取消和被拦截的请求都以 `null` 回调，调用方先判空。三种入口共享去重规则，正在排队或加载的同一 Key 仅保留首次请求。
    *   `CloseUI` 和 `CloseAll` 同时取消对应的排队和加载中请求。`CloseAll(keepLayer)` 保留指定层。

## 3. 按钮防连点

在 `OnInit` 内为界面自己的按钮绑定一次。默认间隔为 0.25 秒，第三个参数可调整。每个绑定独立计时，游戏暂停时仍生效。

```csharp
BindClick(Head.button, () =>
{
    Global.gApp.gUIMgr.TryOpenUIAsync<HeadUI>(UIDefine.HeadUI);
});
```

## 4. 技术流 (Applied Technology)
*   **Partial Class 开发模式**：将 UI 分为 `UIGen` (组件绑定，自动生成) 和 `UILogic` (业务逻辑，手动编写)，实现表现与逻辑的物理分离。
*   **Canvas/CanvasScaler 同步**：框架在加载 UI 时会自动同步子 Canvas 的参数，确保所有 UI 的适配方案统一。
*   **UIHandle 模式**：采用类 Task 的异步句柄，让逻辑层写起来更顺滑。
