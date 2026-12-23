using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Game.Runtime.Hotfix
{
    public class ProcedureLoading : ProcedureBase
    {
        private bool m_Destroyed;
        private GameObject m_RetryButton;
        private float m_Progress;
        private bool m_IsSceneLoaded; // 场景加载完毕
        
        // 假进度参数
        private float m_FakeProgressSpeed = 1.0f; // 1秒走完假进度
        private float m_FakeProgressTarget = 0.98f;
        
        public override void OnEnter()
        {
            RemoveRetryButton();
            Debug.Log("[ProcedureLoading] Enter Loading...");
            m_Progress = 0f;
            m_IsSceneLoaded = false;
            
            Global.gApp.gDispatcherMgr.AddEventListener<bool>(EventDefine.LoadingFinish, OnLoadingFinish);
            
            // 1. 打开 Loading UI，并等待其加载完成
            Global.gApp.gUIMgr.OpenUIAsync<LoadingUI>(UIDefine.LoadingUI).SetCallback((ui) =>
            {
                // 遮罩加载失败时仍可继续切场景，应用销毁期间不再启动加载。
                if (m_Destroyed) return;
                // UI 加载完毕，进度设为 0
                if (ui != null) ui.ResetProgress();

                // 2. 等遮罩请求结束后再加载过渡场景，遮罩缺失时仍允许继续。
                Global.gApp.gResMgr.LoadSceneAsync(Config?.Path, ResTypeByScene.Global, success =>
                {
                    if (m_Destroyed) return;
                    // 过渡场景只用于卸载旧场景，失败时仍可直接加载目标。
                    if (!success) Debug.LogWarning("[ProcedureLoading] 跳过不可用的过渡场景。");
                    LoadTargetScene();
                });
            });
        }

        private void LoadTargetScene()
        {
            string targetKey = Global.gApp.gProcedureMgr.TargetProcedureKey;
            ProcedureConfig targetConfig = ProcedureDefine.GetProcedureConfig(targetKey);

            // 开始加载目标场景，配置失效与资源加载失败走同一个恢复入口。
            if (targetConfig == null)
            {
                Debug.LogError($"[ProcedureLoading] Target config not found for: {targetKey}");
                OnTargetLoaded(false);
                return;
            }
            Global.gApp.gResMgr.LoadSceneAsync(targetConfig.Path, targetConfig.ResTypeByScene, OnTargetLoaded);
        }

        private void OnTargetLoaded(bool success)
        {
            if (m_Destroyed) return;
            if (success)
            {
                m_IsSceneLoaded = true;
                return;
            }

            var app = Global.gApp;
            if (app.gProcedureMgr.TryReturnToMain())
            {
                LoadTargetScene();
                return;
            }

            OnLoadingFinish(false);
        }

        public override void OnUpdate(float dt)
        {
            if (Global.gApp.gProcedureMgr.TargetProcedureKey == null) return;
            // 1. 模拟假进度 (0 -> 0.98)
            if (m_Progress < m_FakeProgressTarget)
            {
                // 暂停游戏时也能完成场景切换。
                m_Progress += Time.unscaledDeltaTime / m_FakeProgressSpeed;
                if (m_Progress > m_FakeProgressTarget) m_Progress = m_FakeProgressTarget;
            }

            // 2. 如果目标场景已加载完，且假进度也跑完了，冲刺到 1.0
            if (m_IsSceneLoaded && m_Progress >= m_FakeProgressTarget)
            {
                m_Progress = 1.0f;
            }

            // 先更新进度，进入目标流程时可能立即关闭遮罩。
            LoadingUI loadingUI = Global.gApp.gUIMgr.GetUI<LoadingUI>(UIDefine.LoadingUI);
            if (loadingUI != null)
            {
                loadingUI.SetProgress(m_Progress);
            }
            if (m_Progress >= 1f) Global.gApp.gProcedureMgr.OnLoadingComplete();
        }
        
        private void OnLoadingFinish(bool isFinish)
        {
            if (m_Destroyed) return;
            var app = Global.gApp;
            app.gDispatcherMgr.RemoveEventListener<bool>(EventDefine.LoadingFinish, OnLoadingFinish);
            app.gProcedureMgr.FinishLoading(isFinish);
            if (isFinish)
            {
                // 目标场景和关键 UI 都已就绪，关闭 Loading UI。
                app.gUIMgr.CloseUI(UIDefine.LoadingUI);
                return;
            }

            // 主场景或主界面加载失败时保留遮罩，点击后重新进入主流程。
            var ui = app.gUIMgr.GetUI<LoadingUI>(UIDefine.LoadingUI);
            if (ui != null)
            {
                ui.ShowRetry();
                return;
            }

            // 两个 Prefab 都不可用时，直接在常驻 Canvas 上提供重试入口。
            ShowRetryButton();
        }

        private void ShowRetryButton()
        {
            if (m_RetryButton != null) return;
            var canvas = Global.gApp.gCanvas;
            m_RetryButton = new GameObject("RetryButton", typeof(RectTransform), typeof(TextMeshProUGUI), typeof(Button));
            m_RetryButton.layer = canvas.gameObject.layer;
            m_RetryButton.transform.SetParent(canvas.transform, false);
            var label = m_RetryButton.GetComponent<TextMeshProUGUI>();
            label.rectTransform.sizeDelta = new Vector2(500f, 150f);
            label.alignment = TextAlignmentOptions.Center;
            label.fontSize = 52f;
            // 使用默认字体也能显示的文字，不依赖热更字体资源。
            label.text = "Retry";
            var button = m_RetryButton.GetComponent<Button>();
            button.targetGraphic = label;
            button.onClick.AddListener(() => Global.gApp.gProcedureMgr.ChangeState(ProcedureDefine.MainScene));
        }

        private void RemoveRetryButton()
        {
            if (m_RetryButton == null) return;
            Object.Destroy(m_RetryButton);
            m_RetryButton = null;
        }

        public override void OnLeave()
        {
            
        }
        
        public override void OnDestroy()
        {
            m_Destroyed = true;
            RemoveRetryButton();
            Global.gApp.gDispatcherMgr.RemoveEventListener<bool>(EventDefine.LoadingFinish, OnLoadingFinish);
        }
    }
}