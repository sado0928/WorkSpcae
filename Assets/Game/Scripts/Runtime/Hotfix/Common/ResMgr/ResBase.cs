using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Game.Runtime.Hotfix
{
    /// <summary>
    /// 资源管理基类
    /// 职责：为 UI 或其他逻辑对象提供极简的动态资源加载封装。
    /// 特色：内部自动处理组件赋值与异步回调，降低业务层心智负担。
    /// </summary>
    public abstract class ResBase : MonoBehaviour
    {
        // 语言标识，预留给未来多语言系统
        protected string m_Language = "zh_CN";

        // 每个组件只持有当前显示的资源。替换失败时继续显示旧资源。
        private sealed class Binding
        {
            public int Version;
            public AsyncOperationHandle Handle;
        }

        private readonly Dictionary<Component, Binding> m_LoadedAssets = new();
        private bool m_Released;

        // 同一挂点只接受最后一次播放请求。
        private readonly Dictionary<int, (EffectBase Effect, Canvas Canvas, int Offset)> m_EffectDic = new();
        private readonly Dictionary<int, int> m_EffectVersions = new();

        // 特效排序相对所在 Canvas，置顶和关闭其他界面时同步变化。
        private const int m_EffectOrderStep = 5;

        #region 资源加载接口 (Simplified API)

        /// <summary>
        /// 播放 UI 特效并托管生命周期
        /// </summary>
        /// <param name="path">特效资源路径</param>
        /// <param name="parent">挂点，默认为当前 UI</param>
        /// <returns></returns>
        public void PlayEffect(string path, Transform parent,bool isLoop = false,float duration = -1f )
        {
            if (m_Released) return;
            if (string.IsNullOrEmpty(path))
            {
                Global.LogError("error by ResBase function for PlayEffect , path is empty");
                return ;
            }
            if (parent == null)
            {
                Global.LogError("error by ResBase function for PlayEffect , parent is empty");
                return ;
            }
            
            // 如果是同一个父节点需要清理一下老特效
            int parentId = parent.GetInstanceID();
            int parentLayer = parent.gameObject.layer;
            m_EffectVersions.TryGetValue(parentId, out int version);
            version++;
            m_EffectVersions[parentId] = version;
            if (m_EffectDic.TryGetValue(parentId, out var previous))
            {
                m_EffectDic.Remove(parentId);
                Global.gApp.gEffectMgr.Dispose(previous.Effect);
            }
            
            // 向上查找第一个 Canvas 
            Canvas canvas = parent.GetComponentInParent<Canvas>();
            if (canvas == null)
            {
                Global.LogError("error by ResBase function for PlayEffect , parent canvas is not found");
                return ;
            }

            Global.gApp.gEffectMgr.PlayEffect<EffectBase>(path, parent,isLoop,duration).SetCallback((effectBase) =>
            {
                if (effectBase == null) return;
                if (m_Released || parent == null || canvas == null ||
                    !m_EffectVersions.TryGetValue(parentId, out int current) || current != version)
                {
                    Global.gApp.gEffectMgr.Dispose(effectBase);
                    return;
                }
                effectBase.SetGameObjectLayer(parentLayer);
                int offset = m_EffectOrderStep;
                foreach (var item in m_EffectDic.Values)
                {
                    if (item.Canvas == canvas) offset = Mathf.Max(offset, item.Offset + m_EffectOrderStep);
                }
                offset = Mathf.Min(offset, Global.gApp.gUIMgr.m_OrderStep - 1);
                effectBase.SetSortingOrder(canvas.sortingOrder + offset);
                m_EffectDic[parentId] = (effectBase, canvas, offset);
                // 定时回池后立即解除归属，避免旧界面误收已被其他界面复用的特效。
                effectBase.OnReturned = () => m_EffectDic.Remove(parentId);
            });
        }

        /// <summary>
        /// 自动加载并设置图片 (Image)
        /// </summary>
        /// <param name="image">UI Image 组件</param>
        /// <param name="path">资源路径</param>
        /// <param name="forceGlobal">兼容原接口，动态资源跟随使用者释放</param>
        public void LoadSprite(Image image, string path, bool forceGlobal = false)
        {
            if (image == null || string.IsNullOrEmpty(path)) return;

            BindAsset<Sprite>(image, path, ResType.Sprite, sprite => image.sprite = sprite);
        }

        /// <summary>
        /// 自动加载并设置 RawImage
        /// </summary>
        public void LoadTexture(RawImage rawImage, string path, bool forceGlobal = false)
        {
            if (rawImage == null || string.IsNullOrEmpty(path)) return;

            BindAsset<Texture2D>(rawImage, path, ResType.Asset, tex => rawImage.texture = tex);
        }

        /// <summary>
        /// 自动加载并设置材质 (Renderer)
        /// </summary>
        public void LoadMaterial(Renderer renderer, string path, bool forceGlobal = false)
        {
            if (renderer == null || string.IsNullOrEmpty(path)) return;

            BindAsset<Material>(renderer, path, ResType.Material, mat => renderer.sharedMaterial = mat);
        }

        /// <summary>
        /// 列表项回收时解除绑定。已被业务替换的图片或材质保持不变。
        /// </summary>
        public void ReleaseAsset(Component target)
        {
            // 已销毁的 Unity 对象仍可作为字典的键。
            if (ReferenceEquals(target, null) || !m_LoadedAssets.TryGetValue(target, out var binding)) return;
            m_LoadedAssets.Remove(target);
            binding.Version++;
            var handle = binding.Handle;
            if (!handle.IsValid()) return;

            try
            {
                if (target == null) return;
                var asset = handle.Result as UnityEngine.Object;
                if (target is Image image && image.sprite == asset)
                {
                    image.sprite = null;
                }
                else if (target is RawImage raw && raw.texture == asset)
                {
                    raw.texture = null;
                }
                else if (target is Renderer renderer && renderer.sharedMaterial == asset)
                {
                    renderer.sharedMaterial = null;
                }
            }
            finally
            {
                ResMgr.Release(handle);
            }
        }

        #endregion

        #region 音频播放封装 (Wrapper for AudioMgr)

        /// <summary>
        /// 播放 UI 音效 (2D)
        /// </summary>
        public void PlaySound(string audioKey)
        {
            Global.gApp.gAudioMgr.PlaySFX(audioKey);
        }

        /// <summary>
        /// 播放语音
        /// </summary>
        public void PlayVoice(string audioKey)
        {
            Global.gApp.gAudioMgr.PlayVoice(audioKey);
        }

        #endregion

        #region 内部管理与自动释放

        private void BindAsset<T>(Component target, string path, ResType type, Action<T> assign) where T : UnityEngine.Object
        {
            if (m_Released) return;
            if (!m_LoadedAssets.TryGetValue(target, out var binding))
            {
                if (m_LoadedAssets.Count == 0) Global.gApp.gResMgr.TrackBindings(this);
                binding = new Binding();
                m_LoadedAssets.Add(target, binding);
            }

            int version = ++binding.Version;
            var handle = Global.gApp.gResMgr.LoadHandle<T>(path, type);
            handle.Completed += op =>
            {
                // 组件销毁或已请求下一张图片时，旧请求只归还自己的引用。
                if (m_Released || target == null || version != binding.Version)
                {
                    ResMgr.Release(op);
                    return;
                }
                if (op.Status != AsyncOperationStatus.Succeeded || op.Result == null)
                {
                    ResMgr.Release(op);
                    return;
                }

                try
                {
                    assign(op.Result);
                }
                catch (Exception e)
                {
                    ResMgr.Release(op);
                    Debug.LogException(e);
                    return;
                }

                // 赋值可能同步触发控件回收，已移除的绑定不能再持有句柄。
                if (m_Released || !m_LoadedAssets.TryGetValue(target, out var current) || current != binding)
                {
                    ResMgr.Release(op);
                    return;
                }
                var previous = binding.Handle;
                binding.Handle = op;
                ResMgr.Release(previous);
            };
        }

        // 父界面仍然存活时，归还已单独销毁的子控件引用。
        internal bool PruneBindings(List<Component> destroyed)
        {
            foreach (var target in m_LoadedAssets.Keys)
            {
                if (target == null) destroyed.Add(target);
            }
            foreach (var target in destroyed) ReleaseAsset(target);
            destroyed.Clear();
            return m_LoadedAssets.Count > 0;
        }

        private void ReleaseAssets()
        {
            foreach (var binding in m_LoadedAssets.Values)
            {
                ResMgr.Release(binding.Handle);
            }
            m_LoadedAssets.Clear();
        }

        protected void RefreshEffectSorting()
        {
            foreach (var item in m_EffectDic.Values)
            {
                if (item.Effect == null || item.Canvas == null) continue;
                item.Effect.SetSortingOrder(item.Canvas.sortingOrder + item.Offset);
            }
        }

        // 在销毁父节点前先归还特效，避免在 Unity 销毁子节点时重新设置父节点。
        internal void DisposeEffect()
        {
            m_EffectVersions.Clear();
            foreach (var item in m_EffectDic.Values)
            {
                var effect = item.Effect;
                if (effect == null) continue;
                effect.OnReturned = null;
                Global.gApp.gEffectMgr.Dispose(effect);
            }
            m_EffectDic.Clear();
        }

        protected virtual void OnDestroy()
        {
            m_Released = true;
            ReleaseAssets();
            DisposeEffect();
        }

        #endregion
    }
}