using LZ.WarGameCommon;
using LZ.WarGameMap.Runtime.Enums;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unity.Mathematics;
using UnityEngine;

namespace LZ.WarGameMap.Runtime
{
    using GetSimplifierCall = Func<int, int, int, int, int, TerrainSimplifier>;

    // TODO : 思考是否还有划分两种生成方式的必要性
    [Obsolete]
    public enum TerMeshGenMethod
    {
        TIFHeight,
        HexData,
    }

    /// <summary>
    /// 此类用于构建地形Mesh，基于高度图应用到 MeshRender 上
    /// </summary>
    public class TerrainConstructor : MonoBehaviour
    {

        [SerializeField] Transform originPoint;
        [SerializeField] Transform heightClusterParent;
        [SerializeField] Transform riverMeshParent;
        [SerializeField] Transform signParent;

        // Cluster and tile setting
        public int terrainWidth;
        public int terrainHeight;

        public MapRuntimeSetting mapSet;
        public TerrainSettingSO terSet;

        public Material terMaterial;

        public bool IsInit = false;
        private int previewLODLevel = -1;

        public bool IsGen = false;
        // NOTE : Should change to private

        // Cluster list
        private TDList<TerrainCluster> clusterList;
        public TDList<TerrainCluster> ClusterList { get {
                if (clusterList == null) {
                    // TODO ; 要自动构建吗？
                }
                return clusterList; 
            }
        }

        // Height data
        private HeightDataManager heightDataManager;

        private RiverDataManager riverDataManager;

        #region Init terrain cons

        public void SetMapPrefab(Transform originPoint, Transform heightClusterParent, Transform riverMeshParent) {
            this.originPoint = originPoint;
            this.heightClusterParent = heightClusterParent;
            this.riverMeshParent = riverMeshParent;
        }

        public void InitTerrainCons(MapRuntimeSetting mapSet, TerrainSettingSO terSet, HexSettingSO hexSetting, List<HeightDataModel> heightDataModels, 
            HexMapSO rawHexMapSO, Material mat, MapRiverData mapRiverData) {
            previewLODLevel = -1;
            heightDataManager = new HeightDataManager();
            heightDataManager.InitHeightDataManager(heightDataModels, terSet, hexSetting, rawHexMapSO);
            //heightDataManager.InitHexSet(hexSetting, rawHexMapSO);

            riverDataManager = new RiverDataManager(mapRiverData, terSet.riverDownOffset, terSet.tileSize, terSet.clusterSize, terSet.terrainSize, riverMeshParent);

            this.mapSet = mapSet;
            this.terSet = terSet;
            this.terMaterial = mat;

            // 地图分块
            // TerrainCluster，cluster 对应单独的一个高度图 tif 文件
            // TerrainCluster 分为多个 TerrainTile，每个 Tile 拥有多个 LOD 层级的 mesh
            terrainWidth = terSet.terrainSize.x + 1;
            terrainHeight = terSet.terrainSize.z + 1;

            // clusterList 进行懒初始化，一次性分配太多内存会炸
            clusterList = new TDList<TerrainCluster>(terrainWidth, terrainHeight);
            IsInit = true;
            Debug.Log(string.Format($"successfully init terrain constructor!  create {terrainWidth}*{terrainHeight}"));
        }

        #region Map Bounds

        public Rect GetMapBoundsXZ()
        {
            bool hasValidSize = terrainWidth > 0 && terrainHeight > 0;
            if (!IsInit || terSet == null || !hasValidSize)
            {
                throw new InvalidOperationException("Terrain bounds are not initialized.");
            }

            int clusterSize = terSet.clusterSize;
            if (clusterSize <= 0)
            {
                throw new InvalidOperationException("Terrain cluster size must be positive.");
            }

            float mapWidth = terrainWidth * (float)clusterSize;
            float mapHeight = terrainHeight * (float)clusterSize;
            Rect mapBoundsXZ = new Rect(0f, 0f, mapWidth, mapHeight);
            return mapBoundsXZ;
        }

        #endregion

        public void ClearClusterObj()
        {
            terrainWidth = 0;
            terrainHeight = 0;

            if (clusterList != null)
            {
                foreach (var cluster in clusterList)
                {
                    cluster.Dispose();
                }
            }

            heightClusterParent.ClearObjChildren();

            if (riverDataManager != null)
            {
                riverDataManager.Dispose();
                riverDataManager = null;
            }
            riverMeshParent.ClearObjChildren();

            clusterList = null;
            IsInit = false;    // clear 之后回归未初始化状态
            IsGen = false;
        }

        private void OnDestroy()
        {
            if (riverDataManager != null)
            {
                riverDataManager.Dispose();
            }
        }

        #endregion

        #region Build Terrain

        [Obsolete("现在应该分阶段地在外部调用各个步骤进行生成，逻辑放到了 TerrainGenTask 里头")]
        public void BuildCluster(int i, int j, bool shouldGenRiver, bool shouldGenLODBySimplify, int timerID)
        {
            if (i < 0 || i >= terrainHeight || j < 0 || j >= terrainWidth)
            {
                Debug.LogError($"wrong index : {i}, {j}");
                return;
            }

            int longitude = this.terSet.startLL.x + i;
            int latitude = this.terSet.startLL.y + j;
            if (!clusterList[i, j].IsInited)
            {
                GameObject clusterGo = CreateTerrainCluster(i, j);
                //clusterList[i, j].InitTerrainCluster_Static(i, j, longitude, latitude, terSet, heightDataManager, clusterGo, terMaterial, shouldGenLODBySimplify);

                //ProgressManager.GetInstance().ProgressGoChildNextTask(timerID);

                if (shouldGenRiver)
                {
                    riverDataManager.BuildRiverData(i, j);
                    clusterList[i, j].ApplyRiverEffect(heightDataManager, riverDataManager);
                }

                //ProgressManager.GetInstance().ProgressGoChildNextTask(timerID);

                if (shouldGenLODBySimplify)
                {
                    clusterList[i, j].ExeTerrainSimplify_MT();
                }
            }

            //ProgressManager.GetInstance().ProgressGoNextTask(timerID);
            Debug.Log($"handle cluster successfully, use heightData : {longitude}, {latitude}");
        }

