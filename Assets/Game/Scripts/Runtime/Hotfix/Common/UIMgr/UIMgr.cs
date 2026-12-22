using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace Game.Runtime.Hotfix
{
    /// <summary>
    /// UI 管理器
    /// 职责：管理 UI 的加载、层级、缓存、互斥逻辑及队列加载
    /// </summary>
    public class UIMgr:IUpdate
    {
        private App m_App;

        private Transform m_UIRoot;
        
        // Prefab 由 ResMgr 持有。这里只记录请求身份，防止旧回调打开新界面。
        private sealed class OpenRequest
        {
            public string Key;
            public Type ScriptType;
            public UILayer Layer;
            public Action<UIBase> Complete;
        }

        private readonly Dictionary<string, OpenRequest> m_LoadingUI = new();
        private readonly HashSet<string> m_ClosingUI = new();
        private bool m_ClosingAll;
        private bool m_Destroyed;

        // 活动 UI 缓存: Key -> UIBase (当前正在打开的实例)
        private Dictionary<string, UIBase> m_OpenUIDic = new Dictionary<string, UIBase>();
        
        // --- UI 栈管理 (存储当前 Active 的 UI，按打开顺序排序，最末尾为最顶层) ---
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

        // sorting设置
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

        // --- 拦截重复请求的标志位 ---
        private bool m_IsLoading;
        
        // --- 卸载资源
        private float m_AutoReleaseResTime = 0;

        private float m_AutoReleaseResTimeLeft = 60f;//自动卸载 计时器
        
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
        
        #region API - 状态查询与获取

        /// <summary>
        /// 获取排序最高的 UI，同层按置顶顺序查找
        /// </summary>
        /// <param name="layer">可选：指定层级。如果不传，则返回整个栈的最顶层。</param>
        /// <returns>UIBase 对象，如果找不到则返回 null</returns>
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

        /// <summary>
        /// 判断指定 UI 是否处于打开 (Active) 状态
        /// </summary>
        /// <param name="key">UI Key</param>
        /// <returns>true 表示已打开且可见</returns>
        public bool IsOpen(string key)
        {
            return m_OpenUIDic.ContainsKey(key);
        }

        /// <summary>
        /// 获取当前打开的 UI 实例
        /// </summary>
        /// <typeparam name="T">UI 类型</typeparam>
        /// <param name="key">UI Key</param>
        /// <returns>UI 实例，如果未打开则返回 null</returns>
        public T GetUI<T>(string key) where T : UIBase
        {
            if (m_OpenUIDic.TryGetValue(key, out UIBase ui))
            {
                return ui as T;
            }
            return null;
        }

        public UIBase GetUI(string key) 
        {
            if (m_OpenUIDic.TryGetValue(key, out UIBase ui))
            {
                return ui;
            }
            return null;
        }
        
        /// <summary>
        /// 获取当前所有打开的 UI
        /// </summary>
        /// <param name="layer">可选：筛选指定层级。如果不传 (null)，则返回所有层级的 UI。</param>
        /// <returns>UI 列表</returns>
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

        #region API - 基础打开

        /// <summary>
        /// 并行打开不同 UI，按加载完成顺序显示。已打开的界面直接置顶。
        /// </summary>
        public UIHandle<T> OpenUIAsync<T>(string key) where T : UIBase
        {
            UIHandle<T> handle = new UIHandle<T>();
            OpenInternal(key, typeof(T), (ui) => 
            {
                handle.Complete(ui as T);
            });
            return handle;
        }

        /// <summary>
        /// 异步打开 UI (无泛型)
        /// </summary>
        public void OpenUIAsync(string key)
        {
            OpenInternal(key, null, _ => { });
        }

        #endregion
        
        /// <summary>
        /// 应用场景：逻辑层连续打开多个UI，避免回调套用
        /// </summary>
        public UIHandle<T> OpenUIQueueAsync<T>(string key) where T : UIBase
        {
            UIHandle<T> handle = new UIHandle<T>();

            if (m_ClosingAll || m_Destroyed || string.IsNullOrEmpty(key))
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

        private void CheckNextInOpenUIQueue()
        {
            if (m_IsOpenUIQueueRunning || m_ClosingAll || m_OpenUIQueue.Count == 0) return;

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

        /// <summary>
        /// 同一时间只处理一个 TryOpenUIAsync 请求，其他两种打开方式独立执行。
        /// </summary>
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
            // 添加标志位
            m_IsLoading = true;

            // 劫持回调释放标志位
            OpenInternal(key,typeof(T),(ui) =>
            {
                m_IsLoading = false;
                handle.Complete(ui as T);
            });
            return handle;
        }

        #region 内部核心逻辑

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

        private void OpenInternal(string key, Type scriptType, Action<UIBase> onComplete)
        {
            // 1. 获取配置
            UIConfig config = string.IsNullOrEmpty(key) ? null : UIDefine.GetUIConfig(key);
            if (config == null || m_ClosingAll || m_Destroyed || m_ClosingUI.Contains(key))
            {
                onComplete?.Invoke(null);
                return;
            }
            
            if (config.ResTypeByScene != ResTypeByScene.Global &&
                (m_App.gResMgr.IsChangingScene || config.ResTypeByScene != m_App.gResMgr.CurrentTypeBySceneType))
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

            var request = new OpenRequest { Key = key, Layer = config.Layer, Complete = onComplete };
            m_LoadingUI.Add(key, request);
            m_LastCloseTime.Remove(key);

            // 5. ResMgr 命中缓存时同步返回，未命中时异步加载。
            m_App.gResMgr.LoadPrefabAsync(config.Path, prefab =>
            {
                if (!m_LoadingUI.TryGetValue(key, out var current) || request != current) return;
                if (prefab == null)
                {
                    m_LoadingUI.Remove(key);
                    onComplete(null);
                    return;
                }

                // 加载期间层内界面可能变化，实例化前复核容量，不重复计算自己的位置。
                if (request.Layer != config.Layer || !HasLayerSpace(request.Layer, request))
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
                    if (script != null)
                    {
                        script.ClearTimers();
                        script.DisposeEffect();
                    }
                    if (instantiatedGO != null) m_App.gResMgr.Destroy(instantiatedGO);
                    if (!m_LoadingUI.TryGetValue(key, out current) || request != current) return;
                    m_App.gResMgr.UnloadUIPrefab(config.Path, config.ResTypeByScene, key);
                    script = null;
                }

                // 业务回调独立执行，避免回调抛错导致已打开的 UI 被销毁或二次完成。
                m_LoadingUI.Remove(key);
                onComplete(script);
            }, config.ResTypeByScene, key);
        }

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

        #region 关闭与销毁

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
        
        /// <summary>
        /// 关闭所有 UI
        /// </summary>
        /// <param name="keepLayer">可选：指定一个需要保留的层级 (例如 Main 层)。如果传null，则关闭所有。</param>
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

        private void CancelLoading(OpenRequest request)
        {
            if (!m_LoadingUI.TryGetValue(request.Key, out var current) || request != current) return;
            m_LoadingUI.Remove(request.Key);
            var config = UIDefine.GetUIConfig(request.Key);
            m_App.gResMgr.UnloadUIPrefab(config.Path, config.ResTypeByScene, request.Key);
            request.Complete(null);
        }

        public void OnDestroy()
        {
            m_Destroyed = true;
            CloseAll();
            m_LastCloseTime.Clear();
        }

        #endregion
        
        #region 卸载资源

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

        #region UI事件传递
        public void SendUIMsg(string uiName) { GetUI(uiName)?.OnRefresh(); }
        public void SendUIMsg(string uiName, int args) { GetUI(uiName)?.OnRefresh(args); }
        public void SendUIMsg(string uiName, string args) { GetUI(uiName)?.OnRefresh(args); }
        public void SendUIMsg(string uiName, UIDataBase args) { GetUI(uiName)?.OnRefresh(args); }

        #endregion
        public void OnIUpdate(float dt)
        {
            // 与关闭时间使用同一时钟，进入战斗后全局闲置界面也能按期释放。
            m_AutoReleaseResTime += Time.unscaledDeltaTime;
            if (m_AutoReleaseResTime >= m_AutoReleaseResTimeLeft)
            {
                ReleaseUnUseUI();
            }
        }
    }
}
