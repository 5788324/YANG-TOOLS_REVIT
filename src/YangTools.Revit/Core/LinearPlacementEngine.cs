using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Interop;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using YangTools.Revit.UI;

namespace YangTools.Revit.Core
{
    public class LinearPlacementEngine
    {
        private const double MmPerFoot = 304.8;
        private const double MinCurveLengthFeet = 0.001;
        private const double ChainToleranceFeet = 0.005; // ~1.5 mm

        private readonly UIDocument _uidoc;
        private readonly Document _doc;

        public LinearPlacementEngine(UIDocument uidoc)
        {
            _uidoc = uidoc;
            _doc = uidoc.Document;
        }

        public List<Curve>? PickAndExtractCurves()
        {
            IList<Element> selectedElems = _uidoc.Selection.PickElementsByRectangle(
                new GenericCurveFilter(),
                "框选连续路线 (支持模型线、体量、CAD链接等)");
            if (selectedElems == null || selectedElems.Count == 0) return null;

            var allCurves = new List<Curve>();
            var geomOptions = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            foreach (Element elem in selectedElems)
            {
                GeometryElement? geom = elem.get_Geometry(geomOptions);
                if (geom != null)
                    ExtractCurves(geom, Transform.Identity, allCurves);
            }
            if (allCurves.Count == 0) return null;

            List<List<Curve>> groups = SortAndChainMultiPaths(allCurves);
            List<Curve> chained = groups[0];
            int omittedCount = allCurves.Count - chained.Count;
            if (omittedCount > 0)
                throw new InvalidOperationException(
                    $"路线未完全连接：共 {allCurves.Count} 段，仅 {chained.Count} 段成功连接，" +
                    $"另 {omittedCount} 段未连接。为防止静默遗漏，请重新选择完整连续路线。");

            return chained;
        }

        public List<List<Curve>>? PickAndExtractMultiPaths()
        {
            IList<Element> selectedElems = _uidoc.Selection.PickElementsByRectangle(
                new GenericCurveFilter(),
                "框选一根或多根路线（支持模型线、详图线、体量边线等，松手即提取）");
            if (selectedElems == null || selectedElems.Count == 0) return null;

            var allCurves = new List<Curve>();
            var geomOptions = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            foreach (Element elem in selectedElems)
            {
                GeometryElement? geom = elem.get_Geometry(geomOptions);
                if (geom != null)
                    ExtractCurves(geom, Transform.Identity, allCurves);
            }

            if (allCurves.Count == 0) return null;
            return SortAndChainMultiPaths(allCurves);
        }

