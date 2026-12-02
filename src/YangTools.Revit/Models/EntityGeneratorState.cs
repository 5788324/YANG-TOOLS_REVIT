using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace YangTools.Revit.Models
{
    public class EntityGeneratorState
    {
        public List<FamilyInstance> Profiles { get; set; } = new List<FamilyInstance>();
        public List<List<FamilyInstance>> ProfileGroups { get; set; } = new List<List<FamilyInstance>>();
        public string TemplatePath { get; set; } = "";

        public List<List<FamilyInstance>> GetEffectiveGroups()
        {
            if (ProfileGroups != null && ProfileGroups.Count > 0)
            {
                var valid = ProfileGroups
                    .Select(g => g.Where(p => p != null && p.IsValidObject).ToList())
                    .Where(g => g.Count >= 2)
                    .ToList();
                if (valid.Count > 0) return valid;
            }
            var single = Profiles.Where(p => p != null && p.IsValidObject).ToList();
            return single.Count >= 2 ? new List<List<FamilyInstance>> { single } : new List<List<FamilyInstance>>();
        }
        public string FamilyName { get; set; } = "GeneratedLoftFamily";
        public string MaterialName { get; set; } = "";
        public BuiltInCategory TargetCategory { get; set; } = BuiltInCategory.OST_GenericModel;
        public bool IsVoid { get; set; } = false;
        public bool CutWithVoids { get; set; } = false;
        public bool UseSegmentedStraightLoft { get; set; } = false;
        public ElementId TargetLevelId { get; set; } = ElementId.InvalidElementId;
        public string TargetLevelName { get; set; } = "";
    }
}
