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
    /// <summary>
    /// 资源管理器
    /// 职责：统一负责基于 Addressables 的资源加载与卸载。
    /// Prefab 按域缓存，其他资源由使用者配对释放。
    /// </summary>
    public class ResMgr : IUpdate
    {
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
        private float m_NextBindingCheck;
        private bool m_Destroyed;

        /// <summary>
        /// 当前资源加载所属的场景域
        /// </summary>
        public ResTypeByScene CurrentTypeBySceneType { get; private set; } = ResTypeByScene.Global;

        internal bool IsChangingScene { get; private set; }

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

        public virtual void OnDestroy()
        {
            m_Destroyed = true;
            m_BindingOwners.Clear();
            ClearAll();
            ReleasePendingPrefabs();
            UnLoadAssets();
        }

        private string GetAddress(string path, ResType resType)
        {
            // RawImage 可传入完整的图片地址，兼容无后缀路径的 .asset 规则。
            if (resType == ResType.Asset && System.IO.Path.HasExtension(path)) return path;
            if (m_ResTypeFormatDic.TryGetValue(resType, out string format))
                return string.Format(format, path);
            return path;
        }

        /// <summary>
        /// 同步加载。Prefab 由域持有，其他资源每次成功加载都要调用一次 ReleaseAsset。
        /// </summary>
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

        /// <summary>
        /// 通用异步加载接口。失败由管理器释放，成功后由调用方接管。
        /// </summary>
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

        // 动态绑定直接持有本次加载的句柄，避免通过路径猜测应该释放哪一次加载。
        internal AsyncOperationHandle<T> LoadHandle<T>(string path, ResType type) where T : UnityEngine.Object
        {
            return Addressables.LoadAssetAsync<T>(GetAddress(path, type));
        }

        internal static void Release(AsyncOperationHandle handle)
        {
            if (handle.IsValid()) Addressables.Release(handle);
        }

        public void ReleaseAsset(UnityEngine.Object asset)
        {
            if (asset is GameObject)
            {
                Debug.LogError("[ResMgr] Prefab 由缓存域持有，请勿直接释放。");
                return;
            }
            if (asset != null) Addressables.Release(asset);
        }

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

        internal void TrackBindings(ResBase owner)
        {
            m_BindingOwners.Add(owner);
        }

        public void OnIUpdate(float dt)
        {
            ReleasePendingPrefabs();
            // 仅扫描使用动态绑定的对象，暂停游戏时也能回收已销毁控件。
            if (m_BindingOwners.Count == 0 || Time.unscaledTime < m_NextBindingCheck) return;
            m_NextBindingCheck = Time.unscaledTime + 1f;
            m_BindingOwners.RemoveWhere(owner => owner == null || !owner.PruneBindings(m_DestroyedTargets));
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

        /// <summary>
        /// 手动卸载全部资源
        /// </summary>
        public void UnLoadAssets()
        {
            Resources.UnloadUnusedAssets();
            GC.Collect();
        }
        
        /// <summary>
        /// 切换场景逻辑 (异步)
        /// </summary>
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

        /// <summary>
        /// 清理指定域，正在加载的旧请求也会失效。
        /// </summary>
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

        // --- 封装便捷接口 ---

        public GameObject LoadPrefab(string path, bool forceGlobal = false)
        {
            if (m_Destroyed) return null;
            var scope = forceGlobal ? ResTypeByScene.Global : CurrentTypeBySceneType;
            var key = (scope, GetAddress(path, ResType.Prefab), (string)null);
            var entry = GetPrefab(key);
            if (!entry.Handle.IsDone) entry.Handle.WaitForCompletion();
            return FinishPrefab(key, entry);
        }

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

        // --- 异步封装接口 ---

        public void LoadPrefabAsync(string path, Action<GameObject> callback, bool forceGlobal = false)
        {
            var scope = forceGlobal ? ResTypeByScene.Global : CurrentTypeBySceneType;
            LoadPrefabAsync(path, callback, scope, null);
        }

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
        
        /// <summary>
        /// 释放资源实例 (GameObject)
        /// 注意：如果是通过 ResMgr.Instantiate 创建的 (基于 Object.Instantiate)，请使用 ResMgr.Destroy。
        /// 如果是通过 Addressables.InstantiateAsync 创建的，才使用此方法。
        /// 目前 ResMgr 采用 Asset 模式，所以此方法主要用于兼容或特定 Addressable 实例。
        /// </summary>
        public void ReleaseInstance(GameObject instance)
        {
            if (instance != null)
            {
                Addressables.ReleaseInstance(instance);
            }
        }

        /// <summary>
        /// 实例化对象 (对 UnityEngine.Object.Instantiate 的封装)
        /// </summary>
        public GameObject Instantiate(GameObject prefab, Transform parent = null)
        {
            if (prefab == null) return null;
            return UnityEngine.Object.Instantiate(prefab, parent);
        }

        /// <summary>
        /// 销毁对象 (对 UnityEngine.Object.Destroy 的封装)
        /// </summary>
        public void Destroy(GameObject instance)
        {
            if (instance != null)
            {
                UnityEngine.Object.Destroy(instance);
            }
        }
        
        /// <summary>
        /// 重启游戏时彻底清理
        /// </summary>
        private void ClearAll()
        {
            foreach (ResTypeByScene type in Enum.GetValues(typeof(ResTypeByScene)))
            {
                ClearSceneRes(type);
            }
            CurrentTypeBySceneType = ResTypeByScene.Global;
        }
    }
}