        // _TerMesh : 标准的 TerMesh 工作流，通过减面算法生成所有LOD的 Mesh，生成的资产保存后可直接用于 Runtime
        public async Task BuildCluster_TerMesh(int i, int j, CancellationToken token)
        {
            InitCluster(i, j);
            Action<CancellationToken> exeGenTerMesh = (cancelToken) =>
            {
                clusterList[i, j].SetMeshData(heightDataManager);
            };

            await ThreadManager.GetInstance().RunTaskAsync(exeGenTerMesh, null, token);
        }

        public async Task BuildCluster_OnlyLOD(int i, int j, int lodLevel, CancellationToken token)
        {
            InitCluster(i, j);
            TerrainCluster cluster = clusterList[i, j];
            await SetMeshData_ByLOD(cluster, lodLevel, token, null);
        }

        public void BuildCluster_OnlyMaxLOD(int i, int j)
        {
            InitCluster(i, j);
            clusterList[i, j].SetMeshData_OnlyMaxLOD(heightDataManager);
            BuildOriginMeshWrapper(i, j);
        }

        private void InitCluster(int i, int j)
        {
            CheckClusterIdxValid(i, j);
            int longitude = this.terSet.startLL.x + i;
            int latitude = this.terSet.startLL.y + j;
            GameObject clusterGo = CreateTerrainCluster(i, j);
            clusterList[i, j].InitTerrainCluster_Static(i, j, longitude, latitude, terSet, clusterGo, terMaterial);
        }

        public void BuildCluster_Flat(int longitude, int latitude, int lodLevel, float height)
        {
            int x = longitude - terSet.startLL.x;
            int y = latitude - terSet.startLL.y;
            CheckClusterIdxValid(x, y);
            if (lodLevel < 0 || lodLevel >= terSet.LODLevel)
            {
                throw new ArgumentOutOfRangeException(nameof(lodLevel));
            }
            TerrainCluster cluster = clusterList[x, y];
            if (!cluster.IsInited)
            {
                GameObject clusterObject = CreateTerrainCluster(x, y);
                cluster.InitTerrainCluster_Static(x, y, longitude, latitude, terSet, clusterObject, terMaterial);
            }
            foreach (TerrainTile tile in cluster.TileList)
            {
                tile.SetMeshData_Flat(lodLevel, terSet, height);
                tile.GetLODMeshes()[lodLevel].BuildOriginMesh();
            }
            cluster.SetLODLoaded();
        }

        public async Task BuildCluster_River(int i, int j, CancellationToken token)
        {
            CheckClusterIdxValid(i, j);
            CheckClusterLoaded(i, j);
            
            Action<CancellationToken> exeSimplify = (cancelToken) =>
            {
                riverDataManager.BuildRiverData(i, j);
                clusterList[i, j].ApplyRiverEffect(heightDataManager, riverDataManager);
            };
            await ThreadManager.GetInstance().RunTaskAsync(exeSimplify, null, token);

            riverDataManager.BuildRiverMesh(i ,j);
        }

        public void BuildOriginMeshWrapper(int i, int j)
        {
            CheckClusterLoaded(i, j);
            clusterList[i, j].BuildOriginMeshWrapper();
        }

        public void BuildOriginMesh(int i, int j)
        {
            CheckClusterLoaded(i, j);
            clusterList[i, j].BuildOriginMesh();
        }

        public async Task ExeSimplify_MT(int i, int j, GetSimplifierCall getSimplifierCall, CancellationToken token)
        {
            CheckClusterIdxValid(i, j);
            CheckClusterLoaded(i, j);

            await clusterList[i, j].ExeSimplify_MT(getSimplifierCall, token);
        }

        public void ExeSimplify(int i, int j, int tileIdxX, int tileIdxY, float simplifyTarget)
        {
            if (i < 0 || i >= terrainHeight || j < 0 || j >= terrainWidth)
            {
                Debug.LogError($"wrong index : {i}, {j}");
                return;
            }

            if (!clusterList[i, j].IsInited)
            {
                Debug.LogError($"cluster not valid, index : {i}, {j}");
                return;
            }

            TerrainSimplifier terrainSimplifier = new TerrainSimplifier();
            clusterList[i, j].ExeTerrainSimplify(tileIdxX, tileIdxY, terrainSimplifier, simplifyTarget);

            Debug.Log($"simplify over, cluster idx : {i}, {j}, target : {simplifyTarget}");
        }

        public int GetClusterCurVertNum(int i, int j)
        {
            return clusterList[i, j].GetClusterCurVertNum();
        }

        public int GetTargetSimplifyVertNum(int i, int j)
        {
            return clusterList[i, j].GetTargetSimplifyVertNum();
        }


        public void BuildCluster_Normal(int i, int j, Texture2D normalTex)
        {
            CheckClusterLoaded(i, j);

            clusterList[i, j].SampleMeshNormal(normalTex);
            Debug.Log("build mesh normal successfully!");
        }

        private void CheckClusterIdxValid(int i, int j)
        {
            bool invalidX = i < 0 || i >= terrainWidth;
            bool invalidY = j < 0 || j >= terrainHeight;
            if (invalidX || invalidY)
            {
                throw new Exception($"wrong terrain cluster index : {i}, {j}");
            }
        }

        private void CheckClusterLoaded(int i, int j)
        {
            if (!clusterList[i, j].IsInited)
            {
                throw new Exception($"you should firstly build the cluster : {i}, {j}");
            }
        }

        private GameObject CreateTerrainCluster(int idxX, int idxY)
        {
            GameObject go = new GameObject();
            go.transform.parent = heightClusterParent;
            go.name = string.Format("heightCluster_{0}_{1}", idxX, idxY);
            return go;
        }

        // Notify that build is over, now can use terrain data
        public void SetTerrainGened()
        {
            IsGen = true;
        }

        #endregion

        #region 序列化/反序列化 terrain mesh 数据

