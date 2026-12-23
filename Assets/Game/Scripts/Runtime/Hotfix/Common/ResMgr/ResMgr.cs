using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.U2D;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;

namespace Game.Runtime.Hotfix
{
    // 资源管理器
    // 职责：统一负责基于 Addressables 的资源加载与卸载。
    // Prefab 按域缓存，其他资源由使用者配对释放。
    public class ResMgr : IUpdate
    {
        #region 字段与属性

        private Dictionary<ResType, string> m_ResTypeFormatDic;

        // UI 可提前卸载，不能借用对象池或其他域的引用。每个条目只加载一次。
        private sealed class PrefabEntry
        {
            public AsyncOperationHandle<GameObject> Handle;
        }

        private readonly Dictionary<(ResTypeByScene Scope, string Address, string UIKey), PrefabEntry> m_Prefabs = new();
        private readonly Queue<(int Frame, AsyncOperationHandle Handle)> m_PendingReleases = new();
        private readonly HashSet<ResBase> m_BindingOwners = new();
        private readonly List<Component> m_DestroyedTargets = new();
        // 当前资源加载所属的场景域
        public ResTypeByScene CurrentTypeBySceneType { get; private set; } = ResTypeByScene.Global;

        // 仅覆盖单次场景资源加载，整个业务切换由 ProcedureMgr 管理。
        internal bool IsChangingScene { get; private set; }
        private float m_NextBindingCheck;
        private bool m_Destroyed;

        #endregion

        #region 生命周期

        public ResMgr()
        {
            m_ResTypeFormatDic = new Dictionary<ResType, string>
            {
                { ResType.Prefab, "{0}.prefab" },
                { ResType.SpriteAtlas, "{0}.spriteatlas" },
                { ResType.Sprite, "{0}.png" },
                { ResType.Audio, "{0}.mp3" },
                { ResType.Font, "{0}.ttf" },
                { ResType.Asset, "{0}.asset" },
                { ResType.Bytes, "{0}.bytes" },
                { ResType.Material, "{0}.mat" },
                { ResType.Scenes, "{0}.unity" }
            };
        }

        // 结束资源管理时清空各域模板，并归还仍在等待帧末销毁的引用。
        public virtual void OnDestroy()
        {
            m_Destroyed = true;
            m_BindingOwners.Clear();
            ClearAll();
            ReleasePendingPrefabs();
            UnLoadAssets();
        }

        // 每帧处理延迟释放，每秒清理一次已销毁组件的绑定。
        public void OnIUpdate(float dt)
        {
            ReleasePendingPrefabs();
            // 仅扫描使用动态绑定的对象，暂停游戏时也能回收已销毁控件。
            if (m_BindingOwners.Count == 0 || Time.unscaledTime < m_NextBindingCheck) return;
            m_NextBindingCheck = Time.unscaledTime + 1f;
            m_BindingOwners.RemoveWhere(owner => owner == null || !owner.PruneBindings(m_DestroyedTargets));
        }

        #endregion

        #region 外部接口 - 通用加载与释放

        // 同步加载。Prefab 由域持有，其他资源每次成功加载都要调用一次 ReleaseAsset。
        public T LoadAsset<T>(string path, ResType resType, bool forceGlobal = false) where T : UnityEngine.Object
        {
            if (m_Destroyed) return null;
            if (resType == ResType.Prefab)
            {
                return LoadPrefab(path, forceGlobal) as T;
            }

            var handle = LoadHandle<T>(path, resType);
            T asset = handle.WaitForCompletion();
            if (asset != null && handle.Status == AsyncOperationStatus.Succeeded) return asset;

            Release(handle);
            Debug.LogError($"[ResMgr] Load failed: {path}");
            return null;
        }

        // 异步加载失败时由管理器释放并回调 null。Prefab 由资源域持有，其他资源成功后由调用方配对释放。
        public void LoadAssetAsync<T>(string path, ResType resType, Action<T> callback, bool forceGlobal = false) where T : UnityEngine.Object
        {
            if (callback == null) return;
            if (m_Destroyed)
            {
                callback(null);
                return;
            }
            if (resType == ResType.Prefab)
            {
                LoadPrefabAsync(path, prefab => callback(prefab as T), forceGlobal);
                return;
            }

            LoadHandle<T>(path, resType).Completed += op =>
            {
                if (!m_Destroyed && op.Status == AsyncOperationStatus.Succeeded && op.Result != null)
                {
                    callback(op.Result);
                    return;
                }

                Release(op);
                callback(null);
            };
        }

