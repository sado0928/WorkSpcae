using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace Game.Runtime.Hotfix
{
    // UI 管理器
    // 职责：管理 UI 的加载、层级、缓存、互斥逻辑及队列加载
    public class UIMgr:IUpdate
    {
        #region 字段与属性

        private App m_App;

        private Transform m_UIRoot;

        // Prefab 由 ResMgr 持有。这里记录请求身份和加载时的资源地址，防止旧回调打开新界面。
        private sealed class OpenRequest
        {
            public string Key;
            public Type ScriptType;
            public UILayer Layer;
            public string Path;
            public ResTypeByScene Scope;
            public Action<UIBase> Complete;
        }

        private readonly Dictionary<string, OpenRequest> m_LoadingUI = new();
        private readonly HashSet<string> m_ClosingUI = new();
        private bool m_ClosingAll;
        private bool m_Destroyed;

        // 活动 UI 缓存: Key -> UIBase (当前正在打开的实例)
        private Dictionary<string, UIBase> m_OpenUIDic = new Dictionary<string, UIBase>();

        // --- UI 栈管理 (存储当前 Active 的 UI，按打开和置顶顺序记录，显示顺序由层级决定) ---
        private List<UIBase> m_OpenUIList = new List<UIBase>();

        // 层级根节点管理: Layer -> Transform
        private Dictionary<UILayer, Transform> m_LayerRoots = new Dictionary<UILayer, Transform>();
        private Dictionary<UILayer, List<UIBase>> m_LayerUIData = new Dictionary<UILayer, List<UIBase>>();

        // 关闭时记住实际加载域，定时清理不依赖当前场景。
        private readonly Dictionary<string, (float Time, ResTypeByScene Scope)> m_LastCloseTime = new();

        // 层级基准 Order
        private Dictionary<UILayer, int> m_LayerBaseOrder = new Dictionary<UILayer, int>()
        {
            { UILayer.Main, 0 },
            { UILayer.Normal, 1000 },
            { UILayer.PopUp, 2000 },
            { UILayer.Top, 3000 },
            { UILayer.System, 4000 }
        };

        // 层级基准 Distance
        private Dictionary<UILayer, int> m_LayerBaseDistance = new Dictionary<UILayer, int>()
        {
            { UILayer.Main, 200 },
            { UILayer.Normal, 160 },
            { UILayer.PopUp, 120 },
            { UILayer.Top, 80 },
            { UILayer.System, 40 }
        };

        // 每层的排序和相机距离步长
        public int m_OrderDefalut { get; private set; } = 0;
        public int m_OrderStep { get; private set; } = 100;
        public float m_DistanceDefault { get; private set; } = 200f;
        public float m_DistanceStep { get; private set; } = 5f;

        public float m_DistanceMin { get; private set; } = 0f;
        // 动态引用的组件
        public Canvas m_RootCanvas { get; private set; }
        public CanvasScaler m_RootCanvasScaler { get; private set; }
        public Camera m_UICamera { get; private set; }

        // --- 队列加载相关 ---
        private readonly Queue<OpenRequest> m_OpenUIQueue = new();
        private bool m_IsOpenUIQueueRunning = false;

        // --- 仅用于 TryOpenUIAsync 的互斥标志 ---
        private bool m_IsLoading;

        // 闲置模板回收计时
        private float m_AutoReleaseResTime = 0;

        private float m_AutoReleaseResTimeLeft = 60f;//自动卸载 计时器

        #endregion

        #region 生命周期

        public UIMgr()
        {
            m_App = Global.gApp;

            // 1. 获取 RootCanvas 和 UICamera
            m_RootCanvas = m_App.gCanvas;
            if (m_RootCanvas == null)
            {
                Debug.LogError("[UIMgr] KeepNode must have a Canvas component for reference!");
            }

            CanvasScaler canvasScaler = m_RootCanvas.GetComponent<CanvasScaler>();
            if (canvasScaler == null)
            {
                Debug.LogError("[UIMgr] KeepNode must have a CanvasScaler component for reference!");
            }

            m_RootCanvasScaler = canvasScaler.GetComponent<CanvasScaler>();

            m_UICamera = m_App.gUICamera;
            if (m_UICamera == null)
            {
                // 如果 KeepNode 没有相机，尝试找 MainCamera
                m_UICamera = Camera.main;
            }

            //设置 RenderMode 和 Camera
            if (m_RootCanvas.renderMode != RenderMode.WorldSpace)
            {
                m_RootCanvas.renderMode = RenderMode.ScreenSpaceCamera;
                m_RootCanvas.worldCamera = m_UICamera;
            }

            m_RootCanvas.sortingOrder = m_OrderDefalut;
            m_RootCanvas.planeDistance = m_DistanceDefault;

            // 2. 创建 UIRoot
            GameObject rootGO = new GameObject("UIRoot");
            m_UIRoot = rootGO.transform;
            m_UIRoot.SetParent(m_App.m_KeepNode, false);

            // 3. 初始化各层级根节点
            m_LayerRoots.Clear();
            foreach (UILayer layer in Enum.GetValues(typeof(UILayer)))
            {
                GameObject layerGO = new GameObject(layer.ToString());
                RectTransform rect = layerGO.AddComponent<RectTransform>();

                layerGO.transform.SetParent(m_UIRoot, false);

                // 设置全屏撑开
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;

                // 确保 Layer 节点不阻挡射线 (仅作为容器)
                // 如果需要 CanvasGroup 可以在这里加，目前保持纯净

                m_LayerRoots.Add(layer, layerGO.transform);
                m_LayerUIData.Add(layer, new List<UIBase>());
            }
        }

        // 先拒绝新请求，再结束排队和加载中的请求，最后关闭现有界面。
        public void OnDestroy()
        {
            m_Destroyed = true;
            CloseAll();
            m_LastCloseTime.Clear();
        }

        // 用不受暂停影响的时间周期性检查已关闭界面的模板。
        public void OnIUpdate(float dt)
        {
            // 与关闭时间使用同一时钟，进入战斗后全局闲置界面也能按期释放。
            m_AutoReleaseResTime += Time.unscaledDeltaTime;
            if (m_AutoReleaseResTime >= m_AutoReleaseResTimeLeft)
            {
                ReleaseUnUseUI();
            }
        }

        #endregion

        #region 外部接口 - 状态查询

        // 查询指定层最上方的界面。省略 layer 时比较所有层的显示顺序，找不到返回 null。
        public UIBase GetTopUI(UILayer? layer = null)
        {
            if (layer.HasValue)
            {
                if (!m_LayerUIData.TryGetValue(layer.Value, out var list) || list.Count == 0) return null;
                return list[list.Count - 1];
            }

            // 每层只比较最上面的界面，打开时间不代表实际显示顺序。
            UIBase top = null;
            foreach (var list in m_LayerUIData.Values)
            {
                if (list.Count == 0) continue;
                var ui = list[list.Count - 1];
                if (top == null || ui.m_FinalOrder > top.m_FinalOrder) top = ui;
            }
            return top;
        }

        // 仅当 key 已登记为打开状态时返回 true，排队和加载中的请求不计入。
        public bool IsOpen(string key)
        {
            return m_OpenUIDic.ContainsKey(key);
        }

        // 按 key 查询类型为 T 的界面，加载中、未打开或类型不匹配时返回 null。
        public T GetUI<T>(string key) where T : UIBase
        {
            if (m_OpenUIDic.TryGetValue(key, out UIBase ui))
            {
                return ui as T;
            }
            return null;
        }

        // 按 Key 查询当前实例，未打开时返回 null。
        public UIBase GetUI(string key)
        {
            if (m_OpenUIDic.TryGetValue(key, out UIBase ui))
            {
                return ui;
            }
            return null;
        }

        // 返回已打开界面的列表副本，省略 layer 时包含所有层。
        public List<UIBase> GetOpenUIs(UILayer? layer = null)
        {
            List<UIBase> result = new List<UIBase>();
            for (int i = 0; i < m_OpenUIList.Count; i++)
            {
                var ui = m_OpenUIList[i];
                if (ui != null)
                {
                    if (layer == null || ui.Config.Layer == layer.Value)
                    {
                        result.Add(ui);
                    }
                }
            }
            return result;
        }

        #endregion

        #region 外部接口 - 打开界面

        // 并行打开不同 UI，按加载完成顺序显示。已打开的界面直接置顶。
        // 已命中 Prefab 缓存时可能同步完成，失败、取消或重复请求均返回 null。
        public UIHandle<T> OpenUIAsync<T>(string key) where T : UIBase
        {
            UIHandle<T> handle = new UIHandle<T>();
            OpenInternal(key, typeof(T), (ui) =>
            {
                handle.Complete(ui as T);
            });
            return handle;
        }

        // 无需接收结果时使用。Prefab 根节点必须已挂载 UIBase 子类。
        public void OpenUIAsync(string key)
        {
            OpenInternal(key, null, _ => { });
        }

        // 连续打开多个 UI 时按入队顺序加载，避免嵌套回调。
        // 上一项完成后立即处理下一项，无需等待界面关闭。
        public UIHandle<T> OpenUIQueueAsync<T>(string key) where T : UIBase
        {
            UIHandle<T> handle = new UIHandle<T>();

            if (GetOpenConfig(key) == null)
            {
                handle.Complete(null);
                return handle;
            }

            if (HasPendingRequest(key))
            {
                handle.Complete(null);
                return handle;
            }

            // 队列保存请求本身，关闭时可以明确通知仍在排队的调用方。
            m_OpenUIQueue.Enqueue(new OpenRequest
            {
                Key = key,
                ScriptType = typeof(T),
                Complete = ui => handle.Complete(ui as T)
            });
            CheckNextInOpenUIQueue();
            return handle;
        }

        // 同一时间只处理一个 TryOpenUIAsync 请求，其他两种打开方式独立执行。
        public UIHandle<T> TryOpenUIAsync<T>(string key) where T : UIBase
        {
            UIHandle<T> handle = new UIHandle<T>();
            // 按钮防连点由点击入口处理，缓存命中时这里可能同步完成。
            if (m_IsLoading)
            {
                // 拦截的请求同样有明确的结束结果。
                handle.Complete(null);
                return handle;
            }
            // 从发起请求到完成期间互斥。
            m_IsLoading = true;

            // 在通知业务前解锁，允许回调继续打开下一个界面。
            OpenInternal(key, typeof(T), ui =>
            {
                m_IsLoading = false;
                handle.Complete(ui as T);
            });
            return handle;
        }

        #endregion

        #region 外部接口 - 关闭与缓存回收

        // 同时处理排队、加载中和已显示的界面。关闭实例后保留可复用的模板。
        public void CloseUI(string key)
        {
            if (string.IsNullOrEmpty(key) || m_ClosingUI.Contains(key)) return;
            CancelQueued(key, null);
            if (m_LoadingUI.TryGetValue(key, out var pending))
            {
                CancelLoading(pending);
                return;
            }
            if (m_OpenUIDic.TryGetValue(key, out UIBase ui)) CloseInstance(key, ui);
        }

        // 关闭已打开的界面并取消未完成的请求。传入 keepLayer 时保留该层的界面和请求。
        public void CloseAll(UILayer? keepLayer = null)
        {
            if (m_ClosingAll) return;
            m_ClosingAll = true;
            try
            {
                CancelQueued(null, keepLayer);
                foreach (var request in new List<OpenRequest>(m_LoadingUI.Values))
                {
                    if (request.Layer == keepLayer) continue;
                    CancelLoading(request);
                }

                // 复制 Keys 列表防止修改集合报错
                foreach (var key in new List<string>(m_OpenUIDic.Keys))
                {
                    if (m_OpenUIDic.TryGetValue(key, out var ui) && ui != null && ui.Config.Layer != keepLayer)
                    {
                        CloseUI(key);
                    }
                }
            }
            finally
            {
                m_ClosingAll = false;
                CheckNextInOpenUIQueue();
            }
        }

        // 只卸载已关闭且允许回收的 UI 模板。force 跳过闲置时间检查。
        public void ReleaseUnUseUI(bool force = false)
        {
            m_AutoReleaseResTime = 0;
            float now = Time.realtimeSinceStartup;
            List<string> keysToRemove = new List<string>();

            // KeepCached 的 UI 没有关闭记录，随所属域统一清理。
            foreach (var pair in m_LastCloseTime)
            {
                if (!force && now - pair.Value.Time < m_AutoReleaseResTimeLeft) continue;
                var config = UIDefine.GetUIConfig(pair.Key);
                m_App.gResMgr.UnloadUIPrefab(config.Path, pair.Value.Scope, pair.Key);
                keysToRemove.Add(pair.Key);
            }
            foreach (var key in keysToRemove) m_LastCloseTime.Remove(key);
        }

        #endregion

        #region 外部接口 - 消息与刷新

        // 仅通知已打开的界面刷新，不会触发资源加载。
        public void SendUIMsg(string uiName) { GetUI(uiName)?.OnRefresh(); }

        public void SendUIMsg(string uiName, int args) { GetUI(uiName)?.OnRefresh(args); }

        public void SendUIMsg(string uiName, string args) { GetUI(uiName)?.OnRefresh(args); }

        public void SendUIMsg(string uiName, UIDataBase args) { GetUI(uiName)?.OnRefresh(args); }

        #endregion

        #region 内部接口 - 请求与加载

        // 等待中的队列只由当前请求推进，取消和异常同样要让出位置。
        private void CheckNextInOpenUIQueue()
        {
            if (m_IsOpenUIQueueRunning || m_ClosingAll || m_OpenUIQueue.Count == 0)
            {
                return;
            }

            m_IsOpenUIQueueRunning = true;
            var request = m_OpenUIQueue.Dequeue();
            OpenInternal(request.Key, request.ScriptType, ui =>
            {
                try
                {
                    request.Complete(ui);
                }
                finally
                {
                    m_IsOpenUIQueueRunning = false;
                    CheckNextInOpenUIQueue();
                }
            });
        }

        // 三种入口共享同一套检查，普通请求也不能抢先打开正在排队的界面。
        private bool HasPendingRequest(string key)
        {
            if (m_LoadingUI.ContainsKey(key)) return true;
            foreach (var request in m_OpenUIQueue)
            {
                if (request.Key == key) return true;
            }
            return false;
        }

        // 资源可以全局缓存，但切场景时只允许系统界面和目标流程的入口。
        private UIConfig GetOpenConfig(string key, bool isEntry = false)
        {
            if (string.IsNullOrEmpty(key) || m_ClosingAll || m_Destroyed || m_ClosingUI.Contains(key))
            {
                return null;
            }

            var config = UIDefine.GetUIConfig(key);
            if (config == null || string.IsNullOrWhiteSpace(config.Path)) return null;
            if (!m_LayerUIData.ContainsKey(config.Layer))
            {
                Debug.LogError($"[UIMgr] {key} 的 UI 层级无效：{config.Layer}");
                return null;
            }

            if (config.Layer != UILayer.System && !isEntry && m_App.gProcedureMgr.IsLoading)
            {
                return null;
            }
            if (config.ResTypeByScene != ResTypeByScene.Global &&
                (m_App.gResMgr.IsChangingScene || config.ResTypeByScene != m_App.gResMgr.CurrentTypeBySceneType))
            {
                return null;
            }
            return config;
        }

        // 仅由目标流程在场景就绪后打开入口界面。
        internal UIHandle<T> OpenEntryUIAsync<T>(string key) where T : UIBase
        {
            var handle = new UIHandle<T>();
            OpenInternal(key, typeof(T), ui => handle.Complete(ui as T), true);
            return handle;
        }

        // 三种打开方式共用此入口，已打开的界面只置顶，不重复初始化。
        private void OpenInternal(string key, Type scriptType, Action<UIBase> onComplete, bool isEntry = false)
        {
            // 同步检查和加载入口共用失败出口，确保异常不会锁住 TryOpen 或队列。
            OpenRequest request = null;
            try
            {
                // 1. 排队期间可能已切换流程，出队时再次检查。
                var config = GetOpenConfig(key, isEntry);
                if (config == null)
                {
                    onComplete(null);
                    return;
                }

                // 2. 同一 Key 只保留首次请求，重复请求正常结束。
                if (HasPendingRequest(key))
                {
                    onComplete(null);
                    return;
                }

                // 3. 已打开的实例不占用新位置，满层时也可以置顶。
                if (m_OpenUIDic.TryGetValue(key, out var openedUI))
                {
                    if (openedUI == null || openedUI.Config.Layer != config.Layer)
                    {
                        onComplete(null);
                        return;
                    }
                    if (scriptType != null && !scriptType.IsInstanceOfType(openedUI))
                    {
                        onComplete(null);
                        return;
                    }
                    BringToFront(openedUI);
                    onComplete(openedUI);
                    return;
                }

                // 4. 发起加载前预留位置，失败或取消时移除请求即归还位置。
                if (!HasLayerSpace(config.Layer))
                {
                    Debug.LogWarning($"[UIMgr] Layer {config.Layer} is full.");
                    onComplete(null);
                    return;
                }

                request = new OpenRequest
                {
                    Key = key,
                    Layer = config.Layer,
                    Path = config.Path,
                    Scope = config.ResTypeByScene,
                    Complete = onComplete
                };
                m_LoadingUI.Add(key, request);
                m_LastCloseTime.Remove(key);

                // 5. ResMgr 命中缓存时同步返回，未命中时异步加载。
                m_App.gResMgr.LoadPrefabAsync(request.Path, prefab => OnPrefabLoaded(request, config, scriptType, prefab),
                    request.Scope, key);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                if (request == null)
                {
                    onComplete(null);
                    return;
                }
                CancelLoading(request);
            }
        }

        // 只接收本次请求的结果，旧回调不得创建实例或完成新请求。
        private void OnPrefabLoaded(OpenRequest request, UIConfig config, Type scriptType, GameObject prefab)
        {
            string key = request.Key;
            if (!m_LoadingUI.TryGetValue(key, out var current) || request != current) return;
            // 加载期间层内界面可能变化，实例化前复核容量，不重复计算自己的位置。
            if (prefab == null || request.Layer != config.Layer || request.Scope != config.ResTypeByScene ||
                request.Path != config.Path || !HasLayerSpace(request.Layer, request))
            {
                CancelLoading(request);
                return;
            }

            GameObject instantiatedGO = null;
            UIBase script = null;
            try
            {
                // 确定父节点
                Transform parent = m_UIRoot;
                if (m_LayerRoots.TryGetValue(config.Layer, out Transform layerRoot))
                {
                    parent = layerRoot;
                }

                // 实例化
                instantiatedGO = m_App.gResMgr.Instantiate(prefab, parent);
                instantiatedGO.name = key;

                // 获取/挂载脚本
                script = instantiatedGO.GetComponent<UIBase>();
                if (script == null)
                {
                    if (scriptType != null)
                    {
                        script = instantiatedGO.AddComponent(scriptType) as UIBase;
                    }
                    else
                    {
                        throw new Exception($"Prefab {config.Path} has no UIBase and no Type provided!");
                    }
                }

                if (scriptType != null && !scriptType.IsInstanceOfType(script))
                {
                    throw new InvalidOperationException($"[UIMgr] {key} requires {scriptType.Name}");
                }

                // 初始化状态
                script.gameObject.SetActive(true);
                script.SetCanvasSetting();
                ApplySorting(script, request.Layer, m_LayerUIData[request.Layer].Count);

                // 初始化业务
                script.OnInit(key, config);

                // OnInit 内部也可能触发关闭或重新打开。
                if (!m_LoadingUI.TryGetValue(key, out current) || request != current)
                {
                    script.OnClose(Time.realtimeSinceStartup);
                    script.DisposeEffect();
                    m_App.gResMgr.Destroy(instantiatedGO);
                    return;
                }

                // OnInit 可能同步打开或关闭同层界面，按最终位置登记。
                var layer = m_LayerUIData[request.Layer];
                ApplySorting(script, request.Layer, layer.Count);
                m_OpenUIDic.Add(key, script);
                m_OpenUIList.Add(script);
                layer.Add(script);
            }
            catch (Exception e)
            {
                Debug.LogError($"[UIMgr] Critical exception during UI Open ({key}): {e}");
                // 初始化可能只执行了一部分，立即撤销定时器和特效。
                try
                {
                    if (script != null)
                    {
                        script.ClearTimers();
                        script.DisposeEffect();
                    }
                }
                finally
                {
                    if (instantiatedGO != null) m_App.gResMgr.Destroy(instantiatedGO);
                    CancelLoading(request);
                }
                return;
            }

            // 业务回调独立执行，避免回调抛错导致已打开的 UI 被销毁或二次完成。
            m_LoadingUI.Remove(key);
            request.Complete(script);
        }

        #endregion

        #region 内部接口 - 层级与排序

        // 计算层内剩余空间时计入加载中的请求，复核时排除自身。
        private bool HasLayerSpace(UILayer layer, OpenRequest current = null)
        {
            int count = m_LayerUIData[layer].Count;
            foreach (var pending in m_LoadingUI.Values)
            {
                if (pending != current && pending.Layer == layer) count++;
            }

            float minDistance = m_DistanceMin;
            if (m_LayerBaseDistance.TryGetValue(layer + 1, out int nextDistance))
            {
                minDistance = nextDistance;
            }
            float distance = m_LayerBaseDistance[layer] - (count + 1) * m_DistanceStep;
            return distance >= minDistance && distance > m_DistanceMin;
        }

        // 只调整当前层的显示顺序，其他层不受影响。
        private void BringToFront(UIBase ui)
        {
            var layer = ui.Config.Layer;
            var list = m_LayerUIData[layer];
            int index = list.IndexOf(ui);
            if (index == list.Count - 1) return;

            list.RemoveAt(index);
            list.Add(ui);
            m_OpenUIList.Remove(ui);
            m_OpenUIList.Add(ui);
            RefreshLayer(layer, index);
        }

        // 只重排发生变化的区间，关闭中间的界面后不留下空位。
        private void RefreshLayer(UILayer layer, int start)
        {
            var list = m_LayerUIData[layer];
            for (int i = start; i < list.Count; i++)
            {
                ApplySorting(list[i], layer, i);
            }
        }

        private void ApplySorting(UIBase ui, UILayer layer, int index)
        {
            int order = m_LayerBaseOrder[layer] + (index + 1) * m_OrderStep;
            float distance = m_LayerBaseDistance[layer] - (index + 1) * m_DistanceStep;
            ui.SetSorting(order, distance);
        }

        #endregion

        #region 内部接口 - 取消与销毁

        // 先通知业务关闭，再移除层级记录，最后销毁实例。
        private void CloseInstance(string key, UIBase ui)
        {
            if (!m_ClosingUI.Add(key)) return;
            try
            {
                var lastCloseTime = Time.realtimeSinceStartup;
                // 1. 生命周期
                try
                {
                    ui.OnClose(lastCloseTime);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
                ui.DisposeEffect();

                // 2. 维护 UI 数据
                m_OpenUIList.Remove(ui);
                m_OpenUIDic.Remove(key);
                var layer = m_LayerUIData[ui.Config.Layer];
                int index = layer.IndexOf(ui);
                if (index >= 0)
                {
                    layer.RemoveAt(index);
                    RefreshLayer(ui.Config.Layer, index);
                }

                // 3. 记录关闭时间，供超时清理使用
                // 只有当配置了非 KeepCached 时才记录，KeepCached 的永远不记录时间（免死金牌）
                if (!ui.Config.KeepCached)
                {
                    m_LastCloseTime[key] = (lastCloseTime, ui.Config.ResTypeByScene);
                }

                // 4. 销毁实例
                m_App.gResMgr.Destroy(ui.gameObject);
            }
            finally
            {
                m_ClosingUI.Remove(key);
            }
        }

        // 取消匹配的排队请求，未取消的请求保持原有顺序。
        private void CancelQueued(string key, UILayer? keepLayer)
        {
            if (m_OpenUIQueue.Count == 0) return;
            var cancelled = new List<OpenRequest>();
            int count = m_OpenUIQueue.Count;
            for (int i = 0; i < count; i++)
            {
                var request = m_OpenUIQueue.Dequeue();
                if ((key != null && key != request.Key) ||
                    (keepLayer.HasValue && UIDefine.GetUIConfig(request.Key)?.Layer == keepLayer))
                {
                    m_OpenUIQueue.Enqueue(request);
                    continue;
                }
                cancelled.Add(request);
            }
            // 回调可能再次操作队列，先完成筛选。
            foreach (var request in cancelled) request.Complete(null);
        }

        // 按请求开始时的路径和资源域清理，晚到的回调会被忽略。
        private void CancelLoading(OpenRequest request)
        {
            if (!m_LoadingUI.TryGetValue(request.Key, out var current) || request != current) return;
            m_LoadingUI.Remove(request.Key);
            try
            {
                m_App.gResMgr.UnloadUIPrefab(request.Path, request.Scope, request.Key);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                request.Complete(null);
            }
        }

        #endregion
    }
}