        public (string DwgName, HashSet<string> SelectedLayers, List<List<Curve>> Paths)? PickDwgLayerPaths(IntPtr ownerHandle)
        {
            ImportInstance? dwg = _uidoc.Selection.GetElementIds()
                .Select(_doc.GetElement)
                .OfType<ImportInstance>()
                .FirstOrDefault();

            if (dwg == null)
            {
                Reference picked = _uidoc.Selection.PickObject(
                    ObjectType.Element,
                    new ImportInstanceOnlyFilter(),
                    "请选择一个导入或链接的 DWG 图纸");
                dwg = _doc.GetElement(picked.ElementId) as ImportInstance;
            }

            if (dwg == null) return null;

            var rawByLayer = new Dictionary<string, List<DwgPathEntity>>(StringComparer.OrdinalIgnoreCase);
            var options = new Options { ComputeReferences = false, IncludeNonVisibleObjects = false };
            GeometryElement? geom = dwg.get_Geometry(options);
            if (geom != null)
                CollectDwgPathEntities(geom, Transform.Identity, rawByLayer);

            if (rawByLayer.Count == 0)
                throw new InvalidOperationException("所选 DWG 中未识别到直线、圆弧、多段线、三维多段线或样条线。");

            var layerItems = rawByLayer
                .Select(kv => new DwgPathLayerItem
                {
                    LayerName = kv.Key,
                    ChainCount = kv.Value.Count,
                    ThreeDCount = kv.Value.Count(e => e.Is3D),
                    TotalSegments = kv.Value.Sum(e => e.Curves.Count)
                })
                .OrderByDescending(x => x.TotalSegments)
                .ThenBy(x => x.LayerName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            string dwgName = dwg.Category?.Name ?? dwg.Name ?? "DWG";
            var picker = new DwgLayerPickerWindow(dwgName, layerItems);
            if (ownerHandle != IntPtr.Zero)
                new WindowInteropHelper(picker).Owner = ownerHandle;

            if (picker.ShowDialog() != true || picker.SelectedLayers.Count == 0)
                return null;

            var paths = new List<List<Curve>>();
            var looseCurves = new List<Curve>();

            foreach (string layer in picker.SelectedLayers)
            {
                if (!rawByLayer.TryGetValue(layer, out List<DwgPathEntity>? entities)) continue;
                foreach (DwgPathEntity ent in entities)
                {
                    if (ent.IsPolyLine && ent.Curves.Count > 0)
                        paths.Add(ent.Curves);
                    else
                        looseCurves.AddRange(ent.Curves);
                }
            }

            if (looseCurves.Count > 0)
                paths.AddRange(SortAndChainMultiPaths(looseCurves));

            if (paths.Count == 0)
                throw new InvalidOperationException("所选图层未提取到有效长度的曲线段。");

            return (dwgName, picker.SelectedLayers, paths);
        }

        private sealed class DwgPathEntity
        {
            public bool IsPolyLine { get; set; }
            public bool Is3D { get; set; }
            public List<Curve> Curves { get; set; } = new();
        }

        private void CollectDwgPathEntities(
            GeometryElement geomElem,
            Transform currentTransform,
            Dictionary<string, List<DwgPathEntity>> byLayer)
        {
            foreach (GeometryObject obj in geomElem)
            {
                if (obj is GeometryInstance gi)
                {
                    GeometryElement? sym = gi.GetSymbolGeometry();
                    if (sym != null)
                        CollectDwgPathEntities(sym, currentTransform.Multiply(gi.Transform), byLayer);
                    continue;
                }

                string layer = ResolveLayerName(obj);

                if (obj is PolyLine poly)
                {
                    IList<XYZ> coords = poly.GetCoordinates();
                    if (coords == null || coords.Count < 2) continue;

                    var pts = new List<XYZ>(coords.Count);
                    foreach (XYZ raw in coords)
                    {
                        XYZ pt = currentTransform.OfPoint(raw);
                        if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(pt) > MinCurveLengthFeet)
                            pts.Add(pt);
                    }
                    if (pts.Count < 2) continue;

                    var segs = new List<Curve>(pts.Count - 1);
                    for (int i = 0; i < pts.Count - 1; i++)
                    {
                        if (pts[i].DistanceTo(pts[i + 1]) > MinCurveLengthFeet)
                            segs.Add(Line.CreateBound(pts[i], pts[i + 1]));
                    }
                    if (segs.Count == 0) continue;

                    double minZ = pts.Min(p => p.Z);
                    double maxZ = pts.Max(p => p.Z);
                    AddEntity(byLayer, layer, new DwgPathEntity
                    {
                        IsPolyLine = true,
                        Is3D = (maxZ - minZ) > (1.0 / MmPerFoot),
                        Curves = segs
                    });
                    continue;
                }

                if (obj is Curve curve && curve.IsBound && curve.Length > MinCurveLengthFeet)
                {
                    Curve worldCurve = curve.CreateTransformed(currentTransform);
                    XYZ p0 = worldCurve.GetEndPoint(0);
                    XYZ p1 = worldCurve.GetEndPoint(1);
                    XYZ mid = worldCurve.Evaluate(0.5, true);
                    double minZ = Math.Min(p0.Z, Math.Min(p1.Z, mid.Z));
                    double maxZ = Math.Max(p0.Z, Math.Max(p1.Z, mid.Z));

                    AddEntity(byLayer, layer, new DwgPathEntity
                    {
                        IsPolyLine = false,
                        Is3D = (maxZ - minZ) > (1.0 / MmPerFoot),
                        Curves = new List<Curve> { worldCurve }
                    });
                }
            }
        }

        private static void AddEntity(Dictionary<string, List<DwgPathEntity>> byLayer, string layer, DwgPathEntity entity)
        {
            if (!byLayer.TryGetValue(layer, out List<DwgPathEntity>? list))
            {
                list = new List<DwgPathEntity>();
                byLayer[layer] = list;
            }
            list.Add(entity);
        }

        private string ResolveLayerName(GeometryObject obj)
        {
            if (obj.GraphicsStyleId != null && obj.GraphicsStyleId != ElementId.InvalidElementId)
            {
                if (_doc.GetElement(obj.GraphicsStyleId) is GraphicsStyle gs &&
                    !string.IsNullOrWhiteSpace(gs.GraphicsStyleCategory?.Name))
                {
                    return gs.GraphicsStyleCategory.Name;
                }
            }
            return "(未分层)";
        }