        // 每次成功加载非 Prefab 资源，对应一次释放。绑定到控件的资源由 ResBase 负责。
        public void ReleaseAsset(UnityEngine.Object asset)
        {
            if (asset is GameObject)
            {
                Debug.LogError("[ResMgr] Prefab 由缓存域持有，请勿直接释放。");
                return;
            }
            if (asset != null) Addressables.Release(asset);
        }

        // 请求 Unity 清理未使用资源并执行 GC，已持有的加载引用仍需配对释放。
        public void UnLoadAssets()
        {
            Resources.UnloadUnusedAssets();
            GC.Collect();
        }

        #endregion

        #region 外部接口 - 同步加载

        // 同一资源域复用模板，需要实例时调用 Instantiate。
        public GameObject LoadPrefab(string path, bool forceGlobal = false)
        {
            if (m_Destroyed) return null;
            var scope = forceGlobal ? ResTypeByScene.Global : CurrentTypeBySceneType;
            var key = (scope, GetAddress(path, ResType.Prefab), (string)null);
            var entry = GetPrefab(key);
            if (!entry.Handle.IsDone) entry.Handle.WaitForCompletion();
            return FinishPrefab(key, entry);
        }

        // 以下非 Prefab 加载接口每次成功都会取得一份引用，用完调用 ReleaseAsset。
        public Sprite LoadSprite(string path, bool forceGlobal = false)
        {
            return LoadAsset<Sprite>(path, ResType.Sprite, forceGlobal);
        }

        public SpriteAtlas LoadSpriteAtlas(string path, bool forceGlobal = false)
        {
            return LoadAsset<SpriteAtlas>(path, ResType.SpriteAtlas, forceGlobal);
        }

        public AudioClip LoadAudio(string path, bool forceGlobal = false)
        {
            return LoadAsset<AudioClip>(path, ResType.Audio, forceGlobal);
        }

        public Font LoadFont(string path, bool forceGlobal = false)
        {
            return LoadAsset<Font>(path, ResType.Font, forceGlobal);
        }

        public Material LoadMaterial(string path, bool forceGlobal = false)
        {
            return LoadAsset<Material>(path, ResType.Material, forceGlobal);
        }

        public ScriptableObject LoadScriptableObject(string path, bool forceGlobal = false)
        {
            return LoadAsset<ScriptableObject>(path, ResType.Asset, forceGlobal);
        }

        public TextAsset LoadTextAsset(string path, bool forceGlobal = false)
        {
            return LoadAsset<TextAsset>(path, ResType.Bytes, forceGlobal);
        }

        #endregion

        #region 外部接口 - 异步加载

        // 缓存命中时可能同步回调，失败或所属域已清理时返回 null。
        public void LoadPrefabAsync(string path, Action<GameObject> callback, bool forceGlobal = false)
        {
            var scope = forceGlobal ? ResTypeByScene.Global : CurrentTypeBySceneType;
            LoadPrefabAsync(path, callback, scope, null);
        }

        // 以下非 Prefab 异步接口在失败时回调 null，成功后由接收方调用 ReleaseAsset。
        public void LoadSpriteAsync(string path, Action<Sprite> callback, bool forceGlobal = false)
        {
            LoadAssetAsync<Sprite>(path, ResType.Sprite, callback, forceGlobal);
        }

        public void LoadSpriteAtlasAsync(string path, Action<SpriteAtlas> callback, bool forceGlobal = false)
        {
            LoadAssetAsync<SpriteAtlas>(path, ResType.SpriteAtlas, callback, forceGlobal);
        }

        public void LoadAudioAsync(string path, Action<AudioClip> callback, bool forceGlobal = false)
        {
            LoadAssetAsync<AudioClip>(path, ResType.Audio, callback, forceGlobal);
        }

