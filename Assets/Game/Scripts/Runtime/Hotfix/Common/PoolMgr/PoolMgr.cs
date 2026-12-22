using System;
using System.Collections.Generic;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    /// <summary>
    /// 对象池管理器
    /// 职责：管理基于 PoolBase 的资源复用与生命周期托管。
    /// 特色：
    /// 1. 异步句柄模式：提供 Spawn<T> 返回 PoolHandle<T>，对齐 UIMgr 使用习惯。
    /// 2. 自动组件挂载：如果 Prefab 上缺失对应的 PoolBase 子类脚本，会自动动态挂载。
    /// 3. 自动生命周期：联动 ResMgr 进行资源加载，自动维护场景域。
    /// </summary>
    public class PoolMgr
    {
        // 同一路径按域和请求的组件类型复用，避免拿到不兼容的实例。
        private readonly Dictionary<(ResTypeByScene Scope, string Path, Type ComponentType), Stack<GameObject>> m_PoolIdleQueues = new();
        private readonly Dictionary<(ResTypeByScene Scope, string Path, Type ComponentType), List<GameObject>> m_PoolActiveLists = new();

        // 场景根节点容器
        private Dictionary<ResTypeByScene, Transform> m_SceneRoots = new Dictionary<ResTypeByScene, Transform>();

        private bool m_Destroyed;

        public PoolMgr()
        {
            // 初始化全局根节点
            GetOrCreateSceneRoot(ResTypeByScene.Global);
            
            // 核心联动：监听场景切换事件，执行场景域清理
            Global.gApp.gDispatcherMgr.AddEventListener<ResTypeByScene, ResTypeByScene>(EventDefine.LoadingScene, OnLoadingScene);
        }

        #region 外部 API (Simplified API)

        /// <summary>
        /// 异步获取池对象 (返回句柄模式)
        /// </summary>
        /// <typeparam name="T">具体的 PoolBase 子类类型</typeparam>
        /// <param name="key">资源路径</param>
        /// <returns>池对象句柄</returns>
        public PoolHandle<T> Spawn<T>(string key) where T : PoolBase
        {
            PoolHandle<T> handle = new PoolHandle<T>();
            InternalSpawn(key, typeof(T), (go) =>
            {
                T comp = go != null ? go.GetComponent<T>() : null;
                handle.Complete(comp);
            });
            return handle;
        }

        /// <summary>
        /// 内部获取池对象逻辑
        /// </summary>
        private void InternalSpawn(string key, Type componentType, Action<GameObject> callback)
        {
            if (string.IsNullOrEmpty(key) || m_Destroyed || componentType.IsAbstract)
            {
                callback(null);
                return;
            }

            var res = Global.gApp.gResMgr;
            var scope = res.CurrentTypeBySceneType;
            if (res.IsChangingScene && scope != ResTypeByScene.Global)
            {
                callback(null);
                return;
            }

            // 1. 优先从闲置池获取
            if (m_PoolIdleQueues.TryGetValue((scope, key, componentType), out var idleQueue))
            {
                while (idleQueue.Count > 0)
                {
                    var go = idleQueue.Pop();
                    if (go == null) continue;
                    ActivateInstance(key, componentType, go, callback);
                    return;
                }
            }

            // 2. 并发请求共享 ResMgr 的一次加载，每个请求单独实例化或返回失败。
            var root = GetOrCreateSceneRoot(scope);
            res.LoadPrefabAsync(key, prefab =>
            {
                if (m_Destroyed || prefab == null || scope != res.CurrentTypeBySceneType ||
                    !m_SceneRoots.TryGetValue(scope, out var current) || current != root)
                {
                    callback(null);
                    return;
                }
                CreateInstance(key, componentType, prefab, callback);
            });
        }

        /// <summary>
        /// 回收对象至池
        /// </summary>
        public void Despawn(GameObject go)
        {
            if (go == null) return;

            PoolItem poolItem = go.GetComponent<PoolItem>();
            if (poolItem != null)
            {
                var poolBase = go.GetComponent<PoolBase>();
                if (poolBase == null) return;
                var scope = poolBase.ResTypeByScene;
                var key = (scope, poolItem.AssetPath, poolItem.ComponentType);
                if (m_PoolActiveLists.TryGetValue(key, out var activeList))
                {
                    if (activeList.Contains(go))
                    {
                        activeList.Remove(go);
                        
                        if (!m_PoolIdleQueues.ContainsKey(key)) m_PoolIdleQueues[key] = new Stack<GameObject>();
                        m_PoolIdleQueues[key].Push(go);

                        // 根据 PoolBase 场景域归还至对应的根节点
                        go.transform.SetParent(GetOrCreateSceneRoot(scope), false);
                        
                        poolBase.InternalOnDespawn();
                    }
                }
            }
            else
            {
                Global.gApp.gResMgr.Destroy(go);
            }
        }

        #endregion

        #region 内部实例化与激活

        private void CreateInstance(string key, Type componentType, GameObject prefab, Action<GameObject> callback)
        {
            ResTypeByScene currentScope = Global.gApp.gResMgr.CurrentTypeBySceneType;
            Transform parent = GetOrCreateSceneRoot(currentScope);
            
            // 一个实例只有一个池生命周期，预挂脚本不兼容时禁止再挂第二个。
            var existing = prefab.GetComponent<PoolBase>();
            if (existing != null && !componentType.IsInstanceOfType(existing))
            {
                Debug.LogError($"[PoolMgr] {key} 已挂载 {existing.GetType().Name}，无法作为 {componentType.Name} 使用。");
                callback(null);
                return;
            }

            // 联动 ResMgr 实例化
            GameObject go = Global.gApp.gResMgr.Instantiate(prefab, parent);
            
            // 补齐身份标识（用于 Despawn 回溯）
            var poolItem = go.GetComponent<PoolItem>();
            if (poolItem == null) poolItem = go.AddComponent<PoolItem>();
            poolItem.AssetPath = key;
            poolItem.ComponentType = componentType;

            // 核心修复：根据泛型类型动态挂载组件，而不是添加抽象类
            var poolBase = go.GetComponent(componentType) as PoolBase;
            if (poolBase == null)
            {
                poolBase = go.AddComponent(componentType) as PoolBase;
            }

            if (poolBase != null)
            {
                poolBase.InternalOnInit(key, currentScope);
            }
            else
            {
                Global.gApp.gResMgr.Destroy(go);
                callback(null);
                Debug.LogError($"[PoolMgr] Failed to attach component of type {componentType.Name} to {go.name}. Make sure it inherits from PoolBase.");
                return;
            }

            ActivateInstance(key, componentType, go, callback);
        }

        private void ActivateInstance(string path, Type componentType, GameObject go, Action<GameObject> callback)
        {
            var poolBase = go.GetComponent<PoolBase>();
            var key = (poolBase.ResTypeByScene, path, componentType);
            if (!m_PoolActiveLists.ContainsKey(key)) m_PoolActiveLists[key] = new List<GameObject>();
            m_PoolActiveLists[key].Add(go);
            
            poolBase.InternalOnSpawn();

            callback?.Invoke(go);
        }

        #endregion

        #region 场景管理与清理

        private void OnLoadingScene(ResTypeByScene lastScene, ResTypeByScene nextScene)
        {
            if (lastScene == nextScene || lastScene == ResTypeByScene.Global) return;
            ClearScenePool(lastScene);
        }

        public void ClearScenePool(ResTypeByScene scope)
        {
            // 已挂到常驻节点的活跃对象也要先通知业务回收，停止特效和定时器。
            foreach (var key in new List<(ResTypeByScene Scope, string Path, Type ComponentType)>(m_PoolActiveLists.Keys))
            {
                if (key.Scope != scope) continue;
                var active = m_PoolActiveLists[key];
                m_PoolActiveLists.Remove(key);
                foreach (var go in active)
                {
                    if (go == null) continue;
                    go.GetComponent<PoolBase>().InternalOnDespawn();
                    Global.gApp.gResMgr.Destroy(go);
                }
            }

            // 清理闲置池
            foreach (var key in new List<(ResTypeByScene Scope, string Path, Type ComponentType)>(m_PoolIdleQueues.Keys))
            {
                if (key.Scope != scope) continue;
                foreach (var go in m_PoolIdleQueues[key]) Global.gApp.gResMgr.Destroy(go);
                m_PoolIdleQueues.Remove(key);
            }

            // 销毁物理根节点
            if (m_SceneRoots.TryGetValue(scope, out var root))
            {
                if (root != null) Global.gApp.gResMgr.Destroy(root.gameObject);
                m_SceneRoots.Remove(scope);
            }
        }

        #endregion

        private Transform GetOrCreateSceneRoot(ResTypeByScene scope)
        {
            if (!m_SceneRoots.TryGetValue(scope, out var root) || root == null)
            {
                GameObject rootGO = new GameObject($"PoolRoot_{scope}");
                root = rootGO.transform;
                m_SceneRoots[scope] = root;
                if (scope == ResTypeByScene.Global) UnityEngine.Object.DontDestroyOnLoad(rootGO);
            }
            return root;
        }

        public void OnDestroy()
        {
            Global.gApp.gDispatcherMgr.RemoveEventListener<ResTypeByScene, ResTypeByScene>(EventDefine.LoadingScene, OnLoadingScene);
            
            m_Destroyed = true;
            foreach (var scope in new List<ResTypeByScene>(m_SceneRoots.Keys)) ClearScenePool(scope);
        }
    }
}