        /// <summary>Only call inside the document-bound Revit ExternalEvent.</summary>
        public LinearPlacementResult ExecutePlacement(LinearPlacementRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (_doc.IsReadOnly) throw new InvalidOperationException("当前文档为只读，不能创建族实例。");
            if (request.Paths.Count == 0)
                throw new InvalidOperationException("请先拾取路线或导入 DWG 图层。");

            FamilySymbol symbol = _doc.GetElement(ElementIdExtensions.CreateId(request.SymbolId)) as FamilySymbol
                ?? throw new InvalidOperationException("所选族类型已失效，请重新选择。");
            Level targetLevel = _doc.GetElement(ElementIdExtensions.CreateId(request.LevelId)) as Level
                ?? throw new InvalidOperationException("所选基准标高已失效，请重新选择。");

            ValidateFinite(request.StartElevationMm, "起点高程/偏移");
            ValidateFinite(request.EndElevationMm, "终点高程");
            ValidateFinite(request.OffsetXMm, "X 轴偏移");
            ValidateFinite(request.OffsetYMm, "Y 轴偏移");
            ValidateFinite(request.StartValue, "布置起点");
            ValidateFinite(request.EndValue, "布置终点");
            ValidateFinite(request.StepValue, "布置间距或数量");
            ValidateFinite(request.RotationOffset, "旋转偏移");
            ValidateFinite(request.FilletRadiusMm, "倒圆角半径");

            var pathPlacements = new List<List<PlacementData>>();
            int totalExpectedCount = 0;
            const int maxTotalPlacements = 15000;

            if (request.Paths.Count == 1)
            {
                for (int i = 1; i < request.ChainedCurves.Count; i++)
                {
                    if (request.ChainedCurves[i - 1].GetEndPoint(1).DistanceTo(request.ChainedCurves[i].GetEndPoint(0)) > ChainToleranceFeet)
                        throw new InvalidOperationException("路径包含不连续曲线段，已阻止布置以免遗漏或跨越断点。");
                }
                List<PlacementData> singlePlacements = CalculatePlacements(request.ChainedCurves, request);
                if (singlePlacements.Count > 0)
                {
                    ApplyElevationProfile(singlePlacements, targetLevel, request);
                    pathPlacements.Add(singlePlacements);
                }
            }
            else
            {
                foreach (IReadOnlyList<Curve> rawPath in request.Paths)
                {
                    if (rawPath.Count == 0) continue;
                    if (rawPath.Any(curve => curve == null || !curve.IsBound || curve.Length <= MinCurveLengthFeet))
                        continue;

                    List<PlacementData> placements = CalculatePlacements(rawPath, request);
                    if (placements.Count == 0) continue;

                    ApplyElevationProfile(placements, targetLevel, request);
                    totalExpectedCount += placements.Count;
                    if (totalExpectedCount > maxTotalPlacements)
                        throw new InvalidOperationException($"预计总布置数超过 {maxTotalPlacements} 个上限，请增大间距或减少图层。");

                    pathPlacements.Add(placements);
                }
            }

            if (pathPlacements.Count == 0)
                throw new InvalidOperationException("没有计算出有效布置点，请检查路径、起点、终点和间距设置。");

            var createdIds = new List<ElementId>();
            var createdPathGroups = new List<IReadOnlyList<ElementId>>();
            var expectedPoints = new List<XYZ>();

            using (Transaction transaction = new Transaction(_doc, "线性布置族实例"))
            {
                if (transaction.Start() != TransactionStatus.Started)
                    throw new InvalidOperationException("无法启动线性布置事务，模型未修改。");
                try
                {
                    if (!symbol.IsActive)
                    {
                        symbol.Activate();
                        _doc.Regenerate();
                    }

                    foreach (List<PlacementData> placements in pathPlacements)
                    {
                        var groupIds = new List<ElementId>(placements.Count);
                        foreach (PlacementData data in placements)
                        {
                            FamilyInstance instance = FamilyPlacementHelper.CreateAtLevelRelativeElevation(
                                _doc, symbol, targetLevel, data.Point, data.RelativeElevationFeet, "线性布置");
                            if (request.AlignToCurve)
                                AlignInstanceToCurve(instance, data, request);
                            groupIds.Add(instance.Id);
                            createdIds.Add(instance.Id);
                            expectedPoints.Add(data.Point);
                        }
                        createdPathGroups.Add(groupIds.AsReadOnly());
                    }

                    TransactionStatus status = transaction.Commit();
                    if (status != TransactionStatus.Committed)
                        throw new InvalidOperationException($"线性布置事务未确认提交：{status}。");
                }
                catch (Exception writeError)
                {
                    if (transaction.GetStatus() == TransactionStatus.Started)
                    {
                        try
                        {
                            if (transaction.RollBack() != TransactionStatus.RolledBack)
                                throw new InvalidOperationException("事务未返回 RolledBack 状态。");
                        }
                        catch (Exception rollbackError)
                        {
                            throw new InvalidOperationException(
                                $"线性布置写入失败且回滚无法确认：{rollbackError.Message}；原始错误：{writeError.Message}", writeError);
                        }
                        throw new InvalidOperationException("线性布置失败，整批已回滚：" + writeError.Message, writeError);
                    }
                    throw new InvalidOperationException(
                        "线性布置事务结果无法确认，请先检查模型再重试：" + writeError.Message, writeError);
                }
            }

            // Record ordered profile groups for seamless EntityGenerator (Loft) reuse even after Dynamo/manual edits.
            LinearPlacementBatchStore.Save(_doc, createdPathGroups, request.SourceSummary);

            var result = new LinearPlacementResult
            {
                CreatedIds = createdIds.AsReadOnly(),
                CreatedPathGroups = createdPathGroups.AsReadOnly()
            };

            try
            {
                for (int i = 0; i < createdIds.Count; i++)
                {
                    ElementId id = createdIds[i];
                    FamilyInstance instance = _doc.GetElement(id) as FamilyInstance
                        ?? throw new InvalidOperationException($"提交后找不到实例 {id}。");
                    if (instance.GetTypeId() != symbol.Id)
                        throw new InvalidOperationException($"实例 {id} 的族类型与请求不一致。");
                    if (!(instance.Location is LocationPoint location))
                        throw new InvalidOperationException($"实例 {id} 没有可回读的位置。");
                    const double positionToleranceFeet = 1.0 / 304.8;
                    if (location.Point.DistanceTo(expectedPoints[i]) > positionToleranceFeet)
                        throw new InvalidOperationException($"实例 {id} 的真实位置与目标点偏差超过 1 mm。");
                }
                result.ReadbackConfirmed = true;
            }
            catch (Exception ex)
            {
                result.ReadbackWarning = "事务已提交，但实例回读无法确认：" + ex.Message;
            }

            return result;
        }

