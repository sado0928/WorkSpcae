using System;
using System.Collections.Generic;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    // UI 层级枚举
    public enum UILayer
    {
        Main = 0,      // 场景层 (主界面，HUD) - BaseOrder: 0
        Normal = 1,     // 普通层 (全屏界面，如背包、角色) - BaseOrder: 1000
        PopUp = 2,      // 弹窗层 (确认框，提示框) - BaseOrder: 2000
        Top = 3,        // 顶层 (新手引导) - BaseOrder: 3000
        System = 4      // 系统层 (Loading，断线重连，跑马灯) - BaseOrder: 4000
    }

    // UI 配置结构
    public class UIConfig
    {
        public string Path;                // 资源地址
        public UILayer Layer;              // 层级
        public ResTypeByScene ResTypeByScene;      // 资源归属场景
        public bool ClickMaskClose;        // 是否开启点击遮罩关闭
        public bool KeepCached;            // 是否保留 Prefab 资源，关闭时仍销毁实例
    }

    // UI 异步加载句柄
    // T 为 UIBase 的具体类型
    public class UIHandle<T> where T : UIBase
    {
        private List<Action<T>> m_Callbacks;
        private T m_Result;
        private bool m_IsDone;

        public UIHandle()
        {
            m_IsDone = false;
        }

        #region 外部接口

        // 每次注册的回调都执行一次，单个回调异常不影响其他订阅者。
        // 如果已经加载完成，会立即执行回调
        public void SetCallback(Action<T> callback)
        {
            if (callback == null) return;
            if (m_IsDone)
            {
                InvokeCallback(callback);
                return;
            }
            m_Callbacks ??= new List<Action<T>>(1);
            m_Callbacks.Add(callback);
        }

        #endregion

        #region 内部接口

        // 内部调用，标记加载完成。失败、取消或拦截均返回 null。
        public void Complete(T result)
        {
            if (m_IsDone) return;
            m_Result = result;
            m_IsDone = true;
            if (m_Callbacks == null) return;
            var callbacks = m_Callbacks;
            m_Callbacks = null;
            foreach (var callback in callbacks) InvokeCallback(callback);
        }

        private void InvokeCallback(Action<T> callback)
        {
            try
            {
                callback?.Invoke(m_Result);
            }
            catch (Exception e)
            {
                // 单个业务回调异常不能中断后续排队或关闭的请求。
                Debug.LogException(e);
            }
        }

        #endregion
    }

    // UI 数据对象基类
    public class UIDataBase {}

    // UI 定义文件
    public static class UIDefine
    {
        public const string LoadingUI = "LoadingUI";
        public const string MainUI = "MainUI";
        public const string HeadUI = "HeadUI";
        public const string BagUI = "BagUI";
        public const string HeroUI = "HeroUI";
        public const string LevelUI = "LevelUI";
        public const string HelpUI = "HelpUI";
        public const string SettingUI = "SettingUI";
        public const string ShopUI = "ShopUI";

        public static Dictionary<string, UIConfig> UIInfo = new Dictionary<string, UIConfig>()
        {
            {LoadingUI,new UIConfig(){Path ="Prefabs/UI/LoadingUI",Layer = UILayer.System, ResTypeByScene = ResTypeByScene.Global}},
            {MainUI,new UIConfig(){Path ="Prefabs/UI/MainUI",Layer = UILayer.Main, ResTypeByScene = ResTypeByScene.Global}},
            {HeadUI,new UIConfig(){Path ="Prefabs/UI/HeadUI",Layer = UILayer.Normal, ResTypeByScene = ResTypeByScene.Global}},
            {BagUI,new UIConfig(){Path ="Prefabs/UI/BagUI",Layer = UILayer.Normal, ResTypeByScene = ResTypeByScene.Global}},
            {HeroUI,new UIConfig(){Path ="Prefabs/UI/HeroUI",Layer = UILayer.Normal, ResTypeByScene = ResTypeByScene.Global}},
            {LevelUI,new UIConfig(){Path ="Prefabs/UI/LevelUI",Layer = UILayer.Normal, ResTypeByScene = ResTypeByScene.Global}},
            {HelpUI,new UIConfig(){Path ="Prefabs/UI/HelpUI",Layer = UILayer.Normal, ResTypeByScene = ResTypeByScene.Global}},
            {SettingUI,new UIConfig(){Path ="Prefabs/UI/SettingUI",Layer = UILayer.Normal, ResTypeByScene = ResTypeByScene.Global}},
            {ShopUI,new UIConfig(){Path ="Prefabs/UI/ShopUI",Layer = UILayer.Normal, ResTypeByScene = ResTypeByScene.Global}},
        };

        public static UIConfig GetUIConfig(string key)
        {
            if (UIInfo.TryGetValue(key,out UIConfig uiConfig))
            {
                return uiConfig;
            }
            return null;
        }

    }
}