        public void WriteClusterLOD(BinaryWriter writer, TerrainCluster cluster, int lodLevel)
        {
            // 写入 terset 到 writer 里面
            terSet.GetTerrainSetting().WriteToBinary(writer);
            writer.Write(1);
            cluster.WriteToBinary(writer);
            writer.Write(lodLevel);
            writer.Write(cluster.TileList.Count);
            // 写入数据量大小
            foreach (TerrainTile tile in cluster.TileList)
            {
                TerrainMeshData data = tile.GetLODMeshes()[lodLevel];
                int tileBytes = checked(tile.GetBinarySize() + data.GetBinarySize());
                writer.Write(tileBytes);
            }
            // 写入所有 tile 的某个 lod mesh 到 writer
            foreach (TerrainTile tile in cluster.TileList)
            {
                tile.WriteToBinary(writer, lodLevel);
                tile.GetLODMeshes()[lodLevel].WriteToBinary(writer);
            }
        }

        // 读取 cluster head 数据
        private TerrainCluster ReadClusterLODHeader(BinaryReader reader, out int lodLevel)
        {
            TerrainSetting storedSetting = new TerrainSetting();
            storedSetting.ReadFromBinary(reader);
            TerrainSetting expectedSetting = terSet.GetTerrainSetting();
            if (storedSetting != expectedSetting)
            {
                throw new InvalidDataException("Cluster settings do not match the current terrain.");
            }
            // 读取 cluster 数量
            int clusterCount = reader.ReadInt32();
            if (clusterCount != 1)
            {
                throw new InvalidDataException("Expected one cluster per LOD file.");
            }
            TerrainCluster storedCluster = new TerrainCluster();
            storedCluster.ReadFromBinary(reader);
            lodLevel = reader.ReadInt32();
            bool validLod = lodLevel >= 0 && lodLevel < terSet.LODLevel;
            if (!validLod)
            {
                throw new InvalidDataException("Invalid persisted LOD level.");
            }
            return storedCluster;
        }

        // 读取 cluster lod tile 数据
        private void ReadClusterLODTiles(BinaryReader reader, TerrainCluster cluster, int lodLevel)
        {
            int tileCount = reader.ReadInt32();
            if (tileCount != cluster.TileList.Count)
            {
                throw new InvalidDataException("Tile count does not match the cluster.");
            }
            // 先拿到 每个 tile 的 size，设置偏移
            int[] sizes = new int[tileCount];
            long totalBytes = 0;
            for (int i = 0; i < tileCount; i++)
            {
                int size = reader.ReadInt32();
                if (size <= 0)
                {
                    throw new InvalidDataException("Invalid tile byte length.");
                }
                sizes[i] = size;
                totalBytes += size;
            }
            long remainingBytes = reader.BaseStream.Length - reader.BaseStream.Position;
            if (totalBytes != remainingBytes)
            {
                throw new InvalidDataException("LOD payload size mismatch.");
            }
            int tileIndex = 0;
            // 读取所有 tile 的数据
            foreach (TerrainTile tile in cluster.TileList)
            {
                long tileEnd = reader.BaseStream.Position + sizes[tileIndex];
                int expectedX = tile.tileIdxX;
                int expectedY = tile.tileIdxY;
                tile.ReadFromBinary(reader);
                bool matchingTile = tile.tileIdxX == expectedX && tile.tileIdxY == expectedY;
                bool matchingCoordinate = tile.longitude == cluster.longitude && tile.latitude == cluster.latitude;
                if (!matchingTile || !matchingCoordinate)
                {
                    throw new InvalidDataException("Tile identity does not match the cluster.");
                }
                TerrainMeshData data = new TerrainMeshData();
                data.SetTileIdentity(expectedX, expectedY, lodLevel);
                data.ReadFromBinary(reader, tileEnd);
                tile.SetLODData(lodLevel, data);
                tileIndex++;
            }
            cluster.SetLODLoaded();
        }

        // 对外接口：调用它来加载某个地块
        public void LoadPersistedCluster(BinaryReader reader, int longitude, int latitude, int expectedLod)
        {
            TerrainCluster stored = ReadClusterLODHeader(reader, out int lodLevel);
            bool matchingFile = stored.longitude == longitude && stored.latitude == latitude && lodLevel == expectedLod;
            if (!matchingFile)
            {
                throw new InvalidDataException("Cluster file identity does not match its name.");
            }
            int x = longitude - terSet.startLL.x;
            int y = latitude - terSet.startLL.y;
            CheckClusterIdxValid(x, y);
            bool matchingIndex = stored.idxX == x && stored.idxY == y;
            if (!matchingIndex)
            {
                throw new InvalidDataException("Cluster index does not match the terrain origin.");
            }
            TerrainCluster cluster = clusterList[x, y];
            try
            {
                if (!cluster.IsInited)
                {
                    GameObject clusterObject = CreateTerrainCluster(x, y);
                    cluster.InitTerrainCluster_Static(x, y, longitude, latitude, terSet, clusterObject, terMaterial);
                }
                ReadClusterLODTiles(reader, cluster, lodLevel);
                foreach (TerrainTile tile in cluster.TileList)
                {
                    tile.GetLODMeshes()[lodLevel].BuildOriginMesh();
                }
            }
            catch
            {
                cluster.Dispose();
                if (cluster.clusterGo != null)
                {
#if UNITY_EDITOR
                    UnityEngine.Object.DestroyImmediate(cluster.clusterGo);
#else
                    UnityEngine.Object.Destroy(cluster.clusterGo);
#endif
                }
                clusterList[x, y] = new TerrainCluster();
                throw;
            }
            IsGen = true;
        }

        public async Task ExportClusterByBinary(int longitude, int latitude, int lodLevel)
        {
            TerrainLoader loader = new TerrainLoader();
            byte[] bytes = await loader.ReadClusterBytesAsync(longitude, latitude, lodLevel);
            using (MemoryStream stream = new MemoryStream(bytes, false))
            using (BinaryReader reader = new BinaryReader(stream))
            {
                LoadPersistedCluster(reader, longitude, latitude, lodLevel);
            }
        }

        public TerrainCluster CreateClusterData(int longitude, int latitude)
        {
            int x = longitude - terSet.startLL.x;
            int y = latitude - terSet.startLL.y;
            TerrainCluster cluster = new TerrainCluster();
            cluster.InitTerrainClusterData(x, y, longitude, latitude, terSet);
            return cluster;
        }

        public async Task SetMeshData_ByLOD(TerrainCluster cluster, int lodLevel, CancellationToken token, Action<int> reportProgress)
        {
            int completedTiles = 0;
            foreach (TerrainTile tile in cluster.TileList)
            {
                if (reportProgress != null)
                {
                    reportProgress(completedTiles);
                }
                token.ThrowIfCancellationRequested();
                tile.SetMeshData_ByLOD(lodLevel, terSet, heightDataManager);
                completedTiles++;
                if (reportProgress != null)
                {
                    reportProgress(completedTiles);
                }
                await Task.Yield();
            }
        }   

