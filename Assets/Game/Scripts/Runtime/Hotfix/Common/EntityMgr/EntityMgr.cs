using System.Collections.Generic;
using UnityEngine;

namespace Game.Runtime.Hotfix
{
    // 实体管理器 (Common)
    // 负责所有实体 (Hero, Monster) 的生命周期管理与逻辑同步。
    public class EntityMgr : IUpdate
    {
        #region 字段与属性

        private List<EffectHandle<EffectBase>> m_ActiveHandles = new List<EffectHandle<EffectBase>>();
        public Transform m_EntityRoot { get; private set; }
        public Dictionary<long, EntityBase> m_EntityDic { get; private set; } = new Dictionary<long, EntityBase>();
        public SafeList<EntityBase> m_EntityList { get; private set; } = new SafeList<EntityBase>();

        #endregion

        #region 生命周期

        public EntityMgr()
        {
            m_EntityRoot = new GameObject("EntityRoot").transform;
            Object.DontDestroyOnLoad(m_EntityRoot.gameObject);
        }

        // 归还仍然活跃的实体，再销毁实体根节点。
        public void OnDestroy()
        {
            var list = new List<EntityBase>(m_EntityList.RawList);
            foreach (var h in list) Dispose(h);
            m_EntityList.Clear();
            m_EntityDic.Clear();
            if (m_EntityRoot != null) Global.gApp.gResMgr.Destroy(m_EntityRoot.gameObject);
        }

        // 驱动当前活跃实体，遍历期间的增删由 SafeList 处理。
        public void OnIUpdate(float dt)
        {
            m_EntityList.OnIUpdate(dt);
        }

        #endregion

        #region 外部接口

        // 按资源地址和实体类型创建实例，省略 parent 时挂到实体根节点。
        // 成功后登记实体并开始逐帧更新。加载失败回调 null，使用结束后调用 Dispose。
        public EntityHandle<T> CreateEntity<T>(string assetPath,EntityType type,Transform parent = null) where T : EntityBase
        {

            EntityHandle<T> handle = new EntityHandle<T>();
            Global.gApp.gPoolMgr.Spawn<T>(assetPath).SetCallback((entityBase) =>
            {
                if (entityBase == null)
                {
                    handle.Complete(null);
                    return;
                }
                long sInstanceID = entityBase.GetInstanceID();
                // 实体节点
                entityBase.transform.SetParent(parent ?? m_EntityRoot, false);
                entityBase.SetEntityId(sInstanceID);
                entityBase.SetEntityType(type);
                m_EntityDic.Add(sInstanceID,entityBase);
                m_EntityList.Add(entityBase);
                handle.Complete(entityBase);
            });

            return handle;
        }

        // 将实体交还对象池，移除记录由回池回调统一处理。
        public void Dispose(EntityBase entity)
        {
            if (entity == null) return;
            Global.gApp.gPoolMgr.Despawn(entity.gameObject);
        }

        #endregion

        #region 内部接口

        // 由对象池触发，同时移除 ID 索引和逐帧更新记录。
        public void OnDespawn(EntityBase entity)
        {
            if (entity == null) return;
            m_EntityList.Remove(entity);
            m_EntityDic.Remove(entity.m_EntityId);
        }

        #endregion
    }
}
