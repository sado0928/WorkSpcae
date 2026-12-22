using System;
using System.Collections.Generic;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    /// <summary>
    /// UI 层级枚举
    /// </summary>
    public enum UILayer
    {
        Main = 0,      // 场景层 (主界面，HUD) - BaseOrder: 0
        Normal = 1,     // 普通层 (全屏界面，如背包、角色) - BaseOrder: 1000
        PopUp = 2,      // 弹窗层 (确认框，提示框) - BaseOrder: 2000
        Top = 3,        // 顶层 (Loading，新手引导) - BaseOrder: 3000
        System = 4      // 系统层 (断线重连，跑马灯) - BaseOrder: 4000
    }

    /// <summary>
    /// UI 配置结构
    /// </summary>
    public class UIConfig
    {
        public string Path;                // 资源地址
        public UILayer Layer;              // 层级
        public ResTypeByScene ResTypeByScene;      // 资源归属场景
        public bool ClickMaskClose;        // 是否开启点击遮罩关闭
        public bool KeepCached;            // 是否保留 Prefab 资源，关闭时仍销毁实例
        
    }
    
    /// <summary>
    /// UI 异步加载句柄
    /// </summary>
    /// <typeparam name="T">UIBase 的具体类型</typeparam>
    public class UIHandle<T> where T : UIBase
    {
        private Action<T> m_OnComplete;
        private T m_Result;
        private bool m_IsDone;

        public UIHandle()
        {
            m_IsDone = false;
        }

        /// <summary>
        /// 设置加载完成后的回调
        /// 如果已经加载完成，会立即执行回调
        /// </summary>
        public void SetCallback(Action<T> callback)
        {
            if (m_IsDone)
            {
                InvokeCallback(callback);
                return;
            }
            m_OnComplete = callback;
        }

        /// <summary>
        /// 内部调用：标记加载完成。失败、取消或拦截均返回 null。
        /// </summary>
        public void Complete(T result)
        {
            if (m_IsDone) return;
            m_Result = result;
            m_IsDone = true;
            var callback = m_OnComplete;
            m_OnComplete = null;
            InvokeCallback(callback);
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
    }

    /// <summary>
    /// UI数据对象基类
    /// </summary>
    public class UIDataBase {}

    /// <summary>
    /// UI 定义文件
    /// </summary>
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

        #region 配置字典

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

        #endregion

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
