using UnityEngine;

namespace Game.Runtime.Hotfix
{
    public class ProcedureMain : ProcedureBase
    {
        public override void OnEnter()
        {
            Global.gApp.gUIMgr.OpenEntryUIAsync<MainUI>(UIDefine.MainUI).SetCallback(ui =>
            {
                // 主界面就绪后关闭遮罩，加载失败或取消时提供重试入口。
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