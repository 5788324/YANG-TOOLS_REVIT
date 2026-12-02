using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Autodesk.Revit.DB;

namespace YangTools.Revit.UI
{
    public class LinearPlacementViewModel : INotifyPropertyChanged
    {
        public List<List<Curve>> PathGroups { get; set; } = new();

        public List<Curve>? ChainedCurves
        {
            get => PathGroups.Count > 0 ? PathGroups[0] : null;
            set
            {
                PathGroups = value != null && value.Count > 0
                    ? new List<List<Curve>> { value }
                    : new List<List<Curve>>();
            }
        }

        private string _pathInfoText = "未选择路线（支持框选多根线或从 DWG 图层导入）";
        public string PathInfoText
        {
            get => _pathInfoText;
            set { _pathInfoText = value; OnPropertyChanged(); }
        }

        private string _totalLengthDisplay = "总长: -- mm";
        public string TotalLengthDisplay
        {
            get => _totalLengthDisplay;
            set { _totalLengthDisplay = value; OnPropertyChanged(); }
        }

        private List<FamilySymbol> _availableSymbols = new();
        public List<FamilySymbol> AvailableSymbols
        {
            get => _availableSymbols;
            set { _availableSymbols = value; OnPropertyChanged(); }
        }

        private FamilySymbol? _selectedSymbol;
        public FamilySymbol? SelectedSymbol
        {
            get => _selectedSymbol;
            set { _selectedSymbol = value; OnPropertyChanged(); }
        }

        private List<Level> _availableLevels = new();
        public List<Level> AvailableLevels
        {
            get => _availableLevels;
            set { _availableLevels = value; OnPropertyChanged(); }
        }

