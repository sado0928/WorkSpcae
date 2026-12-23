using System.Collections.Generic;
using Luban;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    // 按配置键读取 Luban 表数据，加载时只保留反序列化所需的字节。
    public class CfgMgr
    {
        #region 字段与属性

        public Tables Tables { get;private set; }

        #endregion

        #region 生命周期

        public CfgMgr()
        {
            Tables = new Tables(LoadByteBuf);
        }

        #endregion

        #region 外部接口

        // key 必须存在。返回指定类型的表数据，类型不匹配时返回 null。
        public T GetData<T>(string key) where T: class, ICfgAble
        {
            return Tables.AllData[key] as T;
        }

        #endregion

        #region 内部接口

        // 读取配置字节后立即释放 TextAsset，资源缺失时记录路径并返回 null。
        private ByteBuf LoadByteBuf(string file)
        {
            string path = $"Config/{file}";
            var asset = Global.gApp.gResMgr.LoadTextAsset(path,true);

            if (asset == null)
            {
                Global.LogError($"[ConfigMgr] Failed to load config file: {path}");
                return null;
            }

            // Luban 只需要字节数据，不长期持有 TextAsset。
            try
            {
                return new ByteBuf(asset.bytes);
            }
            finally
            {
                Global.gApp.gResMgr.ReleaseAsset(asset);
            }
        }

        #endregion
    }
}
