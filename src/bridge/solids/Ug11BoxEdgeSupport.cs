using System;
using System.Collections.Generic;
using System.Text;
using NXOpen.Features;
using NXOpen;
using NXOpen.UF;
using NxSketchMcp.M2;

internal sealed class Ug11BoxEdge
{
    internal Edge Edge;
    internal string Id;
    internal string Tag;
    internal int Axis;
    internal double[] A;
    internal double[] B;
}

internal static class Ug11BoxEdgeSupport
{
    internal const double CoordinateToleranceMm = 1e-6;
    internal const double AxisAlignmentTolerance = 1e-8;

    internal static bool Near(double a, double b)
    {
        return Ug11P2ReadSupport.IsFinite(a) && Ug11P2ReadSupport.IsFinite(b) &&
            Math.Abs(a - b) <= CoordinateToleranceMm;
    }

    internal static double[] Point(Point3d p)
    {
        return new double[]
        {
            Ug11P2ReadSupport.CleanZero(p.X),
            Ug11P2ReadSupport.CleanZero(p.Y),
            Ug11P2ReadSupport.CleanZero(p.Z)
        };
    }

    internal static bool SamePoint(double[] a, double[] b)
    {
        if (a == null || b == null || a.Length != 3 || b.Length != 3)
            return false;
        for (int i = 0; i < 3; i++)
        {
            if (!Near(a[i], b[i])) return false;
        }
        return true;
    }

    internal static double[] Corner(double[] box, int ax, int j, int k, int a, int b, int side)
    {
        double[] p = new double[3];
        p[ax] = box[ax + 3 * side];
        p[j] = box[j + 3 * a];
        p[k] = box[k + 3 * b];
        return p;
    }

    internal static bool IsSelected(List<Ug11BoxEdge> selectedEdges, double[] box, int j, int k, int a, int b)
    {
        if (selectedEdges == null || box == null || box.Length != 6) return false;
        foreach (Ug11BoxEdge e in selectedEdges)
        {
            if (e != null && e.A != null &&
                Near(e.A[j], box[j + 3 * a]) && Near(e.A[k], box[k + 3 * b]))
                return true;
        }
        return false;
    }

    private static void Reject(string message)
    {
        throw new M2ModelException("UNSUPPORTED_EDGE_BLEND_GEOMETRY", message);
    }