        // 这个方法仅设置lod 0 的数据
        public void SetMeshData_LOD0ToAll(BinaryReader reader, int longitude, int latitude)
        {
            LoadPersistedCluster(reader, longitude, latitude, 0);
            int x = longitude - terSet.startLL.x;
            int y = latitude - terSet.startLL.y;
            TerrainCluster cluster = clusterList[x, y];
            foreach (TerrainTile tile in cluster.TileList)
            {
                tile.SetMeshData_LOD0ToAll();
            }
        }

        // 初始化
        public void InitTerrainData(TerrainSettingSO setting, List<HeightDataModel> models)
        {
            terSet = setting;
            heightDataManager = new HeightDataManager();
            heightDataManager.InitHeightDataManager(models, setting, null, null);
        }
        // 初始化
        public void InitTerrainPreview(MapRuntimeSetting mapSetting, TerrainSettingSO setting, Material material, int lodLevel)
        {
            ClearClusterObj();
            mapSet = mapSetting;
            terSet = setting;
            terMaterial = material;
            heightDataManager = null;
            terrainWidth = setting.terrainSize.x + 1;
            terrainHeight = setting.terrainSize.z + 1;
            clusterList = new TDList<TerrainCluster>(terrainWidth, terrainHeight);
            previewLODLevel = lodLevel;
            IsInit = true;
        }

        #endregion

        #region Runtime Updating

        public Vector3Int preCameraIdx = new Vector3Int(-100, 0, -100);   // NOTE : x z is idx, y is the curLODLevel

        public HashSet<Vector2Int> preClusterIdxSet = new HashSet<Vector2Int>();

        // Legacy editor entry; gameplay supplies the CameraController view explicitly.
        public void UpdateTerrain()
        {
            if (!IsInit || !IsGen || clusterList == null)
            {
                return;
            }
            if (previewLODLevel >= 0 || !mapSet.UseAOI)
            {
                UpdateTerrain(Vector3.zero, Vector3.zero);
                return;
            }

            Camera camera = Camera.main;
            if (camera == null)
            {
                return;
            }
            Vector3 cameraPosition = camera.transform.position;
            UpdateTerrain(cameraPosition, cameraPosition);
        }

        public void UpdateTerrain(Vector3 focusPoint, Vector3 cameraPosition)
        {
            if (!IsInit || !IsGen || clusterList == null)
            {
                return;
            }
            if (terSet.LODLevel <= 0 || terSet.clusterSize <= 0)
            {
                throw new InvalidOperationException("Terrain LOD count and cluster size must be positive.");
            }
            if (previewLODLevel >= 0)
            {
                foreach (TerrainCluster cluster in clusterList)
                {
                    if (cluster.IsLoaded)
                    {
                        UpdateTerrain_LODHeight(previewLODLevel, cluster);
                    }
                }
                return;
            }
            if (!mapSet.UseAOI)
            {
                ShowAllTerrain();
                return;
            }
            if (mapSet.MeshFadeDistance <= 0f)
            {
                throw new InvalidOperationException("Terrain mesh fade distance must be positive.");
            }

            int focusIdxX = Mathf.FloorToInt(focusPoint.x / terSet.clusterSize);
            int focusIdxZ = Mathf.FloorToInt(focusPoint.z / terSet.clusterSize);
            focusIdxX = Mathf.Clamp(focusIdxX, 0, terrainWidth - 1);
            focusIdxZ = Mathf.Clamp(focusIdxZ, 0, terrainHeight - 1);
            float heightRatio = cameraPosition.y / mapSet.MeshFadeDistance;
            int distanceLevel = Mathf.FloorToInt(terSet.LODLevel * heightRatio);
            int curLODLevel = terSet.LODLevel - distanceLevel - 1;
            curLODLevel = Mathf.Clamp(curLODLevel, 0, terSet.LODLevel - 1);
            // TODO: Add the political PNG map later; retain a valid terrain LOD for now.

            Vector3Int curCameraIdx = new Vector3Int(focusIdxX, curLODLevel, focusIdxZ);
            bool isHeightMode = mapSet.lodSwitchMethod == LODSwitchMethod.Height;
            if (isHeightMode && curCameraIdx == preCameraIdx
                && preClusterIdxSet != null && preClusterIdxSet.Count > 0)
            {
                return;
            }

            int aoiScope = Mathf.Max(0, mapSet.AOIScope);
            HashSet<Vector2Int> newScopeCls = new HashSet<Vector2Int>();
            for (int i = Mathf.Max(0, focusIdxX - aoiScope); i <= Mathf.Min(terrainWidth - 1, focusIdxX + aoiScope); i++)
            {
                for (int j = Mathf.Max(0, focusIdxZ - aoiScope); j <= Mathf.Min(terrainHeight - 1, focusIdxZ + aoiScope); j++)
                {
                    newScopeCls.Add(new Vector2Int(i, j));
                }
            }

            foreach (Vector2Int idx in preClusterIdxSet)
            {
                if (newScopeCls.Contains(idx))
                {
                    continue;
                }
                if (idx.x < 0 || idx.x >= terrainWidth || idx.y < 0 || idx.y >= terrainHeight)
                {
                    continue;
                }
                TerrainCluster cluster = clusterList[idx.x, idx.y];
                if (cluster.IsShowing)
                {
                    cluster.HideTerrainCluster();
                }
            }

            foreach (Vector2Int idx in newScopeCls)
            {
                TerrainCluster cluster = clusterList[idx.x, idx.y];
                if (!cluster.IsLoaded)
                {
                    continue;
                }
                if (isHeightMode)
                {
                    UpdateTerrain_LODHeight(curLODLevel, cluster);
                }
                else if (mapSet.lodSwitchMethod == LODSwitchMethod.Distance)
                {
                    UpdateTerrain_LODDistance(cameraPosition, cluster);
                }
            }

            preCameraIdx = new Vector3Int(-100, 0, -100);
            if (isHeightMode)
            {
                preCameraIdx = curCameraIdx;
            }
            preClusterIdxSet = newScopeCls;
        }

