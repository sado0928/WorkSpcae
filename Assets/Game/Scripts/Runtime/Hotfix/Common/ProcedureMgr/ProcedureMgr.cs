using System;
using System.Collections.Generic;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    public class ProcedureMgr:IUpdate
    {
        // 当前流程
        private ProcedureBase m_CurrentProcedure;
        // 流程注册表
        private Dictionary<string, ProcedureBase> m_Procedures = new Dictionary<string, ProcedureBase>();
        
        // 目标流程 Key (在 Loading 期间暂存)
        public string TargetProcedureKey { get; private set; }

        public ProcedureMgr()
        {
            // 注册流程
            AddProcedure(ProcedureDefine.LoadingScene, new ProcedureLoading());
            AddProcedure(ProcedureDefine.MainScene, new ProcedureMain());
            AddProcedure(ProcedureDefine.Level1Scene, new ProcedureLevel1());
        }
        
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

            TargetProcedureKey = key;
            SwitchInternal(ProcedureDefine.LoadingScene);
        }

        /// <summary>
        /// Loading 流程结束后的回调，由 ProcedureLoading 调用
        /// </summary>
        internal void OnLoadingComplete()
        {
            if (TargetProcedureKey == null) return;
            SwitchInternal(TargetProcedureKey);
            TargetProcedureKey = null;
        }

        // 非主场景失败时只回退一次。主场景也失败则解除切换锁，允许手动重试。
        internal bool TryReturnToMain()
        {
            if (TargetProcedureKey != ProcedureDefine.MainScene)
            {
                TargetProcedureKey = ProcedureDefine.MainScene;
                return true;
            }

            TargetProcedureKey = null;
            return false;
        }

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
        }
    }
}
