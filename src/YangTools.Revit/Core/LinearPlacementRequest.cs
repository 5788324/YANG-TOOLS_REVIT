using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using YangTools.Revit.UI;

namespace YangTools.Revit.Core
{
    public enum LinearPathCurveMode
    {
        /// <summary>多段线模式（墙、梁、箱涵等）：保留折点棱角，可选角平分线朝向或仅放顶点。</summary>
        Polyline,
        /// <summary>样条顺滑模式（道路、路缘石、护栏等）：转弯处自动倒圆角或样条拟合，保持曲线连续顺滑。</summary>
        SplineSmooth
    }

    public enum LinearSplineSmoothingMethod
    {
        /// <summary>折点倒圆角（道路最稳、不甩尾）。</summary>
        CornerFillet,
        /// <summary>Hermite 样条过点拟合。</summary>
        HermiteSpline
    }

    /// <summary>
    /// Immutable values captured when placement is requested.
    /// Supports both single-path and multi-path batches, polyline vs spline smoothing, and 3D path Z preservation.
    /// </summary>
    public sealed class LinearPlacementRequest
    {
        public IReadOnlyList<IReadOnlyList<Curve>> Paths { get; private set; } = new List<IReadOnlyList<Curve>>();
        public IReadOnlyList<Curve> ChainedCurves => Paths.Count > 0 ? Paths[0] : Array.Empty<Curve>();
        public long SymbolId { get; private set; }
        public long LevelId { get; private set; }
        public bool IgnorePathZ { get; private set; }
        public double StartElevationMm { get; private set; }
        public double EndElevationMm { get; private set; }
        public double OffsetXMm { get; private set; }
        public double OffsetYMm { get; private set; }
        public double StartValue { get; private set; }
        public double EndValue { get; private set; }
        public double StepValue { get; private set; }
        public bool IsByDistance { get; private set; }
        public bool IsBySpacing { get; private set; }
        public bool FullPathRange { get; private set; }
        public bool AlignToCurve { get; private set; }
        public bool KeepVertical { get; private set; }
        public bool ReversePath { get; private set; }
        public bool IncludeRemainderEndpoint { get; private set; }
        public double RotationOffset { get; private set; }

        // Curve & corner strategy
        public LinearPathCurveMode CurveMode { get; private set; } = LinearPathCurveMode.Polyline;
        public bool ForcePolylineVertices { get; private set; } = true;
        public bool MiterCornerTangent { get; private set; } = true;
        public bool PolylineVerticesOnly { get; private set; }
        public LinearSplineSmoothingMethod SplineSmoothingMethod { get; private set; } = LinearSplineSmoothingMethod.CornerFillet;
        public double FilletRadiusMm { get; private set; } = 3000.0;
        public string SourceSummary { get; private set; } = string.Empty;

        public static LinearPlacementRequest Create(
            IReadOnlyList<Curve> chainedCurves, long symbolId, long levelId,
            double startElevationMm, double endElevationMm,
            double startValue, double endValue, double stepValue,
            bool isByDistance, bool isBySpacing,
            bool alignToCurve, bool keepVertical, bool reversePath,
            bool includeRemainderEndpoint, double rotationOffset)
        {
            if (chainedCurves == null || chainedCurves.Count == 0)
                throw new InvalidOperationException("请先拾取连续路径。");
            return CreateMulti(
                new List<IReadOnlyList<Curve>> { chainedCurves.ToList().AsReadOnly() },
                symbolId, levelId,
                ignorePathZ: true, startElevationMm, endElevationMm,
                startValue, endValue, stepValue,
                isByDistance, isBySpacing, fullPathRange: false,
                alignToCurve, keepVertical, reversePath,
                includeRemainderEndpoint, rotationOffset,
                LinearPathCurveMode.Polyline, forcePolylineVertices: false,
                miterCornerTangent: false, polylineVerticesOnly: false,
                LinearSplineSmoothingMethod.CornerFillet, 3000.0, string.Empty);
        }

