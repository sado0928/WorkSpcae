using System.Collections.Generic;
using Luban;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    public class CfgMgr
    {
        public Tables Tables { get;private set; }
        
        public CfgMgr()
        {
            Tables = new Tables(LoadByteBuf);
        }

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
        
        public T GetData<T>(string key) where T: class, ICfgAble
        {
            return Tables.AllData[key] as T;
        }
    }
}