using System;
using System.Collections.Generic;
using NXOpen;

namespace NxSketchMcp.M2
{
    internal static class NxFeatureNameHelper
    {
        internal static void Apply(NXObject target, string featureName)
        {
            if (target != null && !String.IsNullOrEmpty(featureName))
                target.SetName(featureName);
        }

        internal static void ApplySketch(Sketch sketch, string featureName)
        {
            if (sketch != null && sketch.Feature != null && !String.IsNullOrEmpty(featureName))
                sketch.Feature.SetName(featureName);
        }

        internal static void AddNameIfPresent(IDictionary<string, object> record, string name)
        {
            if (record != null && !String.IsNullOrEmpty(name))
                record["name"] = name;
        }
    }
}