        public static LinearPlacementRequest CreateMulti(
            IReadOnlyList<IReadOnlyList<Curve>> paths, long symbolId, long levelId,
            bool ignorePathZ, double startElevationMm, double endElevationMm,
            double startValue, double endValue, double stepValue,
            bool isByDistance, bool isBySpacing, bool fullPathRange,
            bool alignToCurve, bool keepVertical, bool reversePath,
            bool includeRemainderEndpoint, double rotationOffset,
            LinearPathCurveMode curveMode, bool forcePolylineVertices,
            bool miterCornerTangent, bool polylineVerticesOnly,
            LinearSplineSmoothingMethod splineSmoothingMethod, double filletRadiusMm,
            string sourceSummary,
            double offsetXMm = 0.0, double offsetYMm = 0.0)
        {
            if (paths == null || paths.Count == 0 || paths.All(p => p == null || p.Count == 0))
                throw new InvalidOperationException("请先拾取路径或选择 DWG 图层。");
            if (symbolId <= 0 || levelId <= 0)
                throw new InvalidOperationException("请选择有效族类型与基准标高。");

            var cleanPaths = paths
                .Where(p => p != null && p.Count > 0)
                .Select(p => (IReadOnlyList<Curve>)p.ToList().AsReadOnly())
                .ToList()
                .AsReadOnly();

            return new LinearPlacementRequest
            {
                Paths = cleanPaths,
                SymbolId = symbolId,
                LevelId = levelId,
                IgnorePathZ = ignorePathZ,
                StartElevationMm = startElevationMm,
                EndElevationMm = endElevationMm,
                OffsetXMm = offsetXMm,
                OffsetYMm = offsetYMm,
                StartValue = startValue,
                EndValue = endValue,
                StepValue = stepValue,
                IsByDistance = isByDistance,
                IsBySpacing = isBySpacing,
                FullPathRange = fullPathRange,
                AlignToCurve = alignToCurve,
                KeepVertical = keepVertical,
                ReversePath = reversePath,
                IncludeRemainderEndpoint = includeRemainderEndpoint,
                RotationOffset = rotationOffset,
                CurveMode = curveMode,
                ForcePolylineVertices = forcePolylineVertices,
                MiterCornerTangent = miterCornerTangent,
                PolylineVerticesOnly = polylineVerticesOnly,
                SplineSmoothingMethod = splineSmoothingMethod,
                FilletRadiusMm = filletRadiusMm,
                SourceSummary = sourceSummary ?? string.Empty
            };
        }

        public static LinearPlacementRequest Capture(LinearPlacementViewModel model)
        {
            if (model == null) throw new ArgumentNullException(nameof(model));
            if (model.SelectedSymbol == null) throw new InvalidOperationException("请选择族类型。");
            if (model.SelectedLevel == null) throw new InvalidOperationException("请选择基准标高。");

            var paths = model.PathGroups != null && model.PathGroups.Count > 0
                ? model.PathGroups.Select(p => (IReadOnlyList<Curve>)p.AsReadOnly()).ToList()
                : (model.ChainedCurves != null && model.ChainedCurves.Count > 0
                    ? new List<IReadOnlyList<Curve>> { model.ChainedCurves.AsReadOnly() }
                    : new List<IReadOnlyList<Curve>>());

            return CreateMulti(
                paths,
                model.SelectedSymbol.Id.GetIdValue(), model.SelectedLevel.Id.GetIdValue(),
                model.IgnorePathZ, model.StartElevationMm, model.EndElevationMm,
                model.StartValue, model.EndValue, model.StepValue,
                model.IsByDistance, model.IsBySpacing, model.FullPathRange,
                model.AlignToCurve, model.KeepVertical, model.ReversePath,
                model.IncludeRemainderEndpoint, model.RotationOffset,
                model.IsSplineMode ? LinearPathCurveMode.SplineSmooth : LinearPathCurveMode.Polyline,
                model.ForcePolylineVertices,
                model.MiterCornerTangent,
                model.PolylineVerticesOnly,
                model.UseHermiteSpline ? LinearSplineSmoothingMethod.HermiteSpline : LinearSplineSmoothingMethod.CornerFillet,
                model.FilletRadiusMm,
                model.PathInfoText,
                model.OffsetXMm,
                model.OffsetYMm);
        }
    }

    /// <summary>Created only after the model transaction commits.</summary>
    public sealed class LinearPlacementResult
    {
        public IReadOnlyList<ElementId> CreatedIds { get; internal set; } = new List<ElementId>();
        public IReadOnlyList<IReadOnlyList<ElementId>> CreatedPathGroups { get; internal set; } = new List<IReadOnlyList<ElementId>>();
        public int CreatedCount => CreatedIds.Count;
        public int PathCount => CreatedPathGroups.Count;
        public bool ReadbackConfirmed { get; internal set; }
        public string ReadbackWarning { get; internal set; } = string.Empty;
    }
}
