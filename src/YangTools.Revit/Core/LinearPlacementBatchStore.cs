using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace YangTools.Revit.Core
{
    /// <summary>
    /// 按文档记录最近一次「沿线布置」生成的有序轮廓实例分组，
    /// 供用户用 Dynamo 或手动修改轮廓参数后，在「实体生成（Loft）」中一键按原路线顺序载入，
    /// 无需再次手动逐个点选轮廓。
    /// </summary>
    public sealed class LinearPlacementBatchRecord
    {
        public string DocumentKey { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public string SourceSummary { get; set; } = string.Empty;
        public List<List<long>> PathInstanceIds { get; set; } = new();
    }

    public static class LinearPlacementBatchStore
    {
        private static readonly object Sync = new();
        private static readonly Dictionary<string, LinearPlacementBatchRecord> ByDocument =
            new(StringComparer.OrdinalIgnoreCase);

        private static string GetDocKey(Document doc)
        {
            if (!string.IsNullOrWhiteSpace(doc.PathName))
                return doc.PathName;
            return $"{doc.Title}#{doc.GetHashCode()}";
        }

        public static void Save(Document doc, IReadOnlyList<IReadOnlyList<ElementId>> pathGroups, string sourceSummary)
        {
            if (doc == null || pathGroups == null) return;
            var groups = pathGroups
                .Select(g => g.Select(id => id.GetIdValue()).Where(v => v > 0).ToList())
                .Where(g => g.Count >= 2)
                .ToList();
            if (groups.Count == 0) return;

            string key = GetDocKey(doc);
            lock (Sync)
            {
                ByDocument[key] = new LinearPlacementBatchRecord
                {
                    DocumentKey = key,
                    CreatedAt = DateTime.Now,
                    SourceSummary = sourceSummary ?? string.Empty,
                    PathInstanceIds = groups
                };
            }
        }

        public static List<List<FamilyInstance>> ResolveValidGroups(Document doc)
        {
            var result = new List<List<FamilyInstance>>();
            if (doc == null) return result;

            LinearPlacementBatchRecord? record;
            lock (Sync)
            {
                ByDocument.TryGetValue(GetDocKey(doc), out record);
            }
            if (record == null) return result;

            foreach (List<long> idList in record.PathInstanceIds)
            {
                var group = new List<FamilyInstance>();
                foreach (long idVal in idList)
                {
                    if (doc.GetElement(ElementIdExtensions.CreateId(idVal)) is FamilyInstance fi && fi.IsValidObject)
                        group.Add(fi);
                }
                if (group.Count >= 2)
                    result.Add(group);
            }

            return result;
        }
    }
}
