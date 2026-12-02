using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using YangTools.Revit.Core;
using YangTools.Revit.Models;
using YangTools.Revit.UI;

namespace YangTools.Revit.Commands
{
    [Transaction(TransactionMode.Manual)]
    [RibbonButton(
        panelName: "模型修改区", buttonText: "实体生成",
        tooltip: "由轮廓生成放样或拉伸实体。",
        largeIcon: "Icons/entity_generator_32.png", smallIcon: "Icons/entity_generator_16.png",
        usage: "使用：点击按钮，选取生成所需的轮廓族实例（或一键载入上次线性布置顺序），在窗口设置族名、类别、材质与标高后执行。\n注意：支持多条路径批量放样；执行前核对轮廓闭合、标高和偏移。")]
    public class EntityGeneratorCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            return RunInteractive(commandData.Application, null, ref message);
        }

        public static Result RunInteractive(
            UIApplication uiApp,
            List<List<FamilyInstance>>? preloadedGroups,
            ref string message)
        {
            try
            {
                UIDocument? uiDoc = uiApp.ActiveUIDocument;
                if (uiDoc == null)
                {
                    TaskDialog.Show("提示", "请先打开一个项目文档。");
                    return Result.Cancelled;
                }

                UserSettings settings = UserSettings.Load();
                var state = new EntityGeneratorState
                {
                    TemplatePath = settings.EntityGeneratorTemplatePath,
                    FamilyName = settings.EntityGeneratorFamilyName,
                    MaterialName = settings.EntityGeneratorMaterialName,
                    TargetLevelName = settings.EntityGeneratorLevelName,
                    IsVoid = settings.EntityGeneratorIsVoid,
                    CutWithVoids = settings.EntityGeneratorCutWithVoids,
                    UseSegmentedStraightLoft = settings.EntityGeneratorUseSegmentedLoft
                };
                if (settings.EntityGeneratorCategoryValue.HasValue &&
                    BuiltInCategoryHelper.TryFromInt64(settings.EntityGeneratorCategoryValue.Value, out BuiltInCategory storedCategory))
                {
                    state.TargetCategory = storedCategory;
                }

                if (preloadedGroups != null && preloadedGroups.Count > 0)
                {
                    state.ProfileGroups = preloadedGroups;
                    state.Profiles = preloadedGroups[0];
                }

                while (true)
                {
                    var window = new EntityGeneratorWindow(uiApp, state);
                    var helper = new System.Windows.Interop.WindowInteropHelper(window)
                    {
                        Owner = uiApp.MainWindowHandle
                    };

                    DiagnosticLog.WriteInfo("实体生成命令", "打开参数窗口");
                    bool? dialogResult = window.ShowDialog();
                    state = window.State;

                    if (window.Action == GeneratorDialogAction.SelectInput)
                    {
                        try
                        {
                            var references = uiDoc.Selection.PickObjects(
                                ObjectType.Element,
                                new ProfileFamilyInstanceFilter(),
                                "请按放样方向依次选择至少两个闭合轮廓族实例，再点击完成。");

                            var profiles = references
                                .Select(reference => uiDoc.Document.GetElement(reference) as FamilyInstance)
                                .Where(instance => instance != null)
                                .Cast<FamilyInstance>()
                                .ToList();

                            if (profiles.Count >= 2)
                            {
                                state.Profiles = profiles;
                                state.ProfileGroups = new List<List<FamilyInstance>> { profiles };
                            }
                            else
                            {
                                TaskDialog.Show("实体生成", "至少选择两个轮廓，本次未替换已有选择。");
                            }
                        }
                        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                        {
                        }

                        continue;
                    }

                    if (window.Action != GeneratorDialogAction.Generate || dialogResult != true)
                        return Result.Cancelled;

                    List<List<FamilyInstance>> groups = state.GetEffectiveGroups();
                    if (groups.Count == 0)
                        throw new InvalidOperationException("请至少选择两个轮廓实例进行放样。");

                    if (groups.Count == 1)
                    {
                        state.Profiles = groups[0];
                        EntityGeneratorEngine.Execute(uiApp, uiDoc.Document, state);
                        DiagnosticLog.WriteInfo("实体生成命令", "引擎执行成功");
                        TaskDialog.Show("完成", "Loft 实体族已生成并载入项目。");
                        return Result.Succeeded;
                    }

                    int okCount = 0;
                    var errors = new List<string>();
                    string baseName = string.IsNullOrWhiteSpace(state.FamilyName)
                        ? "GeneratedLoftFamily"
                        : state.FamilyName.Trim();

                    for (int i = 0; i < groups.Count; i++)
                    {
                        var perPath = new EntityGeneratorState
                        {
                            Profiles = groups[i],
                            TemplatePath = state.TemplatePath,
                            FamilyName = $"{baseName}_{i + 1:D2}",
                            MaterialName = state.MaterialName,
                            TargetCategory = state.TargetCategory,
                            IsVoid = state.IsVoid,
                            CutWithVoids = state.CutWithVoids,
                            UseSegmentedStraightLoft = state.UseSegmentedStraightLoft,
                            TargetLevelId = state.TargetLevelId,
                            TargetLevelName = state.TargetLevelName
                        };
                        try
                        {
                            EntityGeneratorEngine.Execute(uiApp, uiDoc.Document, perPath);
                            okCount++;
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"路径 {i + 1}: {ex.Message}");
                        }
                    }

                    string summary = $"批量 Loft 实体生成完成：成功 {okCount} / {groups.Count} 条路径。";
                    if (errors.Count > 0)
                        summary += "\n\n失败明细：\n" + string.Join("\n", errors.Take(5));
                    TaskDialog.Show("完成", summary);
                    return okCount > 0 ? Result.Succeeded : Result.Failed;
                }
            }
            catch (Exception ex)
            {
                string logPath = DiagnosticLog.WriteError("实体生成(Loft)", ex);
                TaskDialog.Show(
                    "实体生成失败",
                    $"Loft 生成未能确认完成；如载入或事务已经提交，请检查项目模型再重试。\n\n错误信息：{ex.Message}\n\n诊断日志：{(string.IsNullOrEmpty(logPath) ? "日志写入失败" : logPath)}");
                message = ex.ToString();
                return Result.Failed;
            }
        }

        private sealed class ProfileFamilyInstanceFilter : ISelectionFilter
        {
            public bool AllowElement(Element element) => element is FamilyInstance;
            public bool AllowReference(Reference reference, XYZ position) => false;
        }
    }
}