        private static List<Curve> PrepareEffectivePath(List<Curve> effective, LinearPlacementRequest request)
        {
            if (request.CurveMode != LinearPathCurveMode.SplineSmooth || effective.Count < 2)
                return effective;

            // Only smooth paths made of straight line segments (polylines); keep native arcs/splines intact.
            bool allLines = effective.All(c => c is Line);
            if (!allLines)
                return effective;

            if (request.SplineSmoothingMethod == LinearSplineSmoothingMethod.HermiteSpline)
            {
                Curve? spline = TryBuildHermiteSpline(effective);
                if (spline != null)
                    return new List<Curve> { spline };
            }

            double radiusFeet = Math.Max(10.0, request.FilletRadiusMm) / MmPerFoot;
            return BuildFilletedPolyline(effective, radiusFeet);
        }

        private static Curve? TryBuildHermiteSpline(List<Curve> lines)
        {
            var pts = new List<XYZ> { lines[0].GetEndPoint(0) };
            foreach (Curve c in lines)
            {
                XYZ end = c.GetEndPoint(1);
                if (pts[pts.Count - 1].DistanceTo(end) > MinCurveLengthFeet)
                    pts.Add(end);
            }
            if (pts.Count < 2) return null;
            if (pts.Count == 2) return Line.CreateBound(pts[0], pts[1]);

            try
            {
                return HermiteSpline.Create(pts, false);
            }
            catch
            {
                return null;
            }
        }

        private static List<Curve> BuildFilletedPolyline(List<Curve> lines, double radiusFeet)
        {
            var pts = new List<XYZ> { lines[0].GetEndPoint(0) };
            foreach (Curve c in lines)
            {
                XYZ end = c.GetEndPoint(1);
                if (pts[pts.Count - 1].DistanceTo(end) > MinCurveLengthFeet)
                    pts.Add(end);
            }
            if (pts.Count < 3) return lines;

            int n = pts.Count;
            var trimBefore = new double[n];
            var trimAfter = new double[n];
            var arcs = new Arc?[n];

            for (int i = 1; i < n - 1; i++)
            {
                XYZ a = pts[i - 1];
                XYZ b = pts[i];
                XYZ c = pts[i + 1];
                double len1 = a.DistanceTo(b);
                double len2 = b.DistanceTo(c);
                if (len1 <= MinCurveLengthFeet * 2 || len2 <= MinCurveLengthFeet * 2) continue;

                XYZ u1 = (b - a).Normalize();
                XYZ u2 = (c - b).Normalize();
                double dot = Math.Max(-1.0, Math.Min(1.0, u1.DotProduct(u2)));
                double deflectRad = Math.Acos(dot); // 0 = straight, pi = 180° reversal
                if (deflectRad < (1.0 * Math.PI / 180.0) || deflectRad > (175.0 * Math.PI / 180.0))
                    continue;

                double halfDeflect = deflectRad * 0.5;
                double tangentDist = radiusFeet * Math.Tan(halfDeflect);
                double maxAllowed = 0.45 * Math.Min(len1, len2);
                if (tangentDist > maxAllowed)
                    tangentDist = maxAllowed;
                if (tangentDist <= MinCurveLengthFeet) continue;

                XYZ t1 = b - u1 * tangentDist;
                XYZ t2 = b + u2 * tangentDist;

                XYZ inwardBisector = u2 - u1;
                if (inwardBisector.IsZeroLength()) continue;
                inwardBisector = inwardBisector.Normalize();

                double midOffset = tangentDist * Math.Tan(deflectRad * 0.25);
                XYZ arcMid = b + inwardBisector * midOffset;

                try
                {
                    arcs[i] = Arc.Create(t1, t2, arcMid);
                    trimBefore[i] = tangentDist;
                    trimAfter[i] = tangentDist;
                }
                catch
                {
                    arcs[i] = null;
                }
            }

            var result = new List<Curve>();
            for (int i = 0; i < n - 1; i++)
            {
                XYZ a = pts[i];
                XYZ b = pts[i + 1];
                XYZ dir = (b - a).Normalize();
                XYZ segStart = trimAfter[i] > 0 ? a + dir * trimAfter[i] : a;
                XYZ segEnd = trimBefore[i + 1] > 0 ? b - dir * trimBefore[i + 1] : b;

                if (segStart.DistanceTo(segEnd) > MinCurveLengthFeet)
                    result.Add(Line.CreateBound(segStart, segEnd));

                if (arcs[i + 1] != null)
                    result.Add(arcs[i + 1]!);
            }

            return result.Count > 0 ? result : lines;
        }

