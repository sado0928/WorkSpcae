using UnityEngine;
using System.Collections.Generic;

namespace Game.Runtime.Hotfix
{
    // 管理特效的播放、画质和数量限制，实例复用由对象池负责。
    public class EffectMgr:IUpdate
    {
        #region 字段与属性

        public Transform m_EffectRoot { get; private set; }
        public EffectConfig CurrentConfig { get; private set; }

        private List<EffectBase> m_Effects = new List<EffectBase>();

        public bool IsEffectLimit { get;private set; }

        #endregion

        #region 生命周期

        public EffectMgr()
        {
            m_EffectRoot = new GameObject("EffectRoot").transform;
            Object.DontDestroyOnLoad(m_EffectRoot.gameObject);

            // 默认初始化为高画质配置
            SetEffectConfig(EffectDefine.High);
        }

        // 先归还活跃特效，再销毁常驻挂点。
        public void OnDestroy()
        {
            var list = new List<EffectBase>(m_Effects);
            foreach (var h in list) Dispose(h);
            m_Effects.Clear();
            if (m_EffectRoot != null) Global.gApp.gResMgr.Destroy(m_EffectRoot.gameObject);
        }

        // 启用数量限制时，从列表末尾回收超限特效。
        public void OnIUpdate(float dt)
        {
            if (IsEffectLimit && m_Effects.Count > CurrentConfig.EffectLimit)
            {
                // 从后往前清理超出限制的特效
                for (int i = m_Effects.Count - 1; i >= CurrentConfig.EffectLimit; i--)
                {
                    Dispose(m_Effects[i]);
                }
            }
        }

        #endregion

        #region 外部接口

        // 切换画质，并应用到所有现有特效
        public void SetEffectConfig(string key)
        {
            CurrentConfig = EffectDefine.GetUIConfig(key);
            if (CurrentConfig == null) return;

            foreach (var effectBase in m_Effects)
            {
                effectBase.ApplyConfig(CurrentConfig);
            }

            Debug.Log($"[EffectMgr] Quality Switched to: {key}");
        }

        // 开启后在逐帧更新中回收超过画质配置上限的特效。
        public void SetEffectIsLimit(bool isLimit)
        {
            IsEffectLimit = isLimit;
        }

        // 在 parent 下播放 assetPath 对应的特效。省略挂点时使用常驻特效根节点。
        // 非循环特效按 duration 秒回收，非正值使用特效自身时长。循环特效忽略 duration，需主动 Dispose。
        // 加载失败或指定挂点已销毁时回调 null。
        public EffectHandle<T> PlayEffect<T>(string assetPath, Transform parent = null, bool isLoop = false,float duration = -1f) where T : EffectBase
        {
            EffectHandle<T> handle = new EffectHandle<T>();

            Global.gApp.gPoolMgr.Spawn<T>(assetPath).SetCallback((effectBase) =>
            {
                if (effectBase == null)
                {
                    handle.Complete(null);
                    return;
                }
                if (m_EffectRoot == null || (!ReferenceEquals(parent, null) && parent == null))
                {
                    Global.gApp.gPoolMgr.Despawn(effectBase.gameObject);
                    handle.Complete(null);
                    return;
                }
                effectBase.transform.SetParent(parent ?? m_EffectRoot, false);
                if (isLoop) effectBase.SetLoop(true);

                m_Effects.Add(effectBase);

                // 优先使用传入的 duration，如果没有则使用 EffectBase 自动计算的时长
                if (!isLoop)
                {
                    float finalDuration = duration > 0 ? duration : effectBase.m_MaxDuration;
                    effectBase.SetFinalDuration(finalDuration);
                }
                handle.Complete(effectBase);
            });

            return handle;
        }

        // 无需取得实例时使用，手动回收循环特效请使用带句柄的重载。
        public void PlayEffect(string assetPath, Transform parent = null, bool isLoop = false,float duration = -1f)
        {
            PlayEffect<EffectBase>(assetPath, parent, isLoop, duration);
        }

        // 停止并归还活跃特效，重复归还不产生额外操作。
        public void Dispose(EffectBase handle)
        {
            if (handle == null) return;
            if (m_Effects.Contains(handle))
            {
                Global.gApp.gPoolMgr.Despawn(handle.gameObject);
            }
        }

        #endregion

        #region 内部接口

        // 由对象池回收流程调用，移除活跃记录，避免再次回收。
        public void OnDespawn(EffectBase handle)
        {
            if (handle == null) return;
            if (m_Effects.Contains(handle))
            {
                m_Effects.Remove(handle);
            }
        }

        #endregion
    }
}