        private void ShowAllTerrain()
        {
            int maxLODLevel = terSet.LODLevel - 1;
            preClusterIdxSet.Clear();
            for (int i = 0; i < terrainWidth; i++)
            {
                for (int j = 0; j < terrainHeight; j++)
                {
                    TerrainCluster cluster = clusterList[i, j];
                    if (cluster.IsLoaded)
                    {
                        UpdateTerrain_LODHeight(maxLODLevel, cluster);
                        if (cluster.IsShowing)
                        {
                            preClusterIdxSet.Add(new Vector2Int(i, j));
                        }
                    }
                }
            }
            preCameraIdx = new Vector3Int(-100, 0, -100);
        }

        #region Display Scope

        public List<Rect> GetShowClusterScope()
        {
            List<Rect> showRegions = new List<Rect>();
            if (clusterList == null || terSet == null)
            {
                return showRegions;
            }

            float clusterSize = terSet.clusterSize;
            foreach (TerrainCluster cluster in clusterList)
            {
                if (!cluster.IsLoaded || !cluster.IsShowing)
                {
                    continue;
                }
                float startX = cluster.idxX * clusterSize;
                float startZ = cluster.idxY * clusterSize;
                Rect showRegion = new Rect(startX, startZ, clusterSize, clusterSize);
                showRegions.Add(showRegion);
            }
            return showRegions;
        }

        #endregion

        private void DebugHashSet(HashSet<Vector2Int> sets, string name) {
            StringBuilder stringBuilder = new StringBuilder();
            foreach (var idx in sets)
            {
                stringBuilder.Append(idx.ToString());
            }
            DebugUtility.Log($"{name} hashSet content : {stringBuilder.ToString()}");
        }

        private int UpdateTerrain_LODHeight(int curLODLevel, TerrainCluster cluster)
        {
            int onlyUseLodLevel = terSet.GetOnlyUseLodLevel();
            if (onlyUseLodLevel >= 0)
            {
                curLODLevel = onlyUseLodLevel;
            }
            int x = cluster.idxX;
            int y = cluster.idxY;
            return cluster.UpdateTerrainCluster_LODHeight(curLODLevel, terSet.LODLevel);
        }

        private void UpdateTerrain_LODDistance(Vector3 cameraPos, TerrainCluster cluster)
        {
            int x = cluster.idxX;
            int y = cluster.idxY;

            //int leftIdx = x - 1;
            //int rightIdx = x + 1;
            //int upIdx = y + 1;
            //int downIdx = y - 1;
            //int[,] direction = new int[4, 2]{
            //    {leftIdx, y},{rightIdx, y}, {x, upIdx}, {x, downIdx}
            //};
            //  find neighbours, the sequence is : left, right, up, down;
            //List<TerrainCluster> terrainClusters = new List<TerrainCluster>(4) { null, null, null, null };
            //for (int i = 0; i < 4; i++) {
                //int neighborX = direction[i, 0];
                //int neighborY = direction[i, 1];
                //if (clusterList.IsValidIndex(neighborX, neighborY) && clusterList[neighborX, neighborY].IsLoaded) {
                    //terrainClusters[i] = clusterList[neighborX, neighborY];
                //}
            //}
            // TODO : fullLodLevelMap 
            TDList<int> fullLodLevelMap = clusterList[x, y].GetFullLODLevelMap(cameraPos);
            int onlyUseLodLevel = terSet.GetOnlyUseLodLevel();
            if (onlyUseLodLevel >= 0)
            {
                cluster.UpdateTerrainCluster_LODHeight(onlyUseLodLevel, terSet.LODLevel);
                return;
            }
            // i dont know why there need clusters as params
            // , terrainClusters[0], terrainClusters[1], terrainClusters[2], terrainClusters[3]
            cluster.UpdateTerrainCluster_LODDistance(fullLodLevelMap);
        }

        #endregion

        #region Paint Terrain (Only Editor)

        public Vector2Int GetCurMapRightUp()
        {
            int maxX = 0;
            int maxY = 0;
            for(int i = 0; i < terrainWidth; i++)
            {
                for(int j = 0; j < terrainHeight; j++)
                {
                    if (clusterList[i, j].IsLoaded && clusterList[i, j].IsShowing)
                    {
                        maxX = Mathf.Max(maxX, i * terSet.clusterSize);
                        maxY = Mathf.Max(maxY, j * terSet.clusterSize);
                    }
                }
            }
            return new Vector2Int(maxX, maxY);
        }

        public Vector2Int GetCurMapLeftDown()
        {
            return new Vector2Int();
        }

        // NOTE : When painting terrain, terrain hold only max lod mesh
        public List<Vector3> GetPaintTargets(Vector3 mousePos, float paintScope)
        {
            // Get the tileIdx (left down, right up) which the mousePos exist in
            int tileIdxX = (int)(mousePos.x / terSet.tileSize);
            int tileIdxY = (int)(mousePos.z / terSet.tileSize);
            int nextTileIdxX = tileIdxX + 1;
            int nextTileIdxY = tileIdxY + 1;

            int tileNumClsPerLine = terSet.GetTileNumClsPerLine();
            int tileNumPaintScope = (int)(paintScope / terSet.tileSize) + 1;
            int totalTileInPaintScope = (tileNumPaintScope * 2 + 1) * (tileNumPaintScope * 2 + 1);

            // Get all tiles that in the scope
            List<Vector2Int> tileInPaintScope = new List<Vector2Int>(totalTileInPaintScope);
            int startTileIdxX = Mathf.Max(tileIdxX - tileNumPaintScope, 0);
            int startTileIdxY = Mathf.Max(tileIdxY - tileNumPaintScope, 0);
            int endTileIdxX = Mathf.Min(nextTileIdxX + tileNumPaintScope, terrainHeight * tileNumClsPerLine);
            int endTileIdxY = Mathf.Min(nextTileIdxY + tileNumPaintScope, terrainWidth * tileNumClsPerLine);

            for(int i = startTileIdxX; i < endTileIdxX; i++)
            {
                for (int j = startTileIdxY; j < endTileIdxY; j++)
                {
                    Vector2Int tileIdx = new Vector2Int(i, j);
                    tileInPaintScope.Add(tileIdx);
                }
            }

            // Get all point that need paint
            int pointNumInTile = terSet.GetTilePointNumMaxLOD();
            List<Vector3> targetPoints = new List<Vector3>(totalTileInPaintScope * pointNumInTile);
            foreach (var tileIdx in tileInPaintScope)
            {
                int i = tileIdx.x / tileNumClsPerLine;
                int j = tileIdx.y / tileNumClsPerLine;
                if (i < 0 || i >= terrainHeight || j < 0 || j >= terrainWidth)
                {
                    Debug.LogError($"Wrong cluster index : {i}, {j}");
                    continue;
                }

                // Get the cluster which contains the tileIdx
                TerrainCluster cluster = clusterList[i, j];
                if (!cluster.IsInited || !cluster.IsLoaded || !cluster.IsShowing)
                {
                    continue;
                }

                int tileInClsIdxX = tileIdx.x % tileNumClsPerLine;
                int tileInClsIdxY = tileIdx.y % tileNumClsPerLine;

                // Get point, add them to list
                List<Vector3> pointInScope = cluster.GetPointsInScope(tileInClsIdxX, tileInClsIdxY, mousePos, paintScope);
                foreach (var point in pointInScope)
                {
                    targetPoints.Add(point);
                }
            }

            return targetPoints;
        }