        private static void ValidateFinite(double value, string label)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw new InvalidOperationException(label + "必须是有限数字。");
        }

        private void ApplyElevationProfile(
            List<PlacementData> placements,
            Level targetLevel,
            LinearPlacementRequest request)
        {
            if (placements.Count == 0) return;

            double startRelativeFeet = request.StartElevationMm / MmPerFoot;
            double endRelativeFeet = request.EndElevationMm / MmPerFoot;
            double offsetXFeet = request.OffsetXMm / MmPerFoot;
            double offsetYFeet = request.OffsetYMm / MmPerFoot;

            if (!request.IgnorePathZ)
            {
                // Default: preserve actual 3D Z coordinates of the path/DWG + optional X/Y/Z offsets.
                for (int i = 0; i < placements.Count; i++)
                {
                    PlacementData data = placements[i];
                    double worldZ = data.Point.Z + startRelativeFeet;
                    data.Point = new XYZ(data.Point.X + offsetXFeet, data.Point.Y + offsetYFeet, worldZ);
                    data.RelativeElevationFeet = worldZ - targetLevel.ProjectElevation;
                }
                return;
            }

            double firstDistance = placements[0].DistanceAlongPath;
            double lastDistance = placements[placements.Count - 1].DistanceAlongPath;
            double distanceSpan = lastDistance - firstDistance;
            double relativeRise = endRelativeFeet - startRelativeFeet;
            double slopePerPathFoot = Math.Abs(distanceSpan) > 1e-9
                ? relativeRise / distanceSpan
                : 0.0;

            for (int i = 0; i < placements.Count; i++)
            {
                PlacementData data = placements[i];
                double ratio = placements.Count == 1 || Math.Abs(distanceSpan) <= 1e-9
                    ? 0.0
                    : (data.DistanceAlongPath - firstDistance) / distanceSpan;
                ratio = Math.Max(0.0, Math.Min(1.0, ratio));

                double relativeElevationFeet = startRelativeFeet + relativeRise * ratio;
                double worldZ = targetLevel.ProjectElevation + relativeElevationFeet;
                data.RelativeElevationFeet = relativeElevationFeet;
                data.Point = new XYZ(data.Point.X + offsetXFeet, data.Point.Y + offsetYFeet, worldZ);

                XYZ originalTangent = data.Tangent;
                XYZ profiledTangent = new XYZ(originalTangent.X, originalTangent.Y, slopePerPathFoot);
                if (!profiledTangent.IsZeroLength())
                    data.Tangent = profiledTangent.Normalize();
            }
        }

