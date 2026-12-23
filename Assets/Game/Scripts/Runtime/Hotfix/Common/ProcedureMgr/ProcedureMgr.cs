using System;
using System.Collections.Generic;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    // 管理场景流程切换，等待目标场景及其关键界面就绪。
    public class ProcedureMgr:IUpdate
    {
        #region 字段与属性

        // 当前流程
        private ProcedureBase m_CurrentProcedure;
        // 流程注册表
        private Dictionary<string, ProcedureBase> m_Procedures = new Dictionary<string, ProcedureBase>();

        private bool m_WaitingForRetry;

        // 目标流程 Key (在 Loading 期间暂存)
        public string TargetProcedureKey { get; private set; }

        // 从离开旧流程到目标界面就绪，含等待玩家重试的时间。
        internal bool IsLoading => TargetProcedureKey != null || m_WaitingForRetry;

        #endregion

        #region 生命周期

        public ProcedureMgr()
        {
            // 注册流程
            AddProcedure(ProcedureDefine.LoadingScene, new ProcedureLoading());
            AddProcedure(ProcedureDefine.MainScene, new ProcedureMain());
            AddProcedure(ProcedureDefine.Level1Scene, new ProcedureLevel1());
        }

        public void OnIUpdate(float dt)
        {
            if (m_CurrentProcedure != null)
            {
                m_CurrentProcedure.OnUpdate(dt);
            }
        }

        public void OnDestroy()
        {
            foreach (var kv in m_Procedures)
            {
                kv.Value.OnDestroy();
            }
            m_Procedures.Clear();
            m_CurrentProcedure = null;
            TargetProcedureKey = null;
            m_WaitingForRetry = false;
        }

        #endregion

        #region 外部接口

        // 注册流程并传入对应场景的配置，同一 Key 只保留首次注册的实例。
        public void AddProcedure(string key, ProcedureBase procedure)
        {
            // 获取配置并初始化
            ProcedureConfig config = ProcedureDefine.GetProcedureConfig(key);
            procedure.OnInit(key, config);

            if (!m_Procedures.ContainsKey(key))
            {
                m_Procedures.Add(key, procedure);
            }
        }

        // 先进入加载流程。切换期间忽略新请求，关键界面就绪后才允许再次切换。
        public void ChangeState(string key)
        {
            // 离开旧流程前锁定目标，避免连续切换使场景和业务流程错位。
            if (TargetProcedureKey != null) return;
            if (string.IsNullOrEmpty(key) || key == ProcedureDefine.LoadingScene ||
                !m_Procedures.ContainsKey(key) || string.IsNullOrWhiteSpace(ProcedureDefine.GetProcedureConfig(key)?.Path))
            {
                Debug.LogError($"[ProcedureMgr] Invalid target: {key}");
                return;
            }

            m_WaitingForRetry = false;
            TargetProcedureKey = key;
            SwitchInternal(ProcedureDefine.LoadingScene);
        }

        #endregion

        #region 内部接口

        // 场景就绪后由 ProcedureLoading 通知目标流程进入。
        internal void OnLoadingComplete()
        {
            if (TargetProcedureKey == null) return;
            // 主界面可能仍在异步加载，由 LoadingFinish 统一解锁。
            SwitchInternal(TargetProcedureKey);
        }

        // 失败后允许重试，同时继续拦截普通界面，避免遮挡恢复入口。
        internal void FinishLoading(bool success)
        {
            TargetProcedureKey = null;
            m_WaitingForRetry = !success;
        }

        // 非主场景失败时只回退一次。返回 false 时由调用方结束加载并显示重试。
        internal bool TryReturnToMain()
        {
            if (TargetProcedureKey != ProcedureDefine.MainScene)
            {
                TargetProcedureKey = ProcedureDefine.MainScene;
                return true;
            }

            return false;
        }

        // 先退出当前流程，再进入目标流程。目标就绪后需发送 LoadingFinish。
        private void SwitchInternal(string key)
        {
            if (m_Procedures.TryGetValue(key, out ProcedureBase targetProcedure))
            {
                if (m_CurrentProcedure != null)
                {
                    m_CurrentProcedure.OnLeave();
                }

                m_CurrentProcedure = targetProcedure;
                Debug.Log($"[ProcedureMgr] Switch to: {key}");
                m_CurrentProcedure.OnEnter();
            }
            else
            {
                Debug.LogError($"[ProcedureMgr] Procedure not found: {key}");
            }
        }

        #endregion
    }
}