        Dictionary<int4, List<Vector3>> tileNewPoints = new Dictionary<int4, List<Vector3>>();
        Dictionary<int4, List<Vector2Int>> tileNewPointIdxs = new Dictionary<int4, List<Vector2Int>>();

        // TODO : HeightDataManager 也需要同步地更新
        public void UpdatePaintVerts(List<Vector3> newPoints)
        {
            tileNewPoints.Clear();
            tileNewPointIdxs.Clear();

            // TODO : 后续最好用多线程，更快
            //Parallel.ForEach(newPoints, point =>
            //{
            //});
            foreach (var point in newPoints)
            {
                Vector2Int tile;
                Vector2Int pointInTile;
                DecodePointPos(point, out tile, out pointInTile);
                Vector2Int cluster = GetClsIdxByTile(tile);
                int4 clusterTileIdx = new int4(cluster.x, cluster.y, tile.x, tile.y);
                AddToNewPointLists(clusterTileIdx, point, pointInTile);

                List<Vector2Int> extraTileList = GetPointExtraTile(point, tile);
                if(extraTileList != null)
                {
                    foreach (Vector2Int extraTile in extraTileList)
                    {
                        if (extraTile.y < 0 || extraTile.y < 0)
                        {
                            continue;
                        }

                        Vector2Int extraCluster = GetClsIdxByTile(extraTile);
                        int4 extraClusterTileIdx = new int4(extraCluster.x, extraCluster.y, extraTile.x, extraTile.y);
                        Vector2Int extraPointInTile = GetPointInTile(point, extraTile);
                        AddToNewPointLists(extraClusterTileIdx, point, extraPointInTile);
                    }
                }
            }

            Parallel.ForEach(tileNewPoints, pair =>
            {
                int4 clusterTileIdx = pair.Key;
                Vector2Int clusterIdx = new Vector2Int(clusterTileIdx.x, clusterTileIdx.y);
                Vector2Int tileIdx =  new Vector2Int(clusterTileIdx.z, clusterTileIdx.w);
                Vector2Int tileClsIdx = GetTileInClsIdx(tileIdx);

                // Get the cluster which contains the tileIdx
                TerrainCluster cluster = clusterList[clusterIdx.x, clusterIdx.y];
                if (!cluster.IsInited || !cluster.IsLoaded || !cluster.IsShowing)
                {
                    return;
                }

                cluster.UpdatePaintPoints(tileClsIdx.x, tileClsIdx.y, pair.Value, tileNewPointIdxs[clusterTileIdx]);
            });

            foreach (var pair in tileNewPoints)
            {
                int4 clusterTileIdx = pair.Key;
                Vector2Int clusterIdx = new Vector2Int(clusterTileIdx.x, clusterTileIdx.y);
                Vector2Int tileIdx = new Vector2Int(clusterTileIdx.z, clusterTileIdx.w);
                Vector2Int tileClsIdx = GetTileInClsIdx(tileIdx);

                TerrainCluster cluster = clusterList[clusterIdx.x, clusterIdx.y]; 
                if (!cluster.IsInited || !cluster.IsLoaded || !cluster.IsShowing)
                {
                    return;
                }
                cluster.BuildOriginMesh(tileClsIdx.x, tileClsIdx.y);
            }
        }

        private void DecodePointPos(Vector3 point, out Vector2Int tile, out Vector2Int pointInTile)
        {
            int tileIdxX = (int)point.x / terSet.tileSize;
            int tileIdxY = (int)point.z / terSet.tileSize;
            tile = new Vector2Int(tileIdxX, tileIdxY);

            pointInTile = GetPointInTile(point, tile);
        }

        private List<Vector2Int> GetPointExtraTile(Vector3 point, Vector2Int tile)
        {
            // NOTE : 因为 tile 会重复设置边界点，所以并非一个 point 仅对应一个 tile，边界 point 就需要额外处理
            bool isLeftOrRightBorder = point.x % terSet.tileSize == 0;
            bool isUpOrDownBorder = point.z % terSet.tileSize == 0;
            if(!isLeftOrRightBorder && !isUpOrDownBorder)
            {
                return null;    // Is not right up border point
            }

            List<Vector2Int> extraTile = new List<Vector2Int>(4);
            if (isLeftOrRightBorder)
            {
                extraTile.Add(new Vector2Int(tile.x - 1, tile.y));
            }

            if (isUpOrDownBorder)
            {
                extraTile.Add(new Vector2Int(tile.x, tile.y - 1));
            }

            if (isLeftOrRightBorder && isUpOrDownBorder)
            {
                extraTile.Add(new Vector2Int(tile.x - 1, tile.y - 1));
            }
            return extraTile;
        }

        private Vector2Int GetClsIdxByTile(Vector2Int tile)
        {
            int tileNumClsPerLine = terSet.GetTileNumClsPerLine();
            int clusterX = tile.x / tileNumClsPerLine;
            int clusterY = tile.y / tileNumClsPerLine;
            return new Vector2Int(clusterX, clusterY);
        }

