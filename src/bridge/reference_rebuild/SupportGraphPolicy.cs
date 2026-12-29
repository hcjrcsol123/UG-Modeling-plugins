using System;
using System.Collections.Generic;

namespace NxSketchMcp.M2
{
    // Pure same-session topology predicate. Identifiers are transient inputs,
    // never persisted. Native identity, geometry, units and read-only auditing
    // remain the caller's responsibility.
    public static class V3SupportGraphPolicy
    {
        private static bool Exact(string[] actual, params string[] expected)
        {
            if (actual == null || actual.Length != expected.Length) return false;
            HashSet<string> a = new HashSet<string>(actual, StringComparer.Ordinal);
            HashSet<string> e = new HashSet<string>(expected, StringComparer.Ordinal);
            return a.Count == actual.Length && e.Count == expected.Length && a.SetEquals(e);
        }

        private static bool TryUniqueSet(string[] actual, out HashSet<string> result)
        {
            result = null;
            if (actual == null) return false;
            HashSet<string> set = new HashSet<string>(StringComparer.Ordinal);
            foreach (string item in actual)
                if (String.IsNullOrWhiteSpace(item) || !set.Add(item)) return false;
            result = set;
            return true;
        }

        private static bool ContainsNone(HashSet<string> set, params string[] forbidden)
        {
            foreach (string node in forbidden)
                if (set.Contains(node)) return false;
            return true;
        }

        public static bool IsSupported(string externalFeature, string externalPlane, string internalDatum,
            string sketch, string csys, string xform, string referencePlane, string scalar,
            string direction, string point, string[] externalParents, string[] externalChildren,
            string[] datumParents, string[] datumChildren, string[] sketchParents,
            string[] planeParents, string[] csysParents, string[] xformParents,
            string[] planeAncestors, string[] csysAncestors, string[] xformAncestors)
        {
            string[] nodes = new string[] { externalFeature, externalPlane, internalDatum, sketch,
                csys, xform, referencePlane, scalar, direction, point };
            HashSet<string> distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (string node in nodes)
                if (String.IsNullOrWhiteSpace(node) || !distinct.Add(node)) return false;

            if (!Exact(datumParents, externalFeature) ||
                !Exact(datumChildren, sketch) ||
                !Exact(sketchParents, internalDatum) ||
                !Exact(planeParents, externalFeature, externalPlane) ||
                !Exact(csysParents, xform) ||
                !Exact(xformParents, referencePlane, scalar, direction, point))
                return false;

            HashSet<string> extParents;
            HashSet<string> extChildren;
            HashSet<string> planeAnc;
            HashSet<string> xformAnc;
            HashSet<string> csysAnc;
            if (!TryUniqueSet(externalParents, out extParents) ||
                !TryUniqueSet(externalChildren, out extChildren) ||
                !TryUniqueSet(planeAncestors, out planeAnc) ||
                !TryUniqueSet(xformAncestors, out xformAnc) ||
                !TryUniqueSet(csysAncestors, out csysAnc))
                return false;

            // Allow parentless fixed or parent-bearing in-part datum planes,
            // and allow multiple dependent features referencing the same datum plane.
            if (extParents.Overlaps(distinct)) return false;
            if (!extChildren.Contains(internalDatum) || extChildren.Contains(externalFeature) ||
                extChildren.Overlaps(extParents))
                return false;

            // Keep parentless datum planes strictly closed; for parent-bearing
            // datum planes, allow upstream ancestors while rejecting downstream cycles.
            if (!planeAnc.Contains(externalFeature) || !planeAnc.Contains(externalPlane) ||
                !ContainsNone(planeAnc, internalDatum, sketch, csys, xform, referencePlane, scalar, direction, point))
                return false;
            if (extParents.Count == 0 && planeAnc.Count != 2) return false;

            // Scalar, direction and point are verified non-SO leaves by the caller,
            // so xform and csys closures must match planeAnc plus their direct edges exactly.
            HashSet<string> expectedXformAnc = new HashSet<string>(planeAnc, StringComparer.Ordinal);
            expectedXformAnc.Add(referencePlane);
            expectedXformAnc.Add(scalar);
            expectedXformAnc.Add(direction);
            expectedXformAnc.Add(point);
            if (!xformAnc.SetEquals(expectedXformAnc)) return false;

            HashSet<string> expectedCsysAnc = new HashSet<string>(expectedXformAnc, StringComparer.Ordinal);
            expectedCsysAnc.Add(xform);
            return csysAnc.SetEquals(expectedCsysAnc);
        }
    }
}