    internal static double[] ExactAxisAlignedBoundingBox(Body body)
    {
        if (body == null)
            throw new M2ModelException("UNSUPPORTED_BODY", "target body is required");
        UFSession uf = UFSession.GetUFSession();
        double[] corner = new double[3];
        double[] distances = new double[3];
        double[,] directions = new double[3, 3];
        uf.Modl.AskBoundingBoxExact(body.Tag, Tag.Null, corner, directions, distances);
        double[] box = new double[] { corner[0], corner[1], corner[2], corner[0], corner[1], corner[2] };
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                double delta = directions[i, j] * distances[i];
                if (delta < 0.0) box[j] += delta; else box[j + 3] += delta;
            }
        }
        for (int i = 0; i < 6; i++)
            box[i] = Ug11P2ReadSupport.CleanZero(box[i]);
        return box;
    }

    internal static List<Ug11BoxEdge> Preflight(Body body, string[] ids, double maxOffset, out double[] box, string offsetLabel = "radius")
    {
        if (body == null || !body.IsSolidBody)
            throw new M2ModelException("UNSUPPORTED_BODY", "target must be a solid box");
        box = ExactAxisAlignedBoundingBox(body);
        for (int i = 0; i < 3; i++)
        {
            if (!Ug11P2ReadSupport.IsFinite(box[i]) || !Ug11P2ReadSupport.IsFinite(box[i + 3]) ||
                box[i + 3] - box[i] <= CoordinateToleranceMm)
                Reject("box dimensions must be finite and positive");
        }

        Face[] faces = body.GetFaces();
        Edge[] edges = body.GetEdges();
        if (faces == null || edges == null || faces.Length != 6 || edges.Length != 12)
            Reject("target must be a complete unmodified rectangular box");

        UFSession uf = UFSession.GetUFSession();
        HashSet<string> faceSides = new HashSet<string>(StringComparer.Ordinal);
        foreach (Face face in faces)
        {
            if (face == null) Reject("box contains a null face");
            int t, n;
            double r, rd;
            double[] p = new double[3];
            double[] d = new double[3];
            double[] fb = new double[6];
            uf.Modl.AskFaceData(face.Tag, out t, p, d, fb, out r, out rd, out n);
            Edge[] faceEdges = face.GetEdges();
            if (t != UFConstants.UF_MODL_PLANAR_FACE || faceEdges == null || faceEdges.Length != 4)
                Reject("box must have six four-edge planar faces");
            int axis = -1;
            for (int i = 0; i < 3; i++)
            {
                if (Math.Abs(Math.Abs(d[i]) - 1.0) < AxisAlignmentTolerance)
                    axis = i;
            }
            if (axis < 0)
                Reject("box faces must be world-axis aligned");
            string side = axis + ":" + (Near(p[axis], box[axis]) ? "lo" : Near(p[axis], box[axis + 3]) ? "hi" : "invalid");
            if (side.EndsWith("invalid", StringComparison.Ordinal) || !faceSides.Add(side))
                Reject("box face positions are ambiguous");
            for (int i = 0; i < 3; i++)
            {
                if (i != axis && (!Near(fb[i], box[i]) || !Near(fb[i + 3], box[i + 3])))
                    Reject("box face bounds differ from the target bounds");
            }
        }

        Dictionary<string, List<Ug11BoxEdge>> byId =
            new Dictionary<string, List<Ug11BoxEdge>>(StringComparer.Ordinal);
        HashSet<string> segments = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, int> corners = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Edge edge in edges)
        {
            if (edge == null) Reject("box contains a null edge");
            Face[] adjFaces = edge.GetFaces();
            if (edge.SolidEdgeType != Edge.EdgeType.Linear || adjFaces == null || adjFaces.Length != 2)
                Reject("box edges must be straight and have two adjacent faces");
            Point3d pa, pb;
            edge.GetVertices(out pa, out pb);
            double[] a = Point(pa);
            double[] b = Point(pb);
            int axis = -1;
            string ka = "";
            string kb = "";
            for (int i = 0; i < 3; i++)
            {
                bool al = Near(a[i], box[i]);
                bool ah = Near(a[i], box[i + 3]);
                bool bl = Near(b[i], box[i]);
                bool bh = Near(b[i], box[i + 3]);
                if ((!al && !ah) || (!bl && !bh))
                    Reject("box edges must join box vertices");
                ka += ah ? "1" : "0";
                kb += bh ? "1" : "0";
                if (!Near(a[i], b[i]))
                {
                    if (axis >= 0) Reject("box edges must follow one world axis");
                    axis = i;
                }
            }
            if (axis < 0) Reject("degenerate box edge");
            string segment = String.CompareOrdinal(ka, kb) < 0 ? ka + kb : kb + ka;
            if (!segments.Add(segment))
                Reject("duplicate box edge");
            foreach (string k in new string[] { ka, kb })
            {
                int c;
                corners.TryGetValue(k, out c);
                corners[k] = c + 1;
            }
            Ug11BoxEdge item = new Ug11BoxEdge
            {
                Edge = edge,
                Id = Ug11P2ReadSupport.RequiredJournalId(edge, "box edge"),
                Tag = edge.Tag.ToString(),
                Axis = axis,
                A = a,
                B = b
            };
            List<Ug11BoxEdge> list;
            if (!byId.TryGetValue(item.Id, out list))
            {
                list = new List<Ug11BoxEdge>();
                byId.Add(item.Id, list);
            }
            list.Add(item);
        }

        if (corners.Count != 8)
            Reject("box must have exactly eight vertices");
        foreach (int c in corners.Values)
        {
            if (c != 3) Reject("box vertex adjacency differs");
        }

        if (ids == null || ids.Length == 0)
            throw new M2ModelException("INVALID_REQUEST", "at least one edge ID is required");

        List<Ug11BoxEdge> selected = new List<Ug11BoxEdge>();
        int selectedAxis = -1;
        foreach (string id in ids)
        {
            List<Ug11BoxEdge> list = null;
            if (String.IsNullOrWhiteSpace(id) || !byId.TryGetValue(id, out list) || list.Count != 1)
                Reject("each edge ID must uniquely identify an edge of the target");
            Ug11BoxEdge item = list[0];
            if (selectedAxis < 0) selectedAxis = item.Axis;
            else if (selectedAxis != item.Axis) Reject("selected edges must be parallel");
            selected.Add(item);
        }

        string label = String.IsNullOrWhiteSpace(offsetLabel) ? "radius" : offsetLabel;
        for (int i = 0; i < 3; i++)
        {
            if (i != selectedAxis && box[i + 3] - box[i] <= 2.0 * maxOffset + CoordinateToleranceMm)
                Reject(label + " must be less than half each transverse box dimension");
        }
        return selected;
    }

    internal static string ExtractEdgeTopologicalPrefix(string edgeId)
    {
        if (String.IsNullOrWhiteSpace(edgeId)) return null;
        int braceIndex = edgeId.IndexOf('{');
        if (braceIndex == 0) return null;
        if (braceIndex < 0) return edgeId;
        int prefixLength = (braceIndex > 0 && edgeId[braceIndex - 1] == ' ') ? braceIndex - 1 : braceIndex;
        if (prefixLength <= 0) return null;
        string prefix = edgeId.Substring(0, prefixLength);
        return String.IsNullOrWhiteSpace(prefix) ? null : prefix;
    }

    internal static bool BoxVolumeMatches(double boxVolume, double? priorVolumeMm3)
    {
        if (!Ug11P2ReadSupport.IsFinite(boxVolume) || boxVolume <= 0.0 ||
            !priorVolumeMm3.HasValue || !Ug11P2ReadSupport.IsFinite(priorVolumeMm3.Value) ||
            priorVolumeMm3.Value <= 0.0)
            return false;
        return Math.Abs(priorVolumeMm3.Value - boxVolume) <= Math.Max(1e-5, boxVolume * 1e-7);
    }

    internal static bool PreExistingModelStatePreserved(
        string operation, string targetBodyId,
        string newFeatureId,
        Feature liveFeature,
        Dictionary<string, object> definition,
        List<string> affectedBodyIds,
        List<object> expressionsBefore,
        List<object> expressionsAfter,
        List<object> featuresBefore,
        List<object> featuresAfter,
        List<object> sketchesBefore,
        List<object> sketchesAfter,
        string curvesSignatureBefore,
        string curvesSignatureAfter,
        Dictionary<string, object> existingBooleansBefore,
        Dictionary<string, object> existingBooleansAfter,
        Dictionary<string, object> existingChamfersBefore,
        Dictionary<string, object> existingChamfersAfter,
        Dictionary<string, object> existingEdgeBlendsBefore,
        Dictionary<string, object> existingEdgeBlendsAfter,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (String.IsNullOrEmpty(targetBodyId) || String.IsNullOrEmpty(newFeatureId) ||
            definition == null || expressionsBefore == null || expressionsAfter == null ||
            featuresBefore == null || featuresAfter == null || sketchesBefore == null || sketchesAfter == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "pre-commit or post-commit " + operation + " preservation snapshots are unavailable");
            return false;
        }

        List<object> errors = new List<object>();

        // 1. Expressions: all existing expressions preserved, and every new expression is proved owned/used by the new feature.
        Dictionary<string, object> newExpressionRows = new Dictionary<string, object>(StringComparer.Ordinal);
        HashSet<string> oldExprNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (object value in expressionsBefore)
        {
            Dictionary<string, object> row = value as Dictionary<string, object>;
            string name = Ug11BooleanSupport.ReadString(row, "name");
            if (row == null || String.IsNullOrEmpty(name))
            {
                errors.Add("old_expression_identity");
                continue;
            }
            string norm = name.Normalize(NormalizationForm.FormC);
            if (!oldExprNames.Add(norm))
                errors.Add("old_expression_duplicate:" + norm);
        }
        foreach (object value in expressionsAfter)
        {
            Dictionary<string, object> row = value as Dictionary<string, object>;
            string name = Ug11BooleanSupport.ReadString(row, "name");
            if (row == null || String.IsNullOrEmpty(name))
            {
                errors.Add("expression_identity");
                continue;
            }
            string norm = name.Normalize(NormalizationForm.FormC);
            if (!oldExprNames.Contains(norm))
                newExpressionRows[norm] = row;
        }

        List<Dictionary<string, object>> nativeExpressions = definition.ContainsKey("feature_expressions")
            ? definition["feature_expressions"] as List<Dictionary<string, object>> : null;
        HashSet<string> provedNames = new HashSet<string>(StringComparer.Ordinal);
        if (nativeExpressions == null)
        {
            errors.Add("native_expression_evidence");
        }
        else
        {
            foreach (Dictionary<string, object> row in nativeExpressions)
            {
                if (row == null) { errors.Add("native_expression_null"); continue; }
                string rawName = Ug11BooleanSupport.ReadString(row, "name");
                string name = String.IsNullOrEmpty(rawName) ? null : rawName.Normalize(NormalizationForm.FormC);
                if (String.IsNullOrEmpty(name) || !newExpressionRows.ContainsKey(name))
                    continue;
                string[] users = row.ContainsKey("user_feature_ids") ? row["user_feature_ids"] as string[] : null;
                string owner = row.ContainsKey("owner_feature_id") ? row["owner_feature_id"] as string : null;
                if (users == null || users.Length != 1 ||
                    !String.Equals(users[0], newFeatureId, StringComparison.Ordinal) ||
                    (owner != null && !String.Equals(owner, newFeatureId, StringComparison.Ordinal)))
                {
                    errors.Add("expression_ownership:" + name);
                }
                else
                {
                    provedNames.Add(name);
                }
            }
        }
        if (!provedNames.SetEquals(newExpressionRows.Keys))
            errors.Add("new_expression_set");

        List<object> expectedNewExpressions = new List<object>();
        foreach (string name in Ug11ExtrudeSupport.SortedStrings(provedNames))
            expectedNewExpressions.Add(newExpressionRows[name]);

        bool expressionsPreserved;
        List<object> newExpressions;
        Dictionary<string, object> expressionEvidence = Ug11ExtrudeSupport.PreserveExpressionRecords(
            expressionsBefore, expressionsAfter, expectedNewExpressions, out expressionsPreserved, out newExpressions);
        if (!expressionsPreserved) errors.Add("existing_expressions_changed");

        // 2. Curves signature exact match.
        bool curvesPreserved = String.Equals(curvesSignatureBefore, curvesSignatureAfter, StringComparison.Ordinal);
        if (!curvesPreserved) errors.Add("curves_changed");

        // 3. Features, target owners, parent whitelist, dependencies, inverse child echo.
        Dictionary<string, Dictionary<string, object>> oldById =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        HashSet<string> targetOwners = new HashSet<string>(StringComparer.Ordinal);
        foreach (object value in featuresBefore)
        {
            Dictionary<string, object> row = value as Dictionary<string, object>;
            string id = Ug11BooleanSupport.ReadString(row, "journal_id");
            if (row == null || String.IsNullOrEmpty(id) || oldById.ContainsKey(id))
            {
                errors.Add("old_feature_record");
                continue;
            }
            oldById.Add(id, row);
            if (Ug11BooleanSupport.ReadStringList(row, "body_ids").Contains(targetBodyId))
                targetOwners.Add(id);
        }
        if (existingBooleansBefore != null)
        {
            foreach (KeyValuePair<string, object> entry in existingBooleansBefore)
            {
                Dictionary<string, object> oldDef = entry.Value as Dictionary<string, object>;
                if (oldDef == null) continue;
                if (Ug11BooleanSupport.ReadStringArrayOrList(oldDef, "output_body_ids").Contains(targetBodyId))
                    targetOwners.Add(entry.Key);
            }
        }

        Dictionary<string, Dictionary<string, object>> newById =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        HashSet<string> added = new HashSet<string>(StringComparer.Ordinal);
        foreach (object value in featuresAfter)
        {
            Dictionary<string, object> row = value as Dictionary<string, object>;
            string id = Ug11BooleanSupport.ReadString(row, "journal_id");
            if (row == null || String.IsNullOrEmpty(id) || newById.ContainsKey(id))
            {
                errors.Add("new_feature_record");
                continue;
            }
            newById.Add(id, row);
            if (!oldById.ContainsKey(id))
            {
                if (!added.Add(id) || !String.Equals(id, newFeatureId, StringComparison.Ordinal))
                    errors.Add("unexpected_feature:" + id);
            }
        }
        if (added.Count != 1 || !added.Contains(newFeatureId))
            errors.Add("new_feature_set");

        Dictionary<string, object> newFeature;
        newById.TryGetValue(newFeatureId, out newFeature);
        List<string> declaredExprList = Ug11BooleanSupport.ReadStringList(newFeature, "expression_ids");
        HashSet<string> declaredExprSet = new HashSet<string>(declaredExprList, StringComparer.Ordinal);
        if (newFeature == null || declaredExprList.Count != declaredExprSet.Count || !declaredExprSet.SetEquals(provedNames))
            errors.Add("new_" + operation + "_expression_ids");

        List<string> actualParentList = Ug11BooleanSupport.ReadStringList(newFeature, "parent_ids");
        HashSet<string> actualParents = new HashSet<string>(actualParentList, StringComparer.Ordinal);
        if (actualParentList.Count != actualParents.Count || actualParents.Count == 0)
            errors.Add("invalid_" + operation + "_parents");
        bool targetLinked = false;
        foreach (string parent in actualParents)
        {
            if (!targetOwners.Contains(parent))
                errors.Add("unexpected_parent:" + parent);
            else
                targetLinked = true;
        }
        if (!targetLinked)
            errors.Add("target_parent_unproven");

        if (liveFeature != null)
        {
            Feature[] liveParents = liveFeature.GetParents();
            if (liveParents == null)
            {
                errors.Add("live_parents_null");
            }
            else
            {
                HashSet<string> liveParentIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (Feature p in liveParents)
                {
                    if (p == null || String.IsNullOrEmpty(p.JournalIdentifier))
                        errors.Add("live_parent_invalid");
                    else
                        liveParentIds.Add(p.JournalIdentifier);
                }
                if (!liveParentIds.SetEquals(actualParents))
                    errors.Add("live_parents_mismatch_snapshot");
            }
        }

        // Exact FEATURE_PARENT dependency edges.
        Dictionary<string, int> afterEdges = Ug11BooleanSupport.CountParentDependencyEdges(featuresAfter);
        Dictionary<string, int> beforeEdges = Ug11BooleanSupport.CountParentDependencyEdges(featuresBefore);
        foreach (KeyValuePair<string, int> edge in beforeEdges)
        {
            int count;
            if (!afterEdges.TryGetValue(edge.Key, out count) || count < edge.Value)
                errors.Add("existing_dependency_removed");
            else
                afterEdges[edge.Key] = count - edge.Value;
        }
        HashSet<string> addedParentSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, int> remaining in afterEdges)
        {
            if (remaining.Value <= 0) continue;
            if (remaining.Value != 1)
            {
                errors.Add("duplicate_added_dependency");
                continue;
            }
            string[] parts = remaining.Key.Split('\u001f');
            if (parts.Length != 3 ||
                !String.Equals(parts[0], "FEATURE_PARENT", StringComparison.Ordinal) ||
                !String.Equals(parts[2], newFeatureId, StringComparison.Ordinal) ||
                !actualParents.Contains(parts[1]) ||
                !addedParentSources.Add(parts[1]))
            {
                errors.Add("unexpected_dependency");
            }
        }
        if (!addedParentSources.SetEquals(actualParents))
            errors.Add("parent_dependencies_incomplete");

        HashSet<string> affectedSet = new HashSet<string>(affectedBodyIds ?? new List<string>(), StringComparer.Ordinal);
        List<object> inverseChildEchoRows = new List<object>();
        bool inverseChildEchoObservedAny = false;
        foreach (KeyValuePair<string, Dictionary<string, object>> entry in oldById)
        {
            string id = entry.Key;
            Dictionary<string, object> prior = entry.Value;
            Dictionary<string, object> current;
            if (!newById.TryGetValue(id, out current))
            {
                errors.Add("missing_feature:" + id);
                continue;
            }
            bool owner = targetOwners.Contains(id);
            if (!Ug11BooleanSupport.FeatureCorePreservedForBoolean(prior, current, owner, targetBodyId, newFeatureId))
                errors.Add("changed_feature:" + id);

            List<string> oldChildren = Ug11BooleanSupport.ReadStringList(prior, "child_ids");
            oldChildren.Sort(StringComparer.Ordinal);
            List<string> newChildren = Ug11BooleanSupport.ReadStringList(current, "child_ids");
            newChildren.Sort(StringComparer.Ordinal);
            HashSet<string> oldChildSet = new HashSet<string>(oldChildren, StringComparer.Ordinal);
            HashSet<string> newChildSet = new HashSet<string>(newChildren, StringComparer.Ordinal);
            foreach (string child in oldChildSet)
            {
                if (!newChildSet.Contains(child))
                    errors.Add("removed_child:" + id);
            }
            foreach (string child in newChildSet)
            {
                if (!oldChildSet.Contains(child) && (!owner || !String.Equals(child, newFeatureId, StringComparison.Ordinal)))
                    errors.Add("unexpected_child:" + id);
            }
            if (owner && actualParents.Contains(id))
            {
                bool echoed = newChildSet.Contains(newFeatureId);
                bool inverseEcho = !echoed && Ug11P2ReadSupport.StringListsEqual(oldChildren, newChildren);
                inverseChildEchoObservedAny = inverseChildEchoObservedAny || inverseEcho;
                inverseChildEchoRows.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", id },
                    { "declared_parent", true },
                    { "native_inverse_child_echo_observed", inverseEcho },
                    { "before_child_ids", Ug11P2ReadSupport.ObjectStrings(oldChildren) },
                    { "actual_child_ids", Ug11P2ReadSupport.ObjectStrings(newChildren) }
                });
            }

            if (owner)
            {
                HashSet<string> oldBodies = new HashSet<string>(Ug11BooleanSupport.ReadStringList(prior, "body_ids"), StringComparer.Ordinal);
                HashSet<string> newBodies = new HashSet<string>(Ug11BooleanSupport.ReadStringList(current, "body_ids"), StringComparer.Ordinal);
                foreach (string body in oldBodies)
                {
                    if (!String.Equals(body, targetBodyId, StringComparison.Ordinal) && !newBodies.Contains(body))
                        errors.Add("removed_unrelated_body:" + id);
                }
                foreach (string body in newBodies)
                {
                    if (!oldBodies.Contains(body) && !affectedSet.Contains(body))
                        errors.Add("unexpected_body:" + id);
                }
            }
        }

        // 4. Sketches preserved (allow target-body domain/face refresh ONLY on targetBodyId).
        bool sketchesPreserved;
        Dictionary<string, object> sketchEvidence = Ug11BooleanSupport.PreserveBooleanSketchRecords(
            sketchesBefore, sketchesAfter, targetBodyId, out sketchesPreserved);
        if (!sketchesPreserved) errors.Add("sketches_changed");

        // 5. Pre-existing boolean, chamfer and edge blend definitions preserved.
        HashSet<string> emptySet = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> targetSet = new HashSet<string>(StringComparer.Ordinal);
        targetSet.Add(targetBodyId);
        Dictionary<string, object> existingBooleansEvidence;
        bool existingBooleansOk = Ug11BooleanSupport.PreExistingBooleanDefinitionsPreserved(
            existingBooleansBefore, existingBooleansAfter, targetOwners, emptySet,
            targetSet, affectedBodyIds, out existingBooleansEvidence);
        if (!existingBooleansOk) errors.Add("existing_booleans_changed");

        bool existingChamfersOk = Ug11ChamferSupport.ChamferDefinitionsEqual(existingChamfersBefore, existingChamfersAfter, false);
        if (!existingChamfersOk) errors.Add("existing_chamfers_changed");

        bool existingEdgeBlendsOk = Ug11EdgeBlendSupport.PreExistingEdgeBlendDefinitionsPreserved(
            existingEdgeBlendsBefore, existingEdgeBlendsAfter);
        if (!existingEdgeBlendsOk) errors.Add("existing_edge_blends_changed");

        bool ok = errors.Count == 0;
        evidence.Add("status", ok ? "VERIFIED" : "MISMATCH");
        evidence.Add("errors", errors);
        evidence.Add("owned_expression_names", Ug11P2ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(provedNames)));
        evidence.Add("existing_expressions_preserved", expressionEvidence);
        evidence.Add("existing_part_curves_preserved", curvesPreserved);
        evidence.Add("existing_sketches_preserved", sketchEvidence);
        evidence.Add("existing_booleans_preserved", existingBooleansEvidence);
        evidence.Add("existing_chamfers_preserved", existingChamfersOk);
        evidence.Add("existing_edge_blends_preserved", existingEdgeBlendsOk);
        evidence.Add("new_feature_id", newFeatureId);
        evidence.Add("new_expressions", newExpressions);
        evidence.Add("native_inverse_child_echo_observed", inverseChildEchoObservedAny);
        evidence.Add("native_inverse_child_echo_diagnostics", inverseChildEchoRows);
        return ok;
    }