        private Vector2Int GetTileInClsIdx(Vector2Int tile)
        {
            int tileNumClsPerLine = terSet.GetTileNumClsPerLine();
            int tileX = tile.x % tileNumClsPerLine;
            int tileY = tile.y % tileNumClsPerLine;
            return new Vector2Int(tileX, tileY);
        }
        
        private Vector2Int GetPointInTile(Vector3 point, Vector2Int tile)
        {
            Vector2Int pos = new Vector2Int((int)point.x, (int)point.z);
            //Vector3 clusterStartPoint = new Vector3(clusterX * terSet.clusterSize, 0, clusterY * terSet.clusterSize);
            Vector2Int startPoint = new Vector2Int(tile.x * terSet.tileSize, tile.y * terSet.tileSize); //  + clusterStartPoint
            
            // TODO : offsetInMeshVert 可见 TerrainTile -> SetMeshData_Origin() 内的构建顶点过程
            //Vector2Int offsetInMeshVert = new Vector2Int(1, 1);
            Vector2Int offsetInMeshVert = new Vector2Int(1, 1);
            int pointInTileX = (pos.x + offsetInMeshVert.x - startPoint.x);   // % terSet.tileSize  //  这里有问题？？？ 不应该 用 % ？ 
            int pointInTileY = (pos.y + offsetInMeshVert.y - startPoint.y);   // % terSet.tileSize
            return new Vector2Int(pointInTileX, pointInTileY);
        }

        private void AddToNewPointLists(int4 clusterTileIdx, Vector3 point, Vector2Int pointInTile)
        {

            if (!tileNewPoints.ContainsKey(clusterTileIdx))
            {
                tileNewPoints.Add(clusterTileIdx, new List<Vector3>(32) { point });
                tileNewPointIdxs.Add(clusterTileIdx, new List<Vector2Int>(32) { pointInTile });
            }
            else
            {
                var newPointList = tileNewPoints[clusterTileIdx];
                newPointList.Add(point);
                var newPointIdxList = tileNewPointIdxs[clusterTileIdx];
                newPointIdxList.Add(pointInTile);
            }
        }

        #endregion


        public Mesh GetTerTileMesh(int lodLevel, int clusterX, int clusterY, int tileX, int tileY) {
            TerrainCluster cluster = GetTerrainCluster(clusterX, clusterY);
            if(cluster == null) {
                Debug.LogError("can not get cluster!");
                return null;
            }
            return cluster.GetTileMesh(lodLevel, tileX, tileY);
        }

        public TerrainCluster GetTerrainCluster(int i, int j) {
            if (i < 0 || i >= terrainHeight || j < 0 || j >= terrainWidth) {
                Debug.LogError($"wrong index when get cluster : {i}, {j}");
                return null;
            }
            return clusterList[i, j];
        }

        public int GetValidClusterNum() {
            int validClusterNum = 0;
            for (int i = 0; i < terrainWidth; i++) {
                for (int j = 0; j < terrainHeight; j++) {
                    if (clusterList[i, j].IsInited) {
                        validClusterNum++;
                    }
                }
            }
            return validClusterNum;
        }

