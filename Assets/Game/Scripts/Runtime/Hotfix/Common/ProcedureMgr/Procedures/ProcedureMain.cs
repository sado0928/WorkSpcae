using UnityEngine;

namespace Game.Runtime.Hotfix
{
    public class ProcedureMain : ProcedureBase
    {
        public override void OnEnter()
        {
            Global.gApp.gUIMgr.OpenUIAsync<MainUI>(UIDefine.MainUI).SetCallback(ui =>
            {
                // 失败或取消时也要结束遮罩并移除监听，避免影响下一次切场景。
                Global.gApp.gDispatcherMgr.Dispatch(EventDefine.LoadingFinish, ui != null);
                if (ui == null) return;
                Global.gApp.gAudioMgr.PlayBGM(AudioDefine.MainBgm,false);
            });
        }

        public override void OnUpdate(float dt)
        {
            // 业务逻辑
        }

        public override void OnLeave()
        {
            Global.gApp.gUIMgr.CloseAll();
            Global.gApp.gAudioMgr.StopBGM();
        }

        public override void OnDestroy()
        {
        }
    }
}