        private Level? _selectedLevel;
        public Level? SelectedLevel
        {
            get => _selectedLevel;
            set
            {
                _selectedLevel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedLevelElevationDisplay));
            }
        }

        public string SelectedLevelElevationDisplay
        {
            get
            {
                if (SelectedLevel == null)
                    return "标高项目高程: --";

                double projectMm = SelectedLevel.ProjectElevation * 304.8;
                double displayMm = SelectedLevel.Elevation * 304.8;
                if (System.Math.Abs(projectMm - displayMm) <= 0.5)
                    return $"标高项目高程: {projectMm:F0} mm";

                return $"标高项目高程: {projectMm:F0} mm；显示高程: {displayMm:F0} mm";
            }
        }

        private bool _ignorePathZ = false;
        public bool IgnorePathZ
        {
            get => _ignorePathZ;
            set
            {
                if (_ignorePathZ == value) return;
                _ignorePathZ = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ElevationModeHint));
                OnPropertyChanged(nameof(StartElevationLabel));
            }
        }

        public string StartElevationLabel => IgnorePathZ ? "起点高程 (mm):" : "Z 附加偏移 (mm):";

        public string ElevationModeHint => IgnorePathZ
            ? "已勾选：忽略路径/DWG 自身 Z 值，首尾实例按基准标高 + 起终点高程线性插值。"
            : "默认保留路径/DWG 的实际 3D Z 坐标（适合三维多段线/道路坡道），可填 Z 附加偏移整体平移。";

        private double _startElevationMm;
        public double StartElevationMm
        {
            get => _startElevationMm;
            set { _startElevationMm = value; OnPropertyChanged(); }
        }

        private double _endElevationMm;
        public double EndElevationMm
        {
            get => _endElevationMm;
            set { _endElevationMm = value; OnPropertyChanged(); }
        }

        private double _offsetXMm;
        public double OffsetXMm
        {
            get => _offsetXMm;
            set { _offsetXMm = value; OnPropertyChanged(); }
        }

        private double _offsetYMm;
        public double OffsetYMm
        {
            get => _offsetYMm;
            set { _offsetYMm = value; OnPropertyChanged(); }
        }

        // ===== 曲线类型模式：多段线（墙/梁） vs 样条顺滑（道路/护栏） =====
        private bool _isPolylineMode = true;
        public bool IsPolylineMode
        {
            get => _isPolylineMode;
            set
            {
                if (_isPolylineMode == value) return;
                _isPolylineMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSplineMode));
            }
        }

        public bool IsSplineMode
        {
            get => !_isPolylineMode;
            set => IsPolylineMode = !value;
        }

        private bool _forcePolylineVertices = true;
        public bool ForcePolylineVertices
        {
            get => _forcePolylineVertices;
            set { _forcePolylineVertices = value; OnPropertyChanged(); }
        }

        private bool _miterCornerTangent = true;
        public bool MiterCornerTangent
        {
            get => _miterCornerTangent;
            set { _miterCornerTangent = value; OnPropertyChanged(); }
        }

        private bool _polylineVerticesOnly;
        public bool PolylineVerticesOnly
        {
            get => _polylineVerticesOnly;
            set { _polylineVerticesOnly = value; OnPropertyChanged(); }
        }

        private bool _useCornerFillet = true;
        public bool UseCornerFillet
        {
            get => _useCornerFillet;
            set
            {
                if (_useCornerFillet == value) return;
                _useCornerFillet = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(UseHermiteSpline));
            }
        }

        public bool UseHermiteSpline
        {
            get => !_useCornerFillet;
            set => UseCornerFillet = !value;
        }

        private double _filletRadiusMm = 3000;
        public double FilletRadiusMm
        {
            get => _filletRadiusMm;
            set { _filletRadiusMm = value; OnPropertyChanged(); }
        }

        // ===== 布置与细分模式 =====
        private bool _fullPathRange = true;
        public bool FullPathRange
        {
            get => _fullPathRange;
            set { _fullPathRange = value; OnPropertyChanged(); OnPropertyChanged(nameof(UseCustomRange)); }
        }

        public bool UseCustomRange => !_fullPathRange;

        private bool _isByDistance = true;
        public bool IsByDistance
        {
            get => _isByDistance;
            set
            {
                if (_isByDistance != value)
                {
                    _isByDistance = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsByParameter));
                    OnPropertyChanged(nameof(SpacingOrCountLabel));
                    OnPropertyChanged(nameof(StartPositionLabel));
                    OnPropertyChanged(nameof(EndPositionLabel));
                    if (_isByDistance)
                    {
                        StartValue = 0;
                        EndValue = 10000;
                        StepValue = 2000;
                    }
                    else
                    {
                        StartValue = 0;
                        EndValue = 1;
                        StepValue = 0.1;
                    }
                }
            }
        }

        public bool IsByParameter
        {
            get => !_isByDistance;
            set => IsByDistance = !value;
        }

        private bool _isBySpacing = true;
        public bool IsBySpacing
        {
            get => _isBySpacing;
            set
            {
                if (_isBySpacing != value)
                {
                    _isBySpacing = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsByCount));
                    OnPropertyChanged(nameof(SpacingOrCountLabel));
                    StepValue = _isBySpacing ? (IsByDistance ? 2000 : 0.1) : 10;
                }
            }
        }

        public bool IsByCount
        {
            get => !_isBySpacing;
            set => IsBySpacing = !value;
        }

        public string SpacingOrCountLabel => IsBySpacing
            ? (IsByDistance ? "间距 (mm):" : "比例步长 (0~1):")
            : "每条路径个数 (个):";

        public string StartPositionLabel => IsByDistance ? "起点距离 (mm):" : "起点比例 (0~1):";
        public string EndPositionLabel => IsByDistance ? "终点距离 (mm):" : "终点比例 (0~1):";

        private double _startValue = 0;
        public double StartValue
        {
            get => _startValue;
            set { _startValue = value; OnPropertyChanged(); }
        }

        private double _endValue = 10000;
        public double EndValue
        {
            get => _endValue;
            set { _endValue = value; OnPropertyChanged(); }
        }

        private double _stepValue = 2000;
        public double StepValue
        {
            get => _stepValue;
            set { _stepValue = value; OnPropertyChanged(); }
        }

        private bool _alignToCurve = true;
        public bool AlignToCurve
        {
            get => _alignToCurve;
            set { _alignToCurve = value; OnPropertyChanged(); }
        }

        private bool _keepVertical = true;
        public bool KeepVertical
        {
            get => _keepVertical;
            set { _keepVertical = value; OnPropertyChanged(); }
        }

        private bool _reversePath;
        public bool ReversePath
        {
            get => _reversePath;
            set { _reversePath = value; OnPropertyChanged(); }
        }

        private bool _includeRemainderEndpoint = true;
        public bool IncludeRemainderEndpoint
        {
            get => _includeRemainderEndpoint;
            set { _includeRemainderEndpoint = value; OnPropertyChanged(); }
        }

        private double _rotationOffset = 0;
        public double RotationOffset
        {
            get => _rotationOffset;
            set { _rotationOffset = value; OnPropertyChanged(); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