        private void AlignInstanceToCurve(
            FamilyInstance instance,
            PlacementData data,
            LinearPlacementRequest request)
        {
            XYZ tangent = data.Tangent;
            double offsetRad = request.RotationOffset * Math.PI / 180.0;

            if (request.KeepVertical)
            {
                tangent = new XYZ(tangent.X, tangent.Y, 0);
                tangent = tangent.IsZeroLength() ? XYZ.BasisX : tangent.Normalize();

                double angle = XYZ.BasisX.AngleOnPlaneTo(tangent, XYZ.BasisZ) + offsetRad;
                Line axis = Line.CreateBound(data.Point, data.Point + XYZ.BasisZ);
                ElementTransformUtils.RotateElement(_doc, instance.Id, axis, angle);
                return;
            }

            XYZ flatTangent = new XYZ(tangent.X, tangent.Y, 0);
            flatTangent = flatTangent.IsZeroLength() ? XYZ.BasisX : flatTangent.Normalize();

            double angleZ = XYZ.BasisX.AngleOnPlaneTo(flatTangent, XYZ.BasisZ) + offsetRad;
            Line axisZ = Line.CreateBound(data.Point, data.Point + XYZ.BasisZ);
            ElementTransformUtils.RotateElement(_doc, instance.Id, axisZ, angleZ);

            double pitchAngle = tangent.AngleTo(flatTangent);
            if (tangent.Z < 0) pitchAngle = -pitchAngle;
            if (Math.Abs(pitchAngle) <= 0.001) return;

            XYZ pitchAxisVec = XYZ.BasisZ.CrossProduct(flatTangent);
            if (pitchAxisVec.IsZeroLength()) return;

            Line pitchAxis = Line.CreateBound(data.Point, data.Point + pitchAxisVec.Normalize());
            ElementTransformUtils.RotateElement(_doc, instance.Id, pitchAxis, pitchAngle);
        }

        private void ExtractCurves(GeometryObject geomObj, Transform transform, List<Curve> curves)
        {
            if (geomObj is Curve curve)
            {
                if (curve.IsBound && curve.Length > MinCurveLengthFeet)
                    curves.Add(curve.CreateTransformed(transform));
            }
            else if (geomObj is GeometryElement geomElem)
            {
                foreach (GeometryObject gObj in geomElem)
                    ExtractCurves(gObj, transform, curves);
            }
            else if (geomObj is PolyLine polyLine)
            {
                IList<XYZ> points = polyLine.GetCoordinates();
                for (int i = 0; i < points.Count - 1; i++)
                {
                    XYZ p0 = transform.OfPoint(points[i]);
                    XYZ p1 = transform.OfPoint(points[i + 1]);
                    if (p0.DistanceTo(p1) > MinCurveLengthFeet)
                        curves.Add(Line.CreateBound(p0, p1));
                }
            }
            else if (geomObj is GeometryInstance geomInst)
            {
                GeometryElement? instGeom = geomInst.GetInstanceGeometry();
                if (instGeom != null)
                    ExtractCurves(instGeom, transform, curves);
            }
        }

        private static List<Curve> SortAndChainCurves(List<Curve> inputCurves)
        {
            List<List<Curve>> groups = SortAndChainMultiPaths(inputCurves);
            return groups.Count > 0 ? groups[0] : new List<Curve>();
        }

        private static List<List<Curve>> SortAndChainMultiPaths(List<Curve> inputCurves)
        {
            var chains = new List<List<Curve>>();
            var remaining = new List<Curve>(inputCurves);

            while (remaining.Count > 0)
            {
                Curve seed = remaining.OrderByDescending(c => c.Length).First();
                var chain = new List<Curve> { seed };
                remaining.Remove(seed);

                bool added = true;
                while (added && remaining.Count > 0)
                {
                    added = false;
                    XYZ currentStart = chain[0].GetEndPoint(0);
                    XYZ currentEnd = chain[chain.Count - 1].GetEndPoint(1);

                    for (int i = 0; i < remaining.Count; i++)
                    {
                        Curve c = remaining[i];
                        XYZ p0 = c.GetEndPoint(0);
                        XYZ p1 = c.GetEndPoint(1);

                        if (p0.DistanceTo(currentEnd) < ChainToleranceFeet)
                        {
                            chain.Add(c);
                            remaining.RemoveAt(i);
                            added = true;
                            break;
                        }
                        if (p1.DistanceTo(currentEnd) < ChainToleranceFeet)
                        {
                            chain.Add(c.CreateReversed());
                            remaining.RemoveAt(i);
                            added = true;
                            break;
                        }
                        if (p1.DistanceTo(currentStart) < ChainToleranceFeet)
                        {
                            chain.Insert(0, c);
                            remaining.RemoveAt(i);
                            added = true;
                            break;
                        }
                        if (p0.DistanceTo(currentStart) < ChainToleranceFeet)
                        {
                            chain.Insert(0, c.CreateReversed());
                            remaining.RemoveAt(i);
                            added = true;
                            break;
                        }
                    }
                }

                chains.Add(chain);
            }

            return chains;
        }