#if UG11_NATIVE_TRIAL || UG11_DIRECT
    internal static Ug11MirrorBaseline CaptureMirrorBaseline(Session session, Part part)
    {
        SortedDictionary<string, M2NxBridge.Ug11TagIndependentMirrorDefinition> defs =
            M2NxBridge.Ug11FeatureMirrorFactory.CaptureTagIndependentMirrorDefinitions(
                session, UFSession.GetUFSession(), part);
        HashSet<string> tags = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, string> prints = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, object>> details =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (M2NxBridge.Ug11TagIndependentMirrorDefinition def in defs.Values)
        {
            if (def == null) continue;
            Dictionary<string, object> map = def.ToMap();
            object rawBodyId;
            string bodyId = (map != null && map.TryGetValue("body_id", out rawBodyId)) ? rawBodyId as string : null;
            if (String.IsNullOrWhiteSpace(bodyId)) continue;
            Body body = null;
            try
            {
                body = Ug11P2ReadSupport.FindBody(part, bodyId);
            }
            catch (M2ModelException ex)
            {
                if (!String.Equals(ex.Code, "BODY_NOT_FOUND", StringComparison.Ordinal)) throw;
            }
            if (body == null) continue;
            string tag = body.Tag.ToString();
            if (tags.Add(tag))
            {
                Dictionary<string, object> detail = Ug11ExtrudeSupport.CaptureAuditedBodyGeometry(part, body);
                details.Add(tag, detail);
                prints.Add(tag, F12BodyGeometrySnapshot.Canonical(detail));
            }
        }
        return new Ug11MirrorBaseline
        {
            Definitions = defs,
            OutputBodyTags = tags,
            Prints = prints,
            Details = details
        };
    }

    internal static Ug11MirrorBaseline TryCaptureMirrorBaseline(Session session, Part part, Func<Exception, bool> isUnknown)
    {
        try
        {
            return CaptureMirrorBaseline(session, part);
        }
        catch (Exception ex)
        {
            if (isUnknown != null && isUnknown(ex)) throw;
            return null;
        }
    }

    internal static bool MirrorBaselinesEqual(Ug11MirrorBaseline before, Ug11MirrorBaseline after)
    {
        return before != null && after != null &&
            before.OutputBodyTags != null && after.OutputBodyTags != null &&
            before.OutputBodyTags.SetEquals(after.OutputBodyTags) &&
            M2NxBridge.Ug11FeatureMirrorSupport.MirrorDefinitionsEqual(before.Definitions, after.Definitions, false);
    }

    internal static HashSet<string> BystanderMirrorTags(
        Ug11MirrorBaseline baseline,
        string targetBodyTag,
        string[] toolBodyTags,
        List<Ug11BodyMeasure> affectedBodies)
    {
        HashSet<string> tags = baseline == null || baseline.OutputBodyTags == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(baseline.OutputBodyTags, StringComparer.Ordinal);
        if (!String.IsNullOrEmpty(targetBodyTag)) tags.Remove(targetBodyTag);
        if (toolBodyTags != null)
        {
            foreach (string toolTag in toolBodyTags)
                if (!String.IsNullOrEmpty(toolTag)) tags.Remove(toolTag);
        }
        if (affectedBodies != null)
        {
            foreach (Ug11BodyMeasure body in affectedBodies)
                if (body != null && !String.IsNullOrEmpty(body.TagText)) tags.Remove(body.TagText);
        }
        return tags;
    }

    internal static Dictionary<string, string> ExcludeMirrorTags(
        Dictionary<string, string> source,
        HashSet<string> excluded)
    {
        if (source == null || excluded == null || excluded.Count == 0) return source;
        return Ug11BooleanSupport.FilterMap(source, excluded);
    }

    internal static bool CompareFingerprintsWithMirrors(
        Dictionary<string, string> beforeFp,
        Dictionary<string, string> afterFp,
        Ug11MirrorBaseline beforeMirror,
        Ug11MirrorBaseline afterMirror,
        HashSet<string> allowedMirrorTags,
        out Dictionary<string, object> evidence)
    {
        if (allowedMirrorTags == null || allowedMirrorTags.Count == 0)
            return Ug11ExtrudeSupport.BodyFingerprintsEqual(beforeFp, afterFp, out evidence);
        return M2NxBridge.Ug11FeatureMirrorSupport.MirrorBodyPrintsCompare(
            beforeFp, afterFp,
            beforeMirror == null ? null : beforeMirror.Details,
            afterMirror == null ? null : afterMirror.Details,
            allowedMirrorTags, out evidence);
    }

    internal static bool CompareSelectedMirrorPrints(
        Ug11MirrorBaseline beforeMirror,
        Ug11MirrorBaseline afterMirror,
        HashSet<string> selectedTags,
        out Dictionary<string, object> evidence)
    {
        if (selectedTags == null || selectedTags.Count == 0)
        {
            evidence = new Dictionary<string, object>(StringComparer.Ordinal) { { "status", "VERIFIED" } };
            return true;
        }
        Dictionary<string, string> beforeFiltered = FilterInclude(beforeMirror == null ? null : beforeMirror.Prints, selectedTags);
        Dictionary<string, string> afterFiltered = FilterInclude(afterMirror == null ? null : afterMirror.Prints, selectedTags);
        bool compareOk = M2NxBridge.Ug11FeatureMirrorSupport.MirrorBodyPrintsCompare(
            beforeFiltered, afterFiltered,
            beforeMirror == null ? null : beforeMirror.Details,
            afterMirror == null ? null : afterMirror.Details,
            selectedTags, out evidence);
        return compareOk && beforeFiltered.Count == selectedTags.Count && afterFiltered.Count == selectedTags.Count;
    }

    private static Dictionary<string, string> FilterInclude(Dictionary<string, string> source, HashSet<string> included)
    {
        Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source == null || included == null) return result;
        foreach (KeyValuePair<string, string> entry in source)
            if (included.Contains(entry.Key)) result[entry.Key] = entry.Value;
        return result;
    }
#endif
}

#if UG11_NATIVE_TRIAL || UG11_DIRECT
internal sealed class Ug11MirrorBaseline
{
    internal SortedDictionary<string, M2NxBridge.Ug11TagIndependentMirrorDefinition> Definitions;
    internal HashSet<string> OutputBodyTags;
    internal Dictionary<string, string> Prints;
    internal Dictionary<string, Dictionary<string, object>> Details;
}
#endif