        public void LoadFontAsync(string path, Action<Font> callback, bool forceGlobal = false)
        {
            LoadAssetAsync<Font>(path, ResType.Font, callback, forceGlobal);
        }

        public void LoadMaterialAsync(string path, Action<Material> callback, bool forceGlobal = false)
        {
            LoadAssetAsync<Material>(path, ResType.Material, callback, forceGlobal);
        }

        public void LoadScriptableObjectAsync(string path, Action<ScriptableObject> callback, bool forceGlobal = false)
        {
            LoadAssetAsync<ScriptableObject>(path, ResType.Asset, callback, forceGlobal);
        }

        public void LoadTextAssetAsync(string path, Action<TextAsset> callback, bool forceGlobal = false)
        {
            LoadAssetAsync<TextAsset>(path, ResType.Bytes, callback, forceGlobal);
        }

        #endregion

        #region 外部接口 - 实例管理

        // 只用于 Addressables.InstantiateAsync 创建的实例。
        // 框架默认通过 ResMgr.Instantiate 创建实例，销毁时请调用 ResMgr.Destroy。
        public void ReleaseInstance(GameObject instance)
        {
            if (instance != null)
            {
                Addressables.ReleaseInstance(instance);
            }
        }

        // 实例化对象 (对 UnityEngine.Object.Instantiate 的封装)
        public GameObject Instantiate(GameObject prefab, Transform parent = null)
        {
            if (prefab == null) return null;
            return UnityEngine.Object.Instantiate(prefab, parent);
        }

        // 销毁对象 (对 UnityEngine.Object.Destroy 的封装)
        public void Destroy(GameObject instance)
        {
            if (instance != null)
            {
                UnityEngine.Object.Destroy(instance);
            }
        }

        #endregion

        #region 内部接口 - 地址与动态资源

        private string GetAddress(string path, ResType resType)
        {
            // RawImage 可传入完整的图片地址，兼容无后缀路径的 .asset 规则。
            if (resType == ResType.Asset && System.IO.Path.HasExtension(path)) return path;
            if (m_ResTypeFormatDic.TryGetValue(resType, out string format))
                return string.Format(format, path);
            return path;
        }

        // 动态绑定直接持有本次加载的句柄，避免通过路径猜测应该释放哪一次加载。
        internal AsyncOperationHandle<T> LoadHandle<T>(string path, ResType type) where T : UnityEngine.Object
        {
            return Addressables.LoadAssetAsync<T>(GetAddress(path, type));
        }

        // 归还调用方持有的那一次加载引用。
        internal static void Release(AsyncOperationHandle handle)
        {
            if (handle.IsValid()) Addressables.Release(handle);
        }

        // 只跟踪存在动态绑定的使用者，最后一个绑定移除后在下次检查中移出。
        internal void TrackBindings(ResBase owner)
        {
            m_BindingOwners.Add(owner);
        }

        #endregion

        #region 内部接口 - 模板缓存与回收

        // 同一域、地址和 UI Key 共享一次加载，包括尚未完成的请求。
        private PrefabEntry GetPrefab((ResTypeByScene Scope, string Address, string UIKey) key)
        {
            if (!m_Prefabs.TryGetValue(key, out var entry))
            {
                entry = new PrefabEntry { Handle = Addressables.LoadAssetAsync<GameObject>(key.Address) };
                m_Prefabs.Add(key, entry);
            }
            return entry;
        }

        // 清域后即使同一地址重新加载，旧请求也不能使用新条目的资源。
        private GameObject FinishPrefab((ResTypeByScene Scope, string Address, string UIKey) key, PrefabEntry entry)
        {
            if (!m_Prefabs.TryGetValue(key, out var current) || current != entry) return null;
            if (entry.Handle.Status == AsyncOperationStatus.Succeeded && entry.Handle.Result != null)
            {
                return entry.Handle.Result;
            }

            m_Prefabs.Remove(key);
            Release(entry.Handle);
            Debug.LogError($"[ResMgr] Failed to load prefab: {key.Address}");
            return null;
        }