        // Quad tree NOTE : 不要删掉！！
        /*#region use quad tree LOD init and dynamic switching

        //*List<GameObject> heightClusters;
        List<QuadTreeTerrainNode> terrainNodes;
        Mesh[] terrainMeshes;

        // use 3 queue to decide which lod level should this tile be
        private Queue<QuadTreeTerrainNode> bufferA;
        private Queue<QuadTreeTerrainNode> bufferB;
        private Queue<QuadTreeTerrainNode> bufferFinal;
        private HashSet<QuadTreeTerrainNode> bufferFinalSet;

        private bool AbleToSwitchingLOD = false;

        private float updateTimeRec = 0;
        private float updateTileTime = 1.0f;

        public class QuadTreeTerrainNode {

            public int curTileIdx;

            public int tileSize;

            public Vector3 tileCenter;

            public int lodLevel;

            public int lodTileNum;

            public int[] NeighborIdxs;

            public QuadTreeTerrainNode() { this.NeighborIdxs = new int[4] { -1, -1, -1, -1 }; }

            public QuadTreeTerrainNode(int curTileIdx, int lodLevel, int lodTileNum, Vector3 tileCenter, int tileSize) {
                
                this.lodLevel = lodLevel;
                this.lodTileNum = lodTileNum;

                this.curTileIdx = curTileIdx;
                this.tileSize = tileSize;
                this.tileCenter = tileCenter;
                this.NeighborIdxs = new int[4] { -1, -1, -1, -1 };
            }

            public int[] GetChildrenIdxs() {
                // curTileIdx = 5:
                // power = 1, curLevelStartIdx = 5, nextLevelStartIdx = 21
                int power = GetPowerOfFour(curTileIdx);
                int curLevelStartIdx = 0;
                for(int i = 0; i <= power; i++) {
                    curLevelStartIdx += (int)Mathf.Pow(4, i);
                }
                int nextLevelStartIdx = curLevelStartIdx + (int)Mathf.Pow(4, power + 1);

                // nextLevelTileNum = 4, totalIdx = 0, cur_w = 0, cur_h = 0;
                int nextLevelTileNum = lodTileNum * 2;
                int totalIdx = curTileIdx - curLevelStartIdx;
                int cur_w = totalIdx % lodTileNum;
                int cur_h = totalIdx / lodTileNum;

                int nextLevel_w = cur_w * 2;
                int nextLevel_h = cur_h * 2;
                int nextLevel_next_h = cur_h * 2 + 1;

                int[] childrenIdx = new int[4];
                childrenIdx[0] = nextLevel_h * nextLevelTileNum + nextLevel_w + nextLevelStartIdx;
                childrenIdx[1] = nextLevel_h * nextLevelTileNum + nextLevel_w + nextLevelStartIdx + 1;
                childrenIdx[2] = nextLevel_next_h * nextLevelTileNum + nextLevel_w + nextLevelStartIdx;
                childrenIdx[3] = nextLevel_next_h * nextLevelTileNum + nextLevel_w + nextLevelStartIdx + 1;
                return childrenIdx;
            }

            private int GetPowerOfFour(int num) {
                int ans = 0;
                while(num > 0) {
                    num = (num - 1) / 4;
                    if(num > 0) {
                        ans++;
                    }
                }
                return ans;
            }


        }

        public void InitHeightCons(Mesh[] meshes, int maxLodLevel, Material terrainMaterial) {
            // TODO: should load all meshes as asset, and start switching lod
            //terrainMeshAB = ;
            terrainMeshes = meshes;

            bufferA = new Queue<QuadTreeTerrainNode>();
            bufferB = new Queue<QuadTreeTerrainNode>();
            bufferFinal = new Queue<QuadTreeTerrainNode>();
            bufferFinalSet = new HashSet<QuadTreeTerrainNode>();

            InitMeshGo(terrainMeshes, maxLodLevel, terrainMaterial);
            bufferFinal.Enqueue(terrainNodes[0]);

            AbleToSwitchingLOD = true;
        }

        private void InitMeshGo(Mesh[] meshes, int maxLodLevel, Material terrainMaterial) {
            heightClusters = new List<GameObject>(meshes.Length);
            terrainNodes = new List<QuadTreeTerrainNode>(meshes.Length);
            int curLODLevel = maxLodLevel - 1;
            int lodLevelNodeNum = 1;

            int i = 0;
            while (i < meshes.Length) {
                int curLevelWH = (int)Mathf.Sqrt(lodLevelNodeNum);
                for(int j =  0; j < curLevelWH; j++) {
                    for(int k = 0; k < curLevelWH; k++) {
                        if (i >= meshes.Length) {
                            Debug.LogError("wrong meshes num, unfit to quad tree node nums!");
                            break;
                        }

                        GameObject go = new GameObject();
                        go.transform.parent = heightClusterParent;
                        MeshFilter meshFilter = go.AddComponent<MeshFilter>();
                        MeshRenderer meshRenderer = go.AddComponent<MeshRenderer>();
                        go.name = meshes[i].name;
                        //meshFilter.mesh = meshes[i];
                        meshRenderer.sharedMaterial = terrainMaterial;
                        //meshRenderer.material = terrainMaterial;
                        heightClusters.Add(go);

                        int meshVertexCount = meshes[i].vertices.Length;
                        Vector3 nodeCenter = (meshes[i].vertices[meshVertexCount - 1] + meshes[i].vertices[0]) / 2;
                        int tileGridSize = (int)(meshes[i].vertices[meshVertexCount - 1].x - meshes[i].vertices[0].x);
                        QuadTreeTerrainNode node = new QuadTreeTerrainNode(
                            i, curLODLevel, curLevelWH, nodeCenter, tileGridSize
                        );
                        terrainNodes.Add(node);

                        i++;
                    }
                }

                lodLevelNodeNum *= 4;
                curLODLevel--;
            }

            Debug.Log(string.Format("init height clusters over! you new {0} objs, new {1} nodes, get {2} meshes", 
                heightClusters.Count, terrainNodes.Count, meshes.Length)
            );
        }

        private void UpdateLOD() {
            if (!AbleToSwitchingLOD) {
                return;
            }
            
            Vector3 cameraPos = Camera.main.transform.position;
            //Debug.Log(cameraPos);
            
            // 仅加入第一个节点到 buffer A 中
            bufferFinal.Clear();
            bufferA.Enqueue(terrainNodes[0]);

            // 判断 buffer a 里的节点是否需要划分，不需要则加入 bufferFinal，需要则加入 buffer b
            // 把 buffer b 里的节点 加入 buffer a
            // 直到 buffer a b 都没有节点为止，结束
            while (bufferA.Count > 0 || bufferB.Count > 0) {
                QuadTreeTerrainNode cur = bufferA.Dequeue();
                if (ShouldRefined(cur, cameraPos)) {
                    if (cur.lodLevel <= 0) {
                        bufferFinal.Enqueue(cur);
                    } else {
                        int[] childrenIdx = cur.GetChildrenIdxs();
                        foreach(var i in childrenIdx) {
                            if (i >= terrainNodes.Count || i < 0) {
                                Debug.LogError(string.Format("out of nodes range, cur node lod level: {0}, idx: {1}", cur.lodLevel, i));
                            }

                            bufferB.Enqueue(terrainNodes[i]);
                        }
                    }
                } else {
                    bufferFinal.Enqueue(cur);
                }

                // switch a b buffer
                while(bufferB.Count > 0) {
                    QuadTreeTerrainNode node = bufferB.Dequeue();
                    bufferA.Enqueue(node);
                }
                bufferB.Clear();

            }

            // 遍历 buffer final, 依次激活 buffer final 对应层次的 mesh, 如果 节点 存在于 set, 那么移除掉并且无需激活，否则要激活
            // 最后遍历 set, 把存在于此的节点取消激活
            foreach (var node in bufferFinal)
            {
                if (bufferFinalSet.Contains(node)) {
                    bufferFinalSet.Remove(node);
                } else {
                    // set this tile active
                    int tileIdx = node.curTileIdx;
                    var tileObj = heightClusters[tileIdx];
                    tileObj.GetComponent<MeshFilter>().mesh = terrainMeshes[tileIdx];
                }
            }

            Debug.Log(string.Format("{0} tiles should show in screen", bufferFinal.Count));

            foreach (var node in bufferFinalSet)
            {
                // set this tile unactive
                int tileIdx = node.curTileIdx;
                var tileObj = heightClusters[tileIdx];
                tileObj.GetComponent<MeshFilter>().mesh = null;
            }

            bufferFinalSet.Clear();
            foreach (var node in bufferFinal)
            {
                bufferFinalSet.Add(node);
            }
        }

        private bool ShouldRefined(QuadTreeTerrainNode node, Vector3 centerPos) {
            return Vector3.Distance(node.tileCenter, centerPos) < node.tileSize * 2; 
        }

        private void UpdateTileNeighbours() {
            // use this function to update Tile's neighbor, and then tile could know which LOD its neighbor is
            if (!AbleToSwitchingLOD) {
                return;
            }

            int[] lodLevels = null; // record every tile's lod level

        }

        private void Update() {
            //float time = Time.deltaTime;
            //if (updateTimeRec < updateTileTime) {
            //    updateTimeRec += time;
            //    return;
            //} else {
            //    updateTimeRec = 0;
            //}

            //UpdateLOD();
            //UpdateTileNeighbours();
        }
        #endregion*/
    }
}
