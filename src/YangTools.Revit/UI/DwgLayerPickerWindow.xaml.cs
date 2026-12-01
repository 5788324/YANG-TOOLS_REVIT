using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using YangTools.Revit.UI.Controls;

namespace YangTools.Revit.UI
{
    public sealed class DwgPathLayerItem : INotifyPropertyChanged
    {
        public string LayerName { get; set; } = "(未分层)";
        public int ChainCount { get; set; }
        public int ThreeDCount { get; set; }
        public int TotalSegments { get; set; }
        public string ThreeDTag => ThreeDCount > 0 ? $"含 3D ({ThreeDCount})" : "2D";

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public partial class DwgLayerPickerWindow : YangWindow
    {
        private readonly List<DwgPathLayerItem> _allItems;

        public HashSet<string> SelectedLayers { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

        public DwgLayerPickerWindow(string dwgName, IReadOnlyList<DwgPathLayerItem> layers)
        {
            ThemeHelper.InitializeWithTheme(this, InitializeComponent);
            ThemeHelper.ApplyToWindow(this);

            DwgTitleText.Text = $"DWG：{dwgName}（{layers.Count} 层）";
            _allItems = layers.ToList();
            if (_allItems.Count > 0 && !_allItems.Any(x => x.IsSelected))
                _allItems[0].IsSelected = true;

            LayerGrid.ItemsSource = _allItems;
            UpdateSummary();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string kw = (SearchBox.Text ?? string.Empty).Trim();
            LayerGrid.ItemsSource = string.IsNullOrEmpty(kw)
                ? _allItems
                : _allItems.Where(x => x.LayerName.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        }

        private IEnumerable<DwgPathLayerItem> VisibleItems() =>
            LayerGrid.ItemsSource as IEnumerable<DwgPathLayerItem> ?? _allItems;

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in VisibleItems()) item.IsSelected = true;
            UpdateSummary();
        }

        private void SelectNone_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in VisibleItems()) item.IsSelected = false;
            UpdateSummary();
        }

        private void InvertSelection_Click(object sender, RoutedEventArgs e)
        {
            foreach (var item in VisibleItems()) item.IsSelected = !item.IsSelected;
            UpdateSummary();
        }

        private void Selection_Changed(object sender, RoutedEventArgs e) => UpdateSummary();

        private void UpdateSummary()
        {
            int layers = _allItems.Count(x => x.IsSelected);
            int segs = _allItems.Where(x => x.IsSelected).Sum(x => x.TotalSegments);
            SummaryText.Text = layers == 0
                ? "请至少勾选 1 个图层。"
                : $"已选 {layers} 个图层，共 {segs} 段几何。";
            ConfirmButton.IsEnabled = layers > 0;
        }

        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            SelectedLayers = _allItems
                .Where(x => x.IsSelected)
                .Select(x => x.LayerName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (SelectedLayers.Count == 0) return;
            DialogResult = true;
        }
    }
}