        private List<PlacementData> CalculatePlacements(IReadOnlyList<Curve> chainedCurves, LinearPlacementRequest request)
        {
            List<Curve> baseCurves = request.ReversePath
                ? chainedCurves.AsEnumerable().Reverse().Select(curve => curve.CreateReversed()).ToList()
                : chainedCurves.ToList();
            List<Curve> effectiveCurves = PrepareEffectivePath(baseCurves, request);
            double[] curveLengths = effectiveCurves.Select(c => c.Length).ToArray();
            double[] cumulativeLengths = new double[curveLengths.Length + 1];
            cumulativeLengths[0] = 0;
            for (int i = 0; i < curveLengths.Length; i++)
                cumulativeLengths[i + 1] = cumulativeLengths[i] + curveLengths[i];

            double totalLength = cumulativeLengths[curveLengths.Length];
            if (totalLength <= MinCurveLengthFeet || double.IsInfinity(totalLength))
                throw new InvalidOperationException("路线长度无效或过短。");

            double scale = request.IsByDistance ? 1.0 / MmPerFoot : totalLength;
            double trueStart = request.FullPathRange ? 0.0 : request.StartValue * scale;
            double trueEnd = request.FullPathRange ? totalLength : request.EndValue * scale;

            if (!request.FullPathRange)
            {
                if (!request.IsByDistance && (request.StartValue < 0 || request.EndValue > 1))
                    throw new InvalidOperationException("参数模式下，起点和终点必须位于 0～1 范围内。");
                if (trueStart < 0 || trueEnd > totalLength + 1e-6)
                    throw new InvalidOperationException("布置起终点超出路线有效长度。");
                if (trueEnd < trueStart)
                    throw new InvalidOperationException("终点必须不小于起点；反向布置请使用“反转路线首尾”。");
                trueEnd = Math.Min(trueEnd, totalLength);
            }

            var targetDistances = new List<double>();
            const int maxPlacements = 10000;

            bool verticesOnly = request.CurveMode == LinearPathCurveMode.Polyline && request.PolylineVerticesOnly;
            if (verticesOnly)
            {
                foreach (double vDist in cumulativeLengths)
                {
                    if (vDist >= trueStart - 1e-4 && vDist <= trueEnd + 1e-4)
                        targetDistances.Add(Math.Min(Math.Max(vDist, trueStart), trueEnd));
                }
                if (targetDistances.Count == 0)
                {
                    targetDistances.Add(trueStart);
                    if (trueEnd - trueStart > MinCurveLengthFeet) targetDistances.Add(trueEnd);
                }
            }
            else
            {
                int numPoints;
                double trueStep;
                if (request.IsBySpacing)
                {
                    trueStep = request.StepValue * scale;
                    if (trueStep <= MinCurveLengthFeet || double.IsInfinity(trueStep))
                        throw new InvalidOperationException("布置间距必须大于约 0.305 mm。");
                    double estimatedCount = Math.Floor((trueEnd - trueStart) / trueStep + 1e-9) + 1;
                    if (estimatedCount > maxPlacements)
                        throw new InvalidOperationException($"预计布置 {estimatedCount:F0} 个实例，超过单次 {maxPlacements} 个上限，请增大间距。");
                    numPoints = (int)estimatedCount;
                }
                else
                {
                    if (request.StepValue < 1 || request.StepValue > maxPlacements
                        || Math.Abs(request.StepValue - Math.Round(request.StepValue)) > 1e-8)
                        throw new InvalidOperationException($"固定数量必须是 1～{maxPlacements} 的整数。");
                    numPoints = (int)Math.Round(request.StepValue);
                    if (numPoints > 1 && trueEnd - trueStart <= MinCurveLengthFeet)
                        throw new InvalidOperationException("固定数量大于 1 时，起终点距离必须大于约 0.305 mm。");
                    trueStep = numPoints == 1 ? 0 : (trueEnd - trueStart) / (numPoints - 1);
                }

                double lastPlacedDistance = double.NaN;
                for (int i = 0; i < numPoints; i++)
                {
                    double distance = Math.Min(trueStart + i * trueStep, trueEnd);
                    targetDistances.Add(distance);
                    lastPlacedDistance = distance;
                }

                if (request.IsBySpacing
                    && request.IncludeRemainderEndpoint
                    && (double.IsNaN(lastPlacedDistance) || trueEnd - lastPlacedDistance > 0.0001))
                {
                    if (targetDistances.Count >= maxPlacements)
                        throw new InvalidOperationException($"包含终点后数量超过 {maxPlacements} 个实例上限。");
                    targetDistances.Add(trueEnd);
                }

                // Polyline mode: force interior vertices so corners are never clipped off in Loft.
                if (request.CurveMode == LinearPathCurveMode.Polyline && request.ForcePolylineVertices)
                {
                    for (int k = 1; k < cumulativeLengths.Length - 1; k++)
                    {
                        double vDist = cumulativeLengths[k];
                        if (vDist > trueStart + 0.001 && vDist < trueEnd - 0.001)
                            targetDistances.Add(vDist);
                    }
                }
            }

            // Sort and deduplicate stations within 1 mm
            targetDistances.Sort();
            var deduped = new List<double>(targetDistances.Count);
            double dedupTol = 1.0 / MmPerFoot;
            foreach (double d in targetDistances)
            {
                if (deduped.Count == 0 || d - deduped[deduped.Count - 1] > dedupTol)
                    deduped.Add(d);
            }

            var dataList = new List<PlacementData>(deduped.Count);
            if (dataList.Count >= maxPlacements)
                throw new InvalidOperationException($"包含终点后数量超过 {maxPlacements} 个实例上限。");
            bool useMiter = request.CurveMode == LinearPathCurveMode.Polyline && request.MiterCornerTangent;

            foreach (double distance in deduped)
            {
                double cappedDistance = Math.Min(Math.Max(distance, 0.0), totalLength);

                // Check if this station sits right on an interior corner vertex
                int cornerIdx = -1;
                if (useMiter && effectiveCurves.Count > 1)
                {
                    for (int k = 1; k < cumulativeLengths.Length - 1; k++)
                    {
                        if (Math.Abs(cappedDistance - cumulativeLengths[k]) <= dedupTol)
                        {
                            cornerIdx = k;
                            break;
                        }
                    }
                }

                if (cornerIdx > 0)
                {
                    Curve prevCurve = effectiveCurves[cornerIdx - 1];
                    Curve nextCurve = effectiveCurves[cornerIdx];
                    XYZ point = nextCurve.GetEndPoint(0);
                    XYZ tIn = prevCurve.ComputeDerivatives(1.0, true).BasisX.Normalize();
                    XYZ tOut = nextCurve.ComputeDerivatives(0.0, true).BasisX.Normalize();
                    XYZ bisector = tIn + tOut;
                    XYZ tangent = bisector.IsZeroLength() ? tOut : bisector.Normalize();

                    dataList.Add(new PlacementData
                    {
                        Point = point,
                        Tangent = tangent,
                        DistanceAlongPath = cappedDistance
                    });
                    continue;
                }

                int curveIdx = effectiveCurves.Count - 1;
                for (int j = 0; j < cumulativeLengths.Length - 1; j++)
                {
                    if (cappedDistance >= cumulativeLengths[j]
                        && cappedDistance <= cumulativeLengths[j + 1] + 0.0001)
                    {
                        curveIdx = j;
                        break;
                    }
                }

                Curve targetCurve = effectiveCurves[curveIdx];
                double localLength = cappedDistance - cumulativeLengths[curveIdx];
                double localParam = GetNormalizedParameterAtArcLength(targetCurve, localLength);

                XYZ pt = targetCurve.Evaluate(localParam, true);
                XYZ tan = targetCurve.ComputeDerivatives(localParam, true).BasisX;
                if (tan.IsZeroLength())
                    throw new InvalidOperationException("路线出现零切向量，无法确定实例方向。");
                tan = tan.Normalize();

                dataList.Add(new PlacementData
                {
                    Point = pt,
                    Tangent = tan,
                    DistanceAlongPath = cappedDistance
                });
            }

            return dataList;
        }

