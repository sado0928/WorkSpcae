using System;

namespace Game.Runtime.Hotfix
{
    // 按有效更新帧数触发回调，帧间隔不受单帧耗时影响。
    public class FrameTimerMgr : IUpdate
    {
        #region 字段与属性

        private int m_Guid = 0;
        private SafeMap<int, FrameTimer> m_SafeMap;

        #endregion

        #region 生命周期

        public FrameTimerMgr()
        {
            m_SafeMap = new SafeMap<int, FrameTimer>();
        }

        // 仅在 dt 大于 0 的更新帧推进计数。
        public void OnIUpdate(float dt)
        {
            if (dt > 0)
            {
                m_SafeMap.OnIUpdate(dt);
            }
        }

        #endregion

        #region 外部接口

        // 间隔单位为帧。次数小于等于 0 时循环，返回值用于取消。
        public int AddFrameTimer(int dtFrame, int callTimes, Action<float, bool> callBack)
        {
            int guid = GetNewGuid();
            FrameTimer timer = new FrameTimer(this, guid, dtFrame, callTimes, callBack);
            m_SafeMap.Add(guid, timer);
            return guid;
        }

        // 通过 AddFrameTimer 返回的 ID 移除帧计时器。
        public void RemoveTimer(int guid)
        {
            m_SafeMap.Remove(guid);
        }

        // 清空全部帧计时器，单个界面退出时只移除自己创建的计时器。
        public void ClearTimer()
        {
            m_SafeMap.OnDestroy();
        }

        #endregion

        #region 内部接口

        private int GetNewGuid()
        {
            m_Guid++;
            return m_Guid;
        }

        #endregion
    }
}