        // UI 按独立 Key 持有模板，普通调用按域复用。缓存命中时立即回调。
        internal void LoadPrefabAsync(string path, Action<GameObject> callback, ResTypeByScene scope, string uiKey)
        {
            if (callback == null) return;
            if (m_Destroyed)
            {
                callback(null);
                return;
            }

            var key = (scope, GetAddress(path, ResType.Prefab), uiKey);
            var entry = GetPrefab(key);
            if (entry.Handle.IsDone)
            {
                callback(FinishPrefab(key, entry));
                return;
            }
            entry.Handle.Completed += _ => callback(FinishPrefab(key, entry));
        }

        // 仅 UI 可以按 Key 提前卸载。普通 Prefab 可能仍被池中实例使用。
        internal void UnloadUIPrefab(string path, ResTypeByScene scope, string uiKey)
        {
            if (string.IsNullOrEmpty(uiKey)) return;
            var key = (scope, GetAddress(path, ResType.Prefab), uiKey);
            if (!m_Prefabs.TryGetValue(key, out var entry)) return;
            m_Prefabs.Remove(key);
            ReleasePrefab(entry.Handle);
        }

        // Destroy 到帧末才生效。先移除缓存，下一帧再归还旧实例依赖的引用。
        private void ReleasePrefab(AsyncOperationHandle<GameObject> handle)
        {
            m_PendingReleases.Enqueue((Time.frameCount, handle));
        }

        // 集中处理，退出时也能释放本帧已移出缓存的句柄。
        private void ReleasePendingPrefabs()
        {
            while (m_PendingReleases.Count > 0)
            {
                if (!m_Destroyed && m_PendingReleases.Peek().Frame == Time.frameCount) break;
                Release(m_PendingReleases.Dequeue().Handle);
            }
        }

        #endregion

        #region 内部接口 - 场景切换与清理

        // 切换场景逻辑 (异步)
        // 由流程管理器串行调用。加载成功才切换资源域，失败回调 false。
        internal void LoadSceneAsync(string scenePath, ResTypeByScene newSceneType, Action<bool> onComplete)
        {
            if (m_Destroyed || IsChangingScene || string.IsNullOrWhiteSpace(scenePath))
            {
                onComplete(false);
                return;
            }

            var previous = CurrentTypeBySceneType;
            string address = GetAddress(scenePath, ResType.Scenes);
            IsChangingScene = true;
            AsyncOperationHandle<SceneInstance> handle;
            try
            {
                // Single 模式会销毁旧场景，先通知对象池停止特效和定时器。
                Global.gApp.gDispatcherMgr.Dispatch(EventDefine.LoadingScene, previous, newSceneType);
                handle = Addressables.LoadSceneAsync(address, LoadSceneMode.Single);
            }
            catch (Exception e)
            {
                IsChangingScene = false;
                Debug.LogException(e);
                onComplete(false);
                return;
            }

            handle.Completed += op =>
            {
                IsChangingScene = false;
                if (op.Status != AsyncOperationStatus.Succeeded)
                {
                    Release(op);
                    Debug.LogError($"[ResMgr] Async Load Scene failed: {address}");
                    onComplete(false);
                    return;
                }

                if (m_Destroyed)
                {
                    onComplete(false);
                    return;
                }

                // 场景加载成功后才切换资源域，失败时保留原域的 Prefab。
                CurrentTypeBySceneType = newSceneType;
                if (previous != ResTypeByScene.Global && previous != newSceneType)
                {
                    ClearSceneRes(previous);
                }
                UnLoadAssets();
                onComplete(true);
            };
        }

        // 清理指定域，正在加载的旧请求也会失效。
        private void ClearSceneRes(ResTypeByScene typeBySceneType)
        {
            var keys = new List<(ResTypeByScene Scope, string Address, string UIKey)>(m_Prefabs.Keys);
            foreach (var key in keys)
            {
                if (key.Scope != typeBySceneType) continue;
                var entry = m_Prefabs[key];
                m_Prefabs.Remove(key);
                ReleasePrefab(entry.Handle);
            }
        }

        // 重启游戏时彻底清理
        private void ClearAll()
        {
            foreach (ResTypeByScene type in Enum.GetValues(typeof(ResTypeByScene)))
            {
                ClearSceneRes(type);
            }
            CurrentTypeBySceneType = ResTypeByScene.Global;
        }

        #endregion
    }
}
