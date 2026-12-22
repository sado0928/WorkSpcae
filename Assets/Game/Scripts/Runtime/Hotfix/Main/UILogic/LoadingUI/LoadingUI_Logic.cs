using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using TMPro;

namespace Game.Runtime.Hotfix
{
    public partial class LoadingUI : IPointerClickHandler
    {
        private Slider m_Slider;
        private TMP_Text m_Info;
        private string m_LoadingText;
        private bool m_CanRetry;

        protected override void OnInit()
        {
            m_Info = GetComponentInChildren<TMP_Text>(true);
            if (m_Info != null) m_LoadingText = m_Info.text;
            // 在子节点中寻找 Slider 组组件
            m_Slider = GetComponentInChildren<Slider>(true);
            if (m_Slider == null)
            {
                Debug.LogError("[LoadingUI] No Slider component found in children!");
            }
        }

        internal void ResetProgress()
        {
            m_CanRetry = false;
            if (m_Info != null) m_Info.text = m_LoadingText;
            SetProgress(0f);
        }

        internal void ShowRetry()
        {
            m_CanRetry = true;
            SetProgress(0f);
            if (m_Info != null) m_Info.text = "加载失败，点击重试";
        }

        public void OnPointerClick(PointerEventData eventData)
        {
            if (!m_CanRetry) return;
            Global.gApp.gProcedureMgr.ChangeState(ProcedureDefine.MainScene);
        }

        public void SetProgress(float progress)
        {
            if (m_Slider != null)
            {
                m_Slider.value = progress;
            }
        }

        protected override void OnClose()
        {
        }
    }
}