        private static double GetNormalizedParameterAtArcLength(Curve curve, double targetLength)
        {
            if (targetLength <= 0) return 0.0;
            if (targetLength >= curve.Length - 1e-5) return 1.0;

            if (curve is Line || curve is Arc)
                return targetLength / curve.Length;

            int steps = 200;
            double[] dists = new double[steps + 1];
            dists[0] = 0;
            XYZ prevPt = curve.Evaluate(0.0, true);
            for (int i = 1; i <= steps; i++)
            {
                XYZ pt = curve.Evaluate(i / (double)steps, true);
                dists[i] = dists[i - 1] + prevPt.DistanceTo(pt);
                prevPt = pt;
            }

            double totalNumLen = dists[steps];
            double targetNumLen = targetLength / curve.Length * totalNumLen;

            for (int i = 0; i < steps; i++)
            {
                if (targetNumLen >= dists[i] && targetNumLen <= dists[i + 1])
                {
                    double segmentLen = dists[i + 1] - dists[i];
                    double fraction = segmentLen < 1e-9 ? 0 : (targetNumLen - dists[i]) / segmentLen;
                    return (i + fraction) / steps;
                }
            }

            return 1.0;
        }
    }

    public class PlacementData
    {
        public XYZ Point { get; set; } = XYZ.Zero;
        public XYZ Tangent { get; set; } = XYZ.BasisX;
        public double DistanceAlongPath { get; set; }
        public double RelativeElevationFeet { get; set; }
    }

    public class GenericCurveFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
        {
            if (elem.Category == null) return false;
            return elem is CurveElement || elem is ImportInstance || elem is FamilyInstance || elem is DirectShape ||
                   elem.Category.Id.GetIdValue() == (long)BuiltInCategory.OST_Mass;
        }

        public bool AllowReference(Reference reference, XYZ position) => true;
    }

    public sealed class ImportInstanceOnlyFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is ImportInstance;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }
}
