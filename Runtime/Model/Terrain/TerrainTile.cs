using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace LZ.WarGameMap.Runtime
{
    public class TerrainTile : IBinarySerializer, IDisposable {

        public int tileIdxX { get; private set; }
        public int tileIdxY { get; private set; }

        public int longitude { get; private set; }
        public int latitude { get; private set; }

        public int curLODLevel { get; private set; }

        Vector3 clusterStartPoint;

        int clusterSize;
        int tileSize;
        int[] LODLevels;
        TerrainMeshData[] LODMeshes;


        public TerrainMeshData[] GetLODMeshes() { return LODMeshes; }
        public int GetLODMeshVertNum(int lodLevel) 
        {
            if (LODMeshes[lodLevel] == null)
            {
                throw new Exception($"LODMeshes - {lodLevel} is null, check if you only gen max LOD mesh");
            }
            return LODMeshes[lodLevel].GetVertNum();
        }


        HeightDataManager heightDataManager;

        public Vector3 tileCenterPos { get; private set; }

        private MeshFilter meshFilter;
        private MeshRenderer renderer;

        public TerrainTile() { }


        #region Init tile data

        public void InitTileData(int idxX, int idxY, int longitude, int latitude, Vector3 startPoint, TerrainSettingSO terSet)
        {
            clusterSize = terSet.clusterSize;
            tileSize = terSet.tileSize;
            clusterStartPoint = startPoint;
            tileIdxX = idxX;
            tileIdxY = idxY;
            this.longitude = longitude;
            this.latitude = latitude;
            curLODLevel = -1;
            LODLevels = new int[terSet.LODLevel];
            LODMeshes = new TerrainMeshData[terSet.LODLevel];
            for (int i = 0; i < LODLevels.Length; i++)
            {
                LODLevels[i] = i;
            }
        }

        public void BindSceneComponents(MeshFilter meshFilter, MeshRenderer renderer)
        {
            this.meshFilter = meshFilter;
            this.renderer = renderer;
        }

        public void InitTileMeshData(int idxX, int idxY, int longitude, int latitude, Vector3 startPoint, MeshFilter meshFilter, MeshRenderer renderer, int[] lODLevels, TerrainSettingSO terSet)
        {
            InitTileData(idxX, idxY, longitude, latitude, startPoint, terSet);
            BindSceneComponents(meshFilter, renderer);
        }

        public void SetLODData(int lodLevel, TerrainMeshData meshData)
        {
            ReleaseLODData(lodLevel);
            LODMeshes[lodLevel] = meshData;
        }

        public void ReleaseLODData(int lodLevel)
        {
            TerrainMeshData meshData = LODMeshes[lodLevel];
            LODMeshes[lodLevel] = null;
            if (meshData == null)
            {
                return;
            }
            foreach (TerrainMeshData other in LODMeshes)
            {
                if (ReferenceEquals(other, meshData))
                {
                    return;
                }
            }
            meshData.Dispose();
        }

        public void Dispose()
        {
            if (LODMeshes == null)
            {
                return;
            }
            for (int lod = 0; lod < LODMeshes.Length; lod++)
            {
                ReleaseLODData(lod);
            }
        }

        // 构建固定高度网格并存入普通 LOD 数据槽。
        public void SetMeshData_Flat(int lodLevel, TerrainSettingSO setting, float height)
        {
            int sampleStep = 1;
            int levelDistance = setting.LODLevel - 1 - lodLevel;
            for (int i = 0; i < levelDistance; i++)
            {
                sampleStep = Mathf.Min(sampleStep * 2, setting.tileSize);
            }
            int gridCount = setting.tileSize / sampleStep;
            int vertexCount = gridCount + 1;
            int extendedGridCount = gridCount + 2;
            int extendedVertexCount = vertexCount + 2;
            float gridSize = (float)setting.tileSize / gridCount;
            Vector3 startPoint = clusterStartPoint
                + new Vector3(tileIdxX * tileSize, height, tileIdxY * tileSize);
            tileCenterPos = startPoint + new Vector3(tileSize * 0.5f, 0f, tileSize * 0.5f);
            TerrainMeshData data = new TerrainMeshData();
            data.InitMeshData(tileIdxX, tileIdxY, lodLevel, gridCount,
                extendedGridCount, vertexCount, extendedVertexCount);
            int innerIndex = 0;
            int outerIndex = -1;
            for (int x = 0; x < extendedVertexCount; x++)
            {
                for (int y = 0; y < extendedVertexCount; y++)
                {
                    bool outside = x == 0 || y == 0
                        || x == extendedVertexCount - 1 || y == extendedVertexCount - 1;
                    Vector3 position = startPoint
                        + new Vector3((x - 1) * gridSize, 0f, (y - 1) * gridSize);
                    Vector2 uv = new Vector2(position.x / clusterSize, position.z / clusterSize);
                    int vertexIndex;
                    if (outside)
                    {
                        vertexIndex = outerIndex--;
                    }
                    else
                    {
                        vertexIndex = innerIndex++;
                    }
                    data.AddVertex(position, uv, vertexIndex);
                    data.SetIndiceInMap(x, y, vertexIndex);
                }
            }
            for (int x = 0; x < extendedGridCount; x++)
            {
                for (int y = 0; y < extendedGridCount; y++)
                {
                    int a = data.GetIndiceInMap(x, y);
                    int b = data.GetIndiceInMap(x, y + 1);
                    int c = data.GetIndiceInMap(x + 1, y + 1);
                    int d = data.GetIndiceInMap(x + 1, y);
                    data.AddTriangle(a, b, c);
                    data.AddTriangle(a, c, d);
                }
            }
            data.SetInited();
            data.BuildOriginMeshWrapper();
            SetLODData(lodLevel, data);
        }

        // Generate this level independently; larger LOD indices use finer samples.
        public void SetMeshData_ByLOD(int lodLevel, TerrainSettingSO setting, HeightDataManager manager)
        {
            int levelDistance = setting.LODLevel - 1 - lodLevel;
            int sampleStep = 1;
            for (int i = 0; i < levelDistance; i++)
            {
                sampleStep = Mathf.Min(sampleStep * 2, setting.tileSize);
            }
            ReleaseLODData(lodLevel);
            SetMeshData_Origin(lodLevel, setting, sampleStep, manager);
            LODMeshes[lodLevel].BuildOriginMeshWrapper();
        }

        // Preview uses one shared LOD0 instance in every slot, not copied buffers.
        public void SetMeshData_LOD0ToAll()
        {
            TerrainMeshData lowestData = LODMeshes[0];
            if (lowestData == null)
            {
                throw new InvalidOperationException("Load LOD0 before applying it to all LOD slots.");
            }
            for (int lod = 1; lod < LODMeshes.Length; lod++)
            {
                ReleaseLODData(lod);
                LODMeshes[lod] = lowestData;
            }
        }

        public void SetMeshData_Coroutine(int curLODLevel, TerrainSettingSO terSet, int vertexNumFix, HeightDataManager heightDataManager) {
            this.heightDataManager = heightDataManager;
            this.clusterSize = terSet.clusterSize;
            this.tileSize = terSet.tileSize;

            // can not work with multiThread
            CoroutineManager.GetInstance().RunCoroutine(_SetMeshData(curLODLevel, terSet, vertexNumFix, 65535));
        }

        private IEnumerator _SetMeshData(int curLODLevel, TerrainSettingSO terSet, int vertexNumFix, int maxTickOneFrame) {
            // caculate tile's start point
            float startX = tileIdxX * tileSize;
            float startZ = tileIdxY * tileSize;
            Vector3 startPoint = new Vector3(startX, 0, startZ) + this.clusterStartPoint;       // 
            tileCenterPos = startPoint + new Vector3(tileSize / 2, 0, tileSize / 2);

            // v : vertex, g : grid
            //v������-v
            //| g | g |
            //|��������
            //| g | g |
            //v������-v
            // LOD4(max) :  gridSize : 256, vertexPerLine : 257, vertexPerLineFixed : 259, gridSize : 1
            int gridNumPerLine = tileSize / vertexNumFix;
            int gridSize = tileSize / gridNumPerLine;
            int vertexPerLine = tileSize / vertexNumFix + 1;

            int gridNumPerLineFixed = gridNumPerLine + 2;
            int vertexPerLineFixed = vertexPerLine + 2;

            LODMeshes[curLODLevel] = new TerrainMeshData();
            TerrainMeshData meshData = LODMeshes[curLODLevel];
            meshData.InitMeshData(tileIdxX, tileIdxY, curLODLevel, gridNumPerLine, gridNumPerLineFixed, vertexPerLine, vertexPerLineFixed);

            int curInVertIdx = 0;
            int curOutVertIdx = -1;
            int tickCnt = 0;
            Vector3 offsetInMeshVert = new Vector3(gridSize, 0, gridSize);

            for (int i = 0; i < vertexPerLineFixed; i++) {
                for (int j = 0; j < vertexPerLineFixed; j++) {
                    tickCnt++;
                    if (tickCnt > maxTickOneFrame) {
                        tickCnt = 0;
                        yield return null;
                    }

                    bool isVertOutOfMesh = (i == 0) || (i == vertexPerLineFixed - 1) || (j == 0) || (j == vertexPerLineFixed - 1);
                    Vector3 vert = new Vector3(gridSize * i, 0, gridSize * j) + startPoint - offsetInMeshVert;

                    // NOTE : ����Ĵ��벻��ɾ��ǧ����ɾ��?
                    float height = heightDataManager.SampleFromHeightData(longitude, latitude, vert, clusterStartPoint) / terSet.heightScale;
                    //float height = heightDataManager.SampleFromHexMap(vert);
                    //float height = 0;

                    vert.y = height;
                    Vector2 uv = new Vector2(vert.x / terSet.clusterSize, vert.z / terSet.clusterSize);

                    if (isVertOutOfMesh) {
                        meshData.AddVertex(vert, uv, curOutVertIdx);
                        meshData.SetIndiceInMap(i, j, curOutVertIdx);
                        curOutVertIdx--;
                    } else {
                        meshData.AddVertex(vert, uv, curInVertIdx);
                        meshData.SetIndiceInMap(i, j, curInVertIdx);
                        curInVertIdx++;
                    }
                }
            }

            // gen triangle
            int curGridIdx = 0;
            for (int i = 0; i < gridNumPerLineFixed; i++) {
                for (int j = 0; j < gridNumPerLineFixed; j++) {
                    tickCnt++;
                    if (tickCnt > maxTickOneFrame) {
                        tickCnt = 0;
                        yield return null;
                    }

                    // i, j �ǵ�ǰ�������� grid �� index
                    int cur_w = curGridIdx % gridNumPerLineFixed;
                    int cur_h = curGridIdx / gridNumPerLineFixed;
                    int next_w = cur_w + 1;
                    int next_h = cur_h + 1;

                    int a = meshData.GetIndiceInMap(cur_w, cur_h);
                    int b = meshData.GetIndiceInMap(cur_w, next_h);
                    int c = meshData.GetIndiceInMap(next_w, next_h);
                    int d = meshData.GetIndiceInMap(next_w, cur_h);

                    meshData.AddTriangle(a, b, c, i, j);
                    meshData.AddTriangle(a, c, d, i, j);

                    curGridIdx++;
                }
            }

            meshData.SetInited();
        }

        public void SetMeshData_Origin(int curLODLevel, TerrainSettingSO terSet, int vertexNumFix, HeightDataManager heightDataManager)
        {
            this.heightDataManager = heightDataManager;
            this.clusterSize = terSet.clusterSize;
            this.tileSize = terSet.tileSize;

            var setCoroutine = _SetMeshData(curLODLevel, terSet, vertexNumFix, 65535);
            while (setCoroutine.MoveNext()) { }
        }

        public void SetMeshData_Origin(int curLODLevel, TerrainSetting terSet, int vertexNumFix, HeightDataManager heightDataManager) {
            this.heightDataManager = heightDataManager;
            this.clusterSize = terSet.clusterSize;
            this.tileSize = terSet.tileSize;

            // caculate tile's start point
            float startX = tileIdxX * tileSize;
            float startZ = tileIdxY * tileSize;
            Vector3 startPoint = new Vector3(startX, 0, startZ) + this.clusterStartPoint;       // 
            tileCenterPos = startPoint + new Vector3(tileSize / 2, 0, tileSize / 2);

            // v : vertex, g : grid
            //v������-v
            //| g | g |
            //|��������
            //| g | g |
            //v������-v
            // LOD4(max) :  gridSize : 256, vertexPerLine : 257, vertexPerLineFixed : 259, gridSize : 1
            int gridNumPerLine = tileSize / vertexNumFix;
            int gridSize = tileSize / gridNumPerLine;
            int vertexPerLine = tileSize / vertexNumFix + 1;

            int gridNumPerLineFixed = gridNumPerLine + 2;
            int vertexPerLineFixed = vertexPerLine + 2;

            LODMeshes[curLODLevel] = new TerrainMeshData();
            TerrainMeshData meshData = LODMeshes[curLODLevel];
            meshData.InitMeshData(tileIdxX, tileIdxY, curLODLevel, gridNumPerLine, gridNumPerLineFixed, vertexPerLine, vertexPerLineFixed);

            int curInVertIdx = 0;
            int curOutVertIdx = -1;

            Vector3 offsetInMeshVert = new Vector3(gridSize, 0, gridSize);
            //Vector3 offsetInMeshVert = new Vector3(0, 0, 0);

            for (int i = 0; i < vertexPerLineFixed; i++) {
                for (int j = 0; j < vertexPerLineFixed; j++) {

                    bool isVertOutOfMesh = (i == 0) || (i == vertexPerLineFixed - 1) || (j == 0) || (j == vertexPerLineFixed - 1);
                    Vector3 vert = new Vector3(gridSize * i, 0, gridSize * j) + startPoint - offsetInMeshVert;

                    // NOTE : ����Ĵ��벻��ɾ��ǧ����ɾ��?
                    //float height = SampleFromHeightData(terrainClusterSize, vert);
                    //float height = heightDataManager.SampleFromHeightData(longitude, latitude, vert, clusterStartPoint);
                    //float height = heightDataManager.SampleFromHexMap(vert);
                    float height = 0;

                    vert.y = height;
                    Vector2 uv = new Vector2(vert.x / terSet.clusterSize, vert.z / terSet.clusterSize);

                    if (isVertOutOfMesh) {
                        meshData.AddVertex(vert, uv, curOutVertIdx);
                        meshData.SetIndiceInMap(i, j, curOutVertIdx);
                        curOutVertIdx--;
                    } else {
                        meshData.AddVertex(vert, uv, curInVertIdx);
                        meshData.SetIndiceInMap(i, j, curInVertIdx);
                        curInVertIdx++;
                    }
                }
            }

            // TODO : �����⣡������
            // LOD4(max) :  gridSize : 256, vertexPerLine : 257, vertexPerLineFixed : 259, gridSize : 1
            // ��Ҫ����һ��
            int curGridIdx = 0;
            for (int i = 0; i < gridNumPerLineFixed; i++) {
                for (int j = 0; j < gridNumPerLineFixed; j++) {

                    // i, j �ǵ�ǰ�������� grid �� index
                    int cur_w = curGridIdx % gridNumPerLineFixed;
                    int cur_h = curGridIdx / gridNumPerLineFixed;
                    int next_w = cur_w + 1;
                    int next_h = cur_h + 1;

                    int a = meshData.GetIndiceInMap(cur_w, cur_h);
                    int b = meshData.GetIndiceInMap(cur_w, next_h);
                    int c = meshData.GetIndiceInMap(next_w, next_h);
                    int d = meshData.GetIndiceInMap(next_w, cur_h);

                    meshData.AddTriangle(a, b, c, i, j);
                    meshData.AddTriangle(a, c, d, i, j);

                    curGridIdx++;
                }
            }

        }


        public void SetMeshData_Copy(int dstLODLevel, TerrainSimplifier terrainSimplifier, float simplifyTarget)
        {
            // we will setMeshData of LOD max, and use it as simplify src
            int srcLODLevel = LODMeshes.Length - 1;

            // copy LOD max's raw data to dstLODLevel
            LODMeshes[dstLODLevel] = new TerrainMeshData();
            TerrainMeshData meshData = LODMeshes[dstLODLevel];
            meshData.CopyMeshData(dstLODLevel, LODMeshes[srcLODLevel]);
            meshData.SetInited();

        }


        public void ApplyRiverEffect(HeightDataManager heightDataManager, RiverDataManager riverDataManager)
        {
            // for (int i = 0; i < LODMeshes.Length; i ++)
            // {
            //  if (LODMeshes[i] == null)
            //  {
                LODMeshes[LODMeshes.Length - 1].ApplyRiverEffect(heightDataManager, riverDataManager);
            //  }
            // }
        }

        public void BuildOriginMeshWrapper()
        {
            for (int i = 0; i < LODMeshes.Length; i++)
            {
                if (LODMeshes[i] != null)
                {
                    LODMeshes[i].BuildOriginMeshWrapper();
                }
            }
        }

        public void BuildOriginMesh()
        {
            for (int i = 0; i < LODMeshes.Length; i++)
            {
                if(LODMeshes[i] != null)
                {
                    LODMeshes[i].BuildOriginMesh();
                }
            }
        }

        public void RecaculateNormal_Mesh()
        {
            // NOTE : ����ؿ�ʹ��?normal ��ͼ���Զ����ɵ�normal �߽�����������...�ܲ������ڼ����ĵر� 
            for (int i = 0; i < LODMeshes.Length; i++)
            {
                if (LODMeshes[i] != null)
                {
                    LODMeshes[i].RecaculateNormal_Mesh();
                }
            }
        }

        #endregion


        public void SampleMeshNormal() {
            Mesh curMesh = meshFilter.sharedMesh;    // GetMesh(curLODLevel, 0000)
            int vertNum = curMesh.normals.Length;
            Vector3[] vertex = curMesh.vertices;
            Vector3[] normals = new Vector3[vertNum];
            for(int i = 0; i < vertNum; i++) {
                Vector3 pos = vertex[i];
                normals[i] = heightDataManager.SampleNormalFromData(longitude, latitude, pos, clusterStartPoint);
            }

            curMesh.normals = normals;
            SetMesh(curMesh, null);
        }

        // This Function must be thread safe
        public void ExeTerrainSimplify(int lodLevel, TerrainSimplifier terrainSimplifier, float simplifyTarget, int iterLimit = 5) {
            
            if (lodLevel >= LODMeshes.Length || lodLevel < 0)
            {
                DebugUtility.LogError($"wrong lod level : {lodLevel}", DebugPriority.Medium);
                return;
            }

            // only update once time
            LODMeshes[lodLevel].UpdateEdgeVertInfoByOrigin();
            // LODMeshes[curLODLevel].GetMesh_LODDistance(tileIdxX, tileIdxY, 0)
            MeshWrapper meshWrapper = LODMeshes[lodLevel].GetMeshWrapper();
            int targetVertCnt = (int)(meshWrapper.GetVertNum() * simplifyTarget);

            int iterCnt = 0;
            while (meshWrapper.GetVertNum() > targetVertCnt && iterCnt ++ < iterLimit) {

                List<int> edgeVerts = LODMeshes[lodLevel].GetEdgeVertInfo();
                terrainSimplifier.InitSimplifyer(meshWrapper, edgeVerts, null, targetVertCnt, clusterStartPoint, clusterSize);

                terrainSimplifier.StartSimplify();

                // get new mesh and new edge verts
                List<int> newEdgeVerts = new List<int>();
                List<int> newOutOfMeshTris = LODMeshes[lodLevel].GetOutOfMeshTris();
                meshWrapper = terrainSimplifier.EndSimplify(ref newEdgeVerts, ref newOutOfMeshTris);

                SetMeshWrapper(lodLevel, meshWrapper, null);
                LODMeshes[lodLevel].SetEdgeVertInfo(newEdgeVerts);
                LODMeshes[lodLevel].SetOutOfMeshTris(newOutOfMeshTris);
            }
        }


        public int GetLODLevel_Distance(Vector3 cameraPos) {
            float distance = Vector3.Distance(cameraPos, tileCenterPos);

            int idx = LODLevels.Length - 1;
            int levelParam = tileSize / 2;

            while (true) {
                if (idx < 0) {
                    break;
                }
                if (levelParam >= distance) {
                    return LODLevels[idx];
                } else {
                    levelParam *= 2;
                    idx--;
                }
            }

            return 0;   // default level
        }

        public bool isShowing
        {
            get
            {
                return meshFilter != null && meshFilter.sharedMesh != null;
            }
        }

        public Mesh GetMesh(int curLODLevel, int fixDirection, LODSwitchMethod switchMethod)
        {
            if (curLODLevel < 0 || curLODLevel >= LODMeshes.Length)
            {
                DebugUtility.LogError("Wrong LOD level, can not get mesh", DebugPriority.Medium);
                return null;
            }
            if (LODMeshes[curLODLevel] == null)
            {
                return null;
            }

            Mesh mesh = null;
            if (switchMethod == LODSwitchMethod.Height)
            {
                mesh = LODMeshes[curLODLevel].GetMesh_LODHeight();
            }
            else if (switchMethod == LODSwitchMethod.Distance)
            {
                mesh = LODMeshes[curLODLevel].GetMesh_LODDistance(tileIdxX, tileIdxY, fixDirection);
            }
            if (mesh != null)
            {
                this.curLODLevel = curLODLevel;
            }
            return mesh;
        }

        public void SetMesh(Mesh mesh, Material mat) {
#if UNITY_EDITOR
            meshFilter.sharedMesh = mesh;
#else
            meshFilter.sharedMesh = mesh;
#endif
            renderer.sharedMaterial = mat;
        }

        public void SetMeshWrapper(int lodLevel, MeshWrapper meshWrapper, Material mat) {
            LODMeshes[lodLevel].SetMeshWrapper(meshWrapper);
        }
        
        
        #region Serialize

        public string GetTileInfo() {
            return $"{tileIdxX},{tileIdxY},{longitude},{latitude},{curLODLevel},{clusterStartPoint.ToStringFixed()}";
        }

        // 计算 WriteToBinary 会写出的字节数（�?WriteToBinary、ReadFromBinary 同步维护�?
        public int GetBinarySize() {
            return 5 * sizeof(int) + 3 * sizeof(float);
        }

        public void WriteToBinary(BinaryWriter writer)
        {
            WriteToBinary(writer, curLODLevel);
        }

        public void WriteToBinary(BinaryWriter writer, int lodLevel)
        {
            writer.Write(tileIdxX);
            writer.Write(tileIdxY);
            writer.Write(longitude);
            writer.Write(latitude);
            writer.Write(lodLevel);

            writer.Write(clusterStartPoint.x);
            writer.Write(clusterStartPoint.y);
            writer.Write(clusterStartPoint.z);
        }

        public void ReadFromBinary(BinaryReader reader) {
            tileIdxX = reader.ReadInt32();
            tileIdxY = reader.ReadInt32();
            longitude = reader.ReadInt32();
            latitude = reader.ReadInt32();
            curLODLevel = reader.ReadInt32();

            clusterStartPoint = new Vector3();
            clusterStartPoint.x = reader.ReadSingle();
            clusterStartPoint.y = reader.ReadSingle();
            clusterStartPoint.z = reader.ReadSingle();
        }

        #endregion


        #region Paint In Editor

        public List<Vector3> GetPointsInScope(Vector3 pos, float scope)
        {
            int maxLOD = LODMeshes.Length - 1;
            return LODMeshes[maxLOD].GetPointsInScope(pos, scope);
        }

        public void UpdatePaintPoints(List<Vector3> newPoints, List<Vector2Int> pointInTileIdx)
        {
            int maxLOD = LODMeshes.Length - 1;
            LODMeshes[maxLOD].UpdatePaintPoints(newPoints, pointInTileIdx);
        }

        #endregion

    }

}
