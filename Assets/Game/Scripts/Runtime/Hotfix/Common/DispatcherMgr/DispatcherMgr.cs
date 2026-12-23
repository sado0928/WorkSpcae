using System;
using System.Collections.Generic;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    // 事件管理类
    public class DispatcherMgr
    {
        #region 字段与属性

        // 使用 Dictionary 存储事件，Key 为 EventDefine，Value 为 MulticastDelegate
        private Dictionary<EventDefine, Delegate> m_HandlerDic = new Dictionary<EventDefine, Delegate>();

        #endregion

        #region 外部接口 - 注册监听

        // 同一事件的监听器必须使用相同的参数类型和顺序。
        public void AddEventListener(EventDefine eventType, Action listener)
        {
            OnListenerAdding(eventType, listener);
            m_HandlerDic[eventType] = (Action)m_HandlerDic[eventType] + listener;
        }

        public void AddEventListener<T1>(EventDefine eventType, Action<T1> listener)
        {
            OnListenerAdding(eventType, listener);
            m_HandlerDic[eventType] = (Action<T1>)m_HandlerDic[eventType] + listener;
        }

        public void AddEventListener<T1, T2>(EventDefine eventType, Action<T1, T2> listener)
        {
            OnListenerAdding(eventType, listener);
            m_HandlerDic[eventType] = (Action<T1, T2>)m_HandlerDic[eventType] + listener;
        }

        public void AddEventListener<T1, T2, T3>(EventDefine eventType, Action<T1, T2, T3> listener)
        {
            OnListenerAdding(eventType, listener);
            m_HandlerDic[eventType] = (Action<T1, T2, T3>)m_HandlerDic[eventType] + listener;
        }

        #endregion

        #region 外部接口 - 移除监听

        // 使用注册时的委托解除监听，最后一个监听移除后清理事件记录。
        public void RemoveEventListener(EventDefine eventType, Action listener)
        {
            OnListenerRemoving(eventType, listener);
        }

        public void RemoveEventListener<T1>(EventDefine eventType, Action<T1> listener)
        {
            OnListenerRemoving(eventType, listener);
        }

        public void RemoveEventListener<T1, T2>(EventDefine eventType, Action<T1, T2> listener)
        {
            OnListenerRemoving(eventType, listener);
        }

        public void RemoveEventListener<T1, T2, T3>(EventDefine eventType, Action<T1, T2, T3> listener)
        {
            OnListenerRemoving(eventType, listener);
        }

        #endregion

        #region 外部接口 - 分发与清理

        // 按注册顺序通知监听者，分发期间的增删从下一次分发生效。
        public void Dispatch(EventDefine eventType)
        {
            if (m_HandlerDic.TryGetValue(eventType, out Delegate d))
            {
                if (d == null) return;

                // 获取调用列表（快照），防止回调中修改导致异常
                Delegate[] invocationList = d.GetInvocationList();

                // 正序遍历，符合先注册先执行的直觉
                for (int i = 0; i < invocationList.Length; i++)
                {
                    try
                    {
                        (invocationList[i] as Action)?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"事件 {eventType} 回调报错: {ex}");
                    }
                }
            }
        }

        public void Dispatch<T1>(EventDefine eventType, T1 arg1)
        {
            if (m_HandlerDic.TryGetValue(eventType, out Delegate d))
            {
                if (d == null) return;

                Delegate[] invocationList = d.GetInvocationList();
                for (int i = 0; i < invocationList.Length; i++)
                {
                    try
                    {
                        (invocationList[i] as Action<T1>)?.Invoke(arg1);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"事件 {eventType} 回调报错: {ex}");
                    }
                }
            }
        }

        public void Dispatch<T1, T2>(EventDefine eventType, T1 arg1, T2 arg2)
        {
            if (m_HandlerDic.TryGetValue(eventType, out Delegate d))
            {
                if (d == null) return;

                Delegate[] invocationList = d.GetInvocationList();
                for (int i = 0; i < invocationList.Length; i++)
                {
                    try
                    {
                        (invocationList[i] as Action<T1, T2>)?.Invoke(arg1, arg2);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"事件 {eventType} 回调报错: {ex}");
                    }
                }
            }
        }

        public void Dispatch<T1, T2, T3>(EventDefine eventType, T1 arg1, T2 arg2, T3 arg3)
        {
            if (m_HandlerDic.TryGetValue(eventType, out Delegate d))
            {
                if (d == null) return;

                Delegate[] invocationList = d.GetInvocationList();
                for (int i = 0; i < invocationList.Length; i++)
                {
                    try
                    {
                        (invocationList[i] as Action<T1, T2, T3>)?.Invoke(arg1, arg2, arg3);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"事件 {eventType} 回调报错: {ex}");
                    }
                }
            }
        }

        // 清空所有事件的监听器，局部退出请使用 RemoveEventListener。
        public void ClearAll()
        {
            m_HandlerDic.Clear();
        }

        #endregion

        #region 内部接口

        // 统一的添加前检查逻辑
        private void OnListenerAdding(EventDefine eventType, Delegate listener)
        {
            if (!m_HandlerDic.ContainsKey(eventType))
            {
                m_HandlerDic[eventType] = null;
            }

            Delegate d = m_HandlerDic[eventType];
            if (d != null && d.GetType() != listener.GetType())
            {
                throw new Exception($"尝试为事件 {eventType} 添加不同类型的监听器。当前: {d.GetType().Name}, 添加: {listener.GetType().Name}");
            }
        }

        // 统一的移除逻辑
        private void OnListenerRemoving(EventDefine eventType, Delegate listener)
        {
            if (m_HandlerDic.TryGetValue(eventType, out Delegate d))
            {
                if (d != null)
                {
                    // 移除委托
                    d = Delegate.Remove(d, listener);

                    if (d == null)
                    {
                        m_HandlerDic.Remove(eventType);
                    }
                    else
                    {
                        m_HandlerDic[eventType] = d;
                    }
                }
            }
        }

        #endregion
    }
}
