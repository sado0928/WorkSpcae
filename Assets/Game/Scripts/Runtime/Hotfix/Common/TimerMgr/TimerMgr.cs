using System;

namespace Game.Runtime.Hotfix
{
    // 以游戏时间为单位驱动计时器，支持按 ID 暂停和取消。
    public class TimerMgr:IUpdate
    {
        #region 字段与属性

        private int m_Guid = 0;
        private SafeMap<int,Timer> m_SafeMap;

        #endregion

        #region 生命周期

        public TimerMgr()
        {
            m_SafeMap = new SafeMap<int,Timer>();
        }

        // 只在游戏时间推进时更新计时器，暂停时不累计时间。
        public void OnIUpdate(float dt)
        {
            if (dt > 0)
            {
                m_SafeMap.OnIUpdate(dt);
            }
        }

        #endregion

        #region 外部接口

        // 间隔单位为秒，必须大于 0。次数小于等于 0 时循环，返回值用于取消。
        public int AddTimer(float dtTime, int callTimes, Action<float, bool> callBack)
        {
            int guid = GetNewGuid();
            Timer timer = new Timer(this, guid, dtTime, callTimes, callBack);
            m_SafeMap.Add(guid, timer);
            return guid;
        }

        // 通过 AddTimer 返回的 ID 移除计时器。
        public void RemoveTimer(int guid)
        {
            m_SafeMap.Remove(guid);
        }

        // 单独调整计时速度，设为 0 时暂停该计时器。
        public void SetTimerScale(int guid, float scale)
        {
            Timer timer = m_SafeMap[guid];
            if (timer != null)
            {
                timer.SetTimeScale(scale);
            }
        }

        // 根据注册 ID 查询计时器。
        public Timer GetTimer(int guid)
        {
            return m_SafeMap[guid];
        }

        // 清空全部计时器，单个界面退出时只移除自己创建的计时器。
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
