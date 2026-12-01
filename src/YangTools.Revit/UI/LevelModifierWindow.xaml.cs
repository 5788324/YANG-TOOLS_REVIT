using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Autodesk.Revit.DB;

using YangTools.Revit.UI.Controls;

namespace YangTools.Revit.UI
{
    public partial class LevelModifierWindow : YangWindow
    {
        public Level SelectedLevel { get; private set; }
        public bool IsOk { get; private set; }

        public LevelModifierWindow(List<Level> levels, int elementCount)
        {
            ThemeHelper.InitializeWithTheme(this, InitializeComponent);
            ThemeHelper.ApplyToWindow(this);
            LevelComboBox.ItemsSource = levels;
            TargetLevelHint.Text = $"已选 {elementCount} 个图元。选择目标标高，保留原位置。";
        }

        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                this.DragMove();
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            IsOk = false;
            this.Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            IsOk = false;
            this.Close();
        }

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            if (LevelComboBox.SelectedItem is Level level)
            {
                SelectedLevel = level;
                IsOk = true;
                this.Close();
            }
            else
            {
                MessageBox.Show("请先选择一个标高。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }
}
