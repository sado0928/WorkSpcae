using System.Linq;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace Game.Runtime.Hotfix
{
    // 加载和释放瓦片素材，将逻辑网格绘制到场景的 Tilemap。
    public class TileMapMgr
    {
        #region 字段与属性

        public MapObjectType[,] m_Grid;
        public int m_Width { get;private set; }
        public int m_Height { get;private set; }

        public Tilemap m_TileMap { get; set; }

        private TileBase[] m_BlobTiles = new TileBase[47];

        #endregion

        #region 生命周期

        public TileMapMgr()
        {

        }

        #endregion

        #region 外部接口

        // 初始化 Blob 47 瓦片素材 (从 ResMgr 加载)
        public void InitBlobTiles(string startAssetPath)
        {
            if (m_TileMap == null)
            {
                var go = GameObject.Find("Tilemap");
                if (go != null)
                {
                    m_TileMap = go.GetComponent<Tilemap>();
                }
            }

            ReleaseTiles();
            for (int i = 0; i < 47; i++)
            {
                string path = $"{startAssetPath}_{i}";
                Tile tile = Global.gApp.gResMgr.LoadAsset<Tile>(path, ResType.Asset);

                if (tile != null)
                {
                    m_BlobTiles[i] = tile;
                }
                else
                {
                    Debug.LogError($"[TileMapMgr] 瓦片资源加载失败: {path}");
                }
            }
        }

        // 移除本模块绘制的瓦片并归还每一份加载引用。
        public void ReleaseTiles()
        {
            // 只解除本模块持有的瓦片，不清空地图中其他来源的内容。
            if (m_TileMap != null)
            {
                foreach (var tile in m_BlobTiles)
                {
                    if (tile != null && m_TileMap.ContainsTile(tile)) m_TileMap.SwapTile(tile, null);
                }
            }
            for (int i = 0; i < m_BlobTiles.Length; i++)
            {
                Global.gApp.gResMgr.ReleaseAsset(m_BlobTiles[i]);
                m_BlobTiles[i] = null;
            }
        }

        // 关联渲染：根据 RandomMapMgr 的数据渲染指定区域
        public void RenderRandomMap(int startX, int startY, int width, int height)
        {
            var randomMgr = Global.gApp.gRandomMapMgr;
            if (randomMgr == null)
            {
                Debug.LogError("[TileMapMgr] RandomMapMgr 为空，无法渲染");
                return;
            }
            if (m_TileMap == null)
            {
                Debug.LogError("[TileMapMgr] m_TileMap 尚未绑定，渲染中止。请先调用 BindFromScene 或手动赋值。");
                return;
            }

            Debug.Log($"[TileMapMgr] 开始渲染随机地图区域: ({startX},{startY}) Size: {width}x{height}");

            for (int y = startY; y < startY + height; y++)
            {
                for (int x = startX; x < startX + width; x++)
                {
                    int blobIdx = randomMgr.GetTileIndex(x, y);
                    if (blobIdx == -1)
                    {
                        m_TileMap.SetTile(new Vector3Int(x, y, 0), m_BlobTiles[8]);
                    }
                    else
                    {
                        m_TileMap.SetTile(new Vector3Int(x, y, 0), m_BlobTiles[blobIdx]);
                    }
                }
            }
        }

        // 按当前网格渲染整张地图，依赖 GetTileByType 的映射。
        public void RenderMap()
        {
            if (m_TileMap == null) return;
            for (int y = 0; y < m_Height; y++)
            for (int x = 0; x < m_Width; x++)
            {
                var type = m_Grid[x, y];
                TileBase tile = GetTileByType(type);
                m_TileMap.SetTile(new Vector3Int(x, y, 0), tile);
            }
        }

        // 从 Tiled 的 ObjectLayer 读取网格数据，暂未接入正式流程。
        public void LoadFromJson(string json)
        {
            var tiledData = JsonUtility.FromJson<TiledMapData>(json);
            m_Width = tiledData.width;
            m_Height = tiledData.height;
            m_Grid = new MapObjectType[m_Width, m_Height];

            TiledLayerData layer = tiledData.layers.First(x => x.name == "ObjectLayer");

            for (int y = 0; y < m_Height; y++)
            for (int x = 0; x < m_Width; x++)
            {
                int index = layer.data[y * m_Width + x];
                m_Grid[x, y] = (MapObjectType)index;
            }
        }

        // 将格子坐标转换为世界坐标，未绑定地图时返回零向量。
        public Vector3 GetWorldPos(int x, int y)
        {
            if (m_TileMap == null) return Vector3.zero;
            Vector3Int cellPos = new Vector3Int(x, y, 0);
            return m_TileMap.CellToWorld(cellPos);
        }

        // 将世界坐标转换为二维格子坐标，未绑定地图时返回零坐标。
        public Vector2Int GetCellPos(Vector3 worldPos)
        {
            if (m_TileMap == null) return Vector2Int.zero;
            Vector3Int cellPos = m_TileMap.WorldToCell(worldPos);
            return new Vector2Int(cellPos.x, cellPos.y);
        }

        #endregion

        #region 内部接口

        // 预留类型到瓦片的映射，当前返回 null。
        private TileBase GetTileByType(MapObjectType type)
        {
            return type switch
            {
                _ => null
            };
        }

        #endregion
    }
}
