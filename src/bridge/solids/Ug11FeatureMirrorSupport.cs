#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using Box = Ug11BoxEdgeSupport;
using Map = System.Collections.Generic.Dictionary<string, object>;
using MirrorInventory = System.Collections.Generic.SortedDictionary<string, M2NxBridge.Ug11TagIndependentMirrorDefinition>;
using ReadSupport = Ug11P2ReadSupport;

namespace M2NxBridge
{
    internal sealed class Ug11ResolvedMirrorPlane
    {
        internal string PlaneMode;          // "numeric" | "datum" | "face"
        internal ISurface ExistingSurface;  // null for numeric; DatumPlane or planar Face otherwise
        internal string OwnerTag;           // DatumPlaneFeature/DatumCsys tag for datum; null otherwise
        internal string SurfaceTag;         // DatumPlane/Face tag for existing; null for numeric
        internal string ReferenceId;        // formatted datum ref ID or face JID; null for numeric
        internal double[] OriginMm;
        internal double[] Normal;
        internal string SeedBodyId;         // nullable
        internal string SeedBodyTag;        // nullable
        internal double[] SeedBoundsMm;     // nullable best-effort preview
        internal double[] ExpectedBoundsMm; // nullable best-effort preview
    }

    internal static class Ug11FeatureMirrorSupport
    {
        internal static bool ValidPlane(double[] origin, double[] normal)
        {
            return origin != null && origin.Length == 3 && Array.TrueForAll(origin, ReadSupport.IsFinite) &&
                normal != null && normal.Length == 3 && Array.TrueForAll(normal, ReadSupport.IsFinite) &&
                Math.Abs(Norm(normal) - 1.0) <= 1e-9;
        }

        internal static bool TryNormalizeDirection(double[] raw, out double[] unit)
        {
            unit = null;
            if (raw == null || raw.Length != 3 || !Array.TrueForAll(raw, ReadSupport.IsFinite))
                return false;
            double len = Norm(raw);
            if (!ReadSupport.IsFinite(len) || len <= 1e-12)
                return false;
            unit = new double[] { raw[0] / len, raw[1] / len, raw[2] / len };
            return true;
        }

        internal static bool Near(double[] a, double[] b, double tolerance)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (!ReadSupport.NearlyEqualTol(a[i], b[i], tolerance)) return false;
            return true;
        }

        private static bool CoplanarOrigin(double[] actualOrigin, double[] expectedOrigin,
            double[] expectedNormal, double tolerance)
        {
            if (actualOrigin == null || expectedOrigin == null || expectedNormal == null ||
                actualOrigin.Length != 3 || expectedOrigin.Length != 3 || expectedNormal.Length != 3 ||
                !Array.TrueForAll(actualOrigin, ReadSupport.IsFinite) ||
                !Array.TrueForAll(expectedOrigin, ReadSupport.IsFinite) ||
                !Array.TrueForAll(expectedNormal, ReadSupport.IsFinite))
                return false;
            double normalLen = Norm(expectedNormal);
            if (!ReadSupport.IsFinite(normalLen) || Math.Abs(normalLen - 1.0) > 1e-6)
                return false;
            double[] delta = new double[] {
                actualOrigin[0] - expectedOrigin[0],
                actualOrigin[1] - expectedOrigin[1],
                actualOrigin[2] - expectedOrigin[2]
            };
            double distance = Math.Abs(Dot(delta, expectedNormal));
            return ReadSupport.IsFinite(distance) && distance <= tolerance;
        }

        internal static bool TryComputeReflectedBounds(double[] seedBounds, double[] origin, double[] normal,
            out double[] reflectedBounds)
        {
            reflectedBounds = null;
            if (seedBounds == null || seedBounds.Length != 6 || !Array.TrueForAll(seedBounds, ReadSupport.IsFinite) ||
                origin == null || origin.Length != 3 || !Array.TrueForAll(origin, ReadSupport.IsFinite) ||
                normal == null || normal.Length != 3 || !Array.TrueForAll(normal, ReadSupport.IsFinite))
                return false;
            double[] bounds = new double[6];
            for (int k = 0; k < 8; k++)
            {
                double px = (k & 1) == 0 ? seedBounds[0] : seedBounds[3];
                double py = (k & 2) == 0 ? seedBounds[1] : seedBounds[4];
                double pz = (k & 4) == 0 ? seedBounds[2] : seedBounds[5];
                double distance = (px - origin[0]) * normal[0] +
                    (py - origin[1]) * normal[1] +
                    (pz - origin[2]) * normal[2];
                double[] reflected = new double[] {
                    px - 2.0 * distance * normal[0],
                    py - 2.0 * distance * normal[1],
                    pz - 2.0 * distance * normal[2]
                };
                for (int i = 0; i < 3; i++)
                {
                    if (!ReadSupport.IsFinite(reflected[i]))
                        return false;
                    if (k == 0 || reflected[i] < bounds[i]) bounds[i] = reflected[i];
                    if (k == 0 || reflected[i] > bounds[i + 3]) bounds[i + 3] = reflected[i];
                }
            }
            reflectedBounds = bounds;
            return true;
        }

        internal static M3FeatureMirrorRequest CloneRequest(M3FeatureMirrorRequest source)
        {
            if (source == null) return null;
            return new M3FeatureMirrorRequest
            {
                RevisionId = source.RevisionId,
                SeedFeatureId = source.SeedFeatureId,
                DatumPlaneId = source.DatumPlaneId,
                PlaneOriginMm = source.PlaneOriginMm == null ? null : (double[])source.PlaneOriginMm.Clone(),
                PlaneNormal = source.PlaneNormal == null ? null : (double[])source.PlaneNormal.Clone(),
                FeatureName = source.FeatureName
            };
        }

        internal static M3FeatureMirrorRequest NormalizeAndValidateRequest(M3FeatureMirrorRequest source)
        {
            if (source == null || String.IsNullOrWhiteSpace(source.RevisionId) || source.RevisionId.Length > 128 ||
                String.IsNullOrWhiteSpace(source.SeedFeatureId) || source.SeedFeatureId.Length > 4096)
                throw new M2ModelException("INVALID_REQUEST", "Invalid mirror revision or seed feature ID.");
            bool datum = source.DatumPlaneId != null;
            if (datum ? String.IsNullOrWhiteSpace(source.DatumPlaneId) || source.DatumPlaneId.Length > 4096 ||
                source.PlaneOriginMm != null || source.PlaneNormal != null : !ValidPlane(source.PlaneOriginMm, source.PlaneNormal))
                throw new M2ModelException("INVALID_REQUEST", "Provide one datum or planar face ID, or a finite origin and unit normal.");
            M3FeatureMirrorRequest normalized = CloneRequest(source);
            if (datum)
            {
                normalized.PlaneOriginMm = null;
                normalized.PlaneNormal = null;
            }
            return normalized;
        }

        internal static Face FindPlanarFace(Part part, UFSession uf, string faceId,
            out double[] originMm, out double[] unitNormal)
        {
            originMm = null;
            unitNormal = null;
            if (part == null || uf == null || String.IsNullOrWhiteSpace(faceId))
                throw new M2ModelException("INVALID_DATUM_PLANE", "datum_plane_id is required.");
            Face found = null;
            int matches = 0;
            Body[] bodies = part.Bodies.ToArray();
            if (bodies != null)
            {
                foreach (Body body in bodies)
                {
                    if (body == null || body.IsOccurrence || !Ug11FeatureMirrorFactory.InPart(part, body))
                        continue;
                    Face[] faces = body.GetFaces();
                    if (faces == null) continue;
                    foreach (Face face in faces)
                    {
                        if (face == null || face.IsOccurrence) continue;
                        string jid = null;
                        try { jid = face.JournalIdentifier; }
                        catch { jid = null; }
                        if (!String.IsNullOrEmpty(jid) && String.Equals(jid, faceId, StringComparison.Ordinal))
                        {
                            found = face;
                            matches++;
                        }
                    }
                }
            }
            if (matches == 0 || found == null)
                throw new M2ModelException("INVALID_DATUM_PLANE",
                    "datum_plane_id must identify a work-part DatumPlaneFeature, DatumCsys internal plane, or planar Face.");
            if (matches > 1)
                throw new M2ModelException("AMBIGUOUS_FACE",
                    "datum_plane_id matches more than one face in the work part.");
            if (!Ug11FeatureMirrorFactory.InPart(part, found))
                throw new M2ModelException("INVALID_DATUM_PLANE", "Mirror plane face must belong to the work part.");
            int nativeType;
            double[] point = new double[3];
            double[] dir = new double[3];
            double[] box = new double[6];
            double radius;
            double radiusData;
            int sense;
            uf.Modl.AskFaceData(found.Tag, out nativeType, point, dir, box, out radius, out radiusData, out sense);
            if (nativeType != UFConstants.UF_MODL_PLANAR_FACE)
                throw new M2ModelException("UNSUPPORTED_MIRROR_PLANE", "Mirror plane face must be planar.");
            if (!Array.TrueForAll(point, ReadSupport.IsFinite) || !TryNormalizeDirection(dir, out unitNormal))
                throw new M2ModelException("UNSUPPORTED_MIRROR_PLANE", "Mirror plane face requires a finite point and nondegenerate normal.");
            originMm = point;
            return found;
        }

        internal static Ug11ResolvedMirrorPlane ResolveSeedAndPlane(Part part, UFSession uf,
            M3FeatureMirrorRequest request, Feature seed)
        {
            if (!Ug11FeatureMirrorFactory.InPart(part, seed) ||
                !String.Equals(seed.JournalIdentifier, request.SeedFeatureId, StringComparison.Ordinal))
                throw new M2ModelException("UNSUPPORTED_MIRROR_SEED", "Seed feature must be a native work-part feature matching the request.");

            Ug11ResolvedMirrorPlane resolved = new Ug11ResolvedMirrorPlane();
            Body[] seedBodies = Ug11FeatureMirrorFactory.GetSeedBodies(seed);
            if (seedBodies.Length == 1 && Ug11FeatureMirrorFactory.InPart(part, seedBodies[0]))
            {
                Body seedBody = seedBodies[0];
                resolved.SeedBodyId = ReadSupport.RequiredJournalId(seedBody, "mirror seed body");
                resolved.SeedBodyTag = seedBody.Tag.ToString();
                try
                {
                    double[] bounds = new double[6];
                    uf.Modl.AskBoundingBox(seedBody.Tag, bounds);
                    if (Array.TrueForAll(bounds, ReadSupport.IsFinite))
                        resolved.SeedBoundsMm = bounds;
                }
                catch
                {
                    resolved.SeedBoundsMm = null;
                }
            }

            if (request.DatumPlaneId == null)
            {
                resolved.PlaneMode = "numeric";
                resolved.OriginMm = (double[])request.PlaneOriginMm.Clone();
                resolved.Normal = (double[])request.PlaneNormal.Clone();
            }
            else
            {
                DatumPlane datum = null;
                Feature owner = null;
                bool datumResolved = false;
                try
                {
                    datum = ReadSupport.FindDatumPlane(part, request.DatumPlaneId, out owner);
                    datumResolved = true;
                }
                catch (M2ModelException ex)
                {
                    if (!String.Equals(ex.Code, "FEATURE_NOT_FOUND", StringComparison.Ordinal))
                        throw;
                }

                if (datumResolved)
                {
                    if (!Ug11FeatureMirrorFactory.InPart(part, datum) || !Ug11FeatureMirrorFactory.InPart(part, owner))
                        throw new M2ModelException("INVALID_DATUM_PLANE",
                            "Expected a native work-part DatumPlaneFeature or DatumCsys internal plane.");
                    double[] origin = Box.Point(datum.Origin);
                    Vector3d n = datum.Normal;
                    double[] unit;
                    if (!Array.TrueForAll(origin, ReadSupport.IsFinite) ||
                        !TryNormalizeDirection(new double[] { n.X, n.Y, n.Z }, out unit))
                        throw new M2ModelException("UNSUPPORTED_MIRROR_PLANE",
                            "Datum plane requires a finite origin and nondegenerate normal.");
                    resolved.PlaneMode = "datum";
                    resolved.ExistingSurface = datum;
                    resolved.OwnerTag = owner.Tag.ToString();
                    resolved.SurfaceTag = datum.Tag.ToString();
                    resolved.ReferenceId = ReadSupport.FormatDatumPlaneReferenceId(datum, owner);
                    resolved.OriginMm = origin;
                    resolved.Normal = unit;
                }
                else
                {
                    double[] faceOrigin;
                    double[] faceNormal;
                    Face face = FindPlanarFace(part, uf, request.DatumPlaneId, out faceOrigin, out faceNormal);
                    resolved.PlaneMode = "face";
                    resolved.ExistingSurface = face;
                    resolved.OwnerTag = null;
                    resolved.SurfaceTag = face.Tag.ToString();
                    resolved.ReferenceId = ReadSupport.RequiredJournalId(face, "mirror plane face");
                    resolved.OriginMm = faceOrigin;
                    resolved.Normal = faceNormal;
                }
            }

            double[] reflectedBounds;
            if (TryComputeReflectedBounds(resolved.SeedBoundsMm, resolved.OriginMm, resolved.Normal, out reflectedBounds))
                resolved.ExpectedBoundsMm = reflectedBounds;
            return resolved;
        }

        internal static Map VerifyMirrorDefinitionLight(M3FeatureMirrorRequest request,
            string expectedPlaneMode, string expectedPlaneRefId, string expectedOwnerTag,
            string expectedSurfaceTag,
            double[] expectedOriginMm, double[] expectedNormal,
            DatumPlane expectedDatumOrNull, Feature expectedOwnerOrNull,
            string featureId, Ug11FeatureMirrorDefinition actual, Ug11FeatureMirrorDefinition committed)
        {
            bool planeIdOk;
            if (expectedPlaneMode == "numeric")
                planeIdOk = actual != null && actual.DatumFeatureId == null &&
                    actual.DatumFeatureTag == null && actual.PlaneSurfaceTag == null;
            else if (expectedPlaneMode == "datum")
            {
                planeIdOk = actual != null &&
                    String.Equals(actual.DatumFeatureTag, expectedOwnerTag, StringComparison.Ordinal) &&
                    String.Equals(actual.PlaneSurfaceTag, expectedSurfaceTag, StringComparison.Ordinal) &&
                    (String.Equals(actual.DatumFeatureId, expectedPlaneRefId, StringComparison.Ordinal) ||
                     ReadSupport.DatumPlaneReferenceIdMatches(
                         expectedDatumOrNull, expectedOwnerOrNull, request.DatumPlaneId, actual.DatumFeatureId));
            }
            else
            {
                bool faceSurfaceOk = actual != null && !String.IsNullOrEmpty(expectedSurfaceTag) &&
                    String.Equals(actual.PlaneSurfaceTag, expectedSurfaceTag, StringComparison.Ordinal);
                bool faceJidOk = actual != null && !String.IsNullOrEmpty(expectedPlaneRefId) &&
                    !String.IsNullOrEmpty(actual.DatumFeatureId) &&
                    (String.Equals(actual.DatumFeatureId, expectedPlaneRefId, StringComparison.Ordinal) ||
                     ReadSupport.JournalIdentifiersSameTopology(actual.DatumFeatureId, expectedPlaneRefId));
                planeIdOk = actual != null && (faceSurfaceOk || faceJidOk);
            }

            bool originOk = actual != null && (expectedPlaneMode == "face"
                ? CoplanarOrigin(actual.PlaneOriginMm, expectedOriginMm, expectedNormal, 1e-6)
                : Near(actual.PlaneOriginMm, expectedOriginMm, 1e-6));
            bool normalOk = actual != null && Near(actual.PlaneNormal, expectedNormal, 1e-6);

            bool ok = actual != null &&
                String.Equals(actual.FeatureId, featureId, StringComparison.Ordinal) &&
                String.Equals(actual.FeatureType, "MIRROR_SET", StringComparison.Ordinal) &&
                String.Equals(actual.SeedFeatureId, request.SeedFeatureId, StringComparison.Ordinal) &&
                String.Equals(actual.PlaneMode, expectedPlaneMode, StringComparison.Ordinal) &&
                planeIdOk &&
                originOk &&
                normalOk &&
                (committed == null || M2Json.CanonicalText(actual.ToMap()) == M2Json.CanonicalText(committed.ToMap()));

            Map check = actual == null ? new Map(StringComparer.Ordinal) : actual.ToMap();
            check["verification_mode"] = "S01_light";
            check["definition_matches"] = ok;
            check["status"] = ok ? "VERIFIED" : "MISMATCH";
            return check;
        }

        internal static Map CaptureMirrorExpressions(Part part)
        {
            Map result = new Map(StringComparer.Ordinal);
            foreach (Expression expression in part.Expressions)
            {
                Feature owner = expression.GetOwningFeature();
                List<string> users = new List<string>();
                foreach (Feature user in expression.GetUsingFeatures()) users.Add(user.Tag.ToString());
                users.Sort(StringComparer.Ordinal);
                string tag = expression.Tag.ToString();
                string type = expression.Type;
                bool numeric = string.Equals(type, "Number", StringComparison.OrdinalIgnoreCase);
                Map row = new Map
                {
                    { "tag", tag }, { "id", expression.JournalIdentifier }, { "name", expression.Name },
                    { "type", type }, { "rhs", expression.RightHandSide },
                    { "value", numeric ? (object)expression.Value : null },
                    { "units", expression.Units == null ? null : expression.Units.JournalIdentifier },
                    { "owner_tag", owner == null ? null : owner.Tag.ToString() }, { "user_tags", users }
                };
                if (!numeric)
                {
                    row.Add("expression_type", type);
                    row.Add("right_hand_side", row["rhs"]);
                }
                result.Add(tag, row);
            }
            return result;
        }

        private static bool SameDefinition(Ug11TagIndependentMirrorDefinition before,
            Ug11TagIndependentMirrorDefinition after, bool reopen, bool downstream)
        {
            if (before == null || after == null) return before == after;
            Map left = before.ToMap(), right = after.ToMap();
            if (reopen || downstream)
            {
                foreach (string key in new string[] { "seed_body_id", "body_id" })
                {
                    object lvObj, rvObj;
                    left.TryGetValue(key, out lvObj);
                    right.TryGetValue(key, out rvObj);
                    string a = lvObj as string, b = rvObj as string;
                    if (a == null && b == null) continue;
                    if (a == null || b == null) return false;
                    if (downstream ? !ReadSupport.JournalIdentifiersSameTopology(a, b) :
                        !ReadSupport.JournalIdentifiersNear(a, b)) return false;
                    right[key] = a;
                }
                object lMode, rMode;
                left.TryGetValue("plane_mode", out lMode);
                right.TryGetValue("plane_mode", out rMode);
                if (Object.Equals(lMode, "face") && Object.Equals(rMode, "face"))
                {
                    object lFaceObj, rFaceObj;
                    left.TryGetValue("datum_plane_id", out lFaceObj);
                    right.TryGetValue("datum_plane_id", out rFaceObj);
                    string a = lFaceObj as string, b = rFaceObj as string;
                    if (a == null && b != null || a != null && b == null) return false;
                    if (a != null && (downstream ? !ReadSupport.JournalIdentifiersSameTopology(a, b) :
                        !ReadSupport.JournalIdentifiersNear(a, b))) return false;
                    right["datum_plane_id"] = a;
                }
                bool associativePlane = lMode is string &&
                    !String.Equals((string)lMode, "numeric", StringComparison.Ordinal) &&
                    Object.Equals(lMode, rMode);
                foreach (string key in new string[] { "plane_origin_mm", "plane_normal", "seed_bounds_mm", "output_bounds_mm" })
                {
                    bool box = key == "seed_bounds_mm" || key == "output_bounds_mm";
                    bool planeVec = key == "plane_origin_mm" || key == "plane_normal";
                    object lvObj, rvObj;
                    left.TryGetValue(key, out lvObj);
                    right.TryGetValue(key, out rvObj);
                    if (downstream && (box || (planeVec && associativePlane)))
                    {
                        right[key] = lvObj;
                        continue;
                    }
                    double[] la = lvObj as double[], rb = rvObj as double[];
                    if (la == null && rb == null) continue;
                    if (la == null || rb == null || !Near(la, rb, 1e-8)) return false;
                    right[key] = lvObj;
                }
            }
            return M2Json.CanonicalText(left) == M2Json.CanonicalText(right);
        }

        internal static bool MirrorDefinitionsEqual(MirrorInventory before, MirrorInventory after, bool allowPickHintShift)
        {
            if (before == null || after == null) return before == after;
            if (before.Count != after.Count) return false;
            foreach (var entry in before)
            {
                Ug11TagIndependentMirrorDefinition other;
                if (!after.TryGetValue(entry.Key, out other) ||
                    !SameDefinition(entry.Value, other, allowPickHintShift, false)) return false;
            }
            return true;
        }

        internal static bool PreExistingMirrorDefinitionsPreserved(MirrorInventory before, MirrorInventory after,
            string newFeatureId = null)
        {
            if (newFeatureId == null) return MirrorDefinitionsEqual(before, after, false);
            if (before == null || after == null) return false;
            var existing = new MirrorInventory(after, StringComparer.Ordinal);
            return existing.Remove(newFeatureId) && MirrorDefinitionsEqual(before, existing, false);
        }

        internal static bool PreExistingMirrorDefinitionsPreservedForParameterEdit(MirrorInventory before,
            MirrorInventory after, HashSet<string> downstreamFeatureIds, out string failure)
        {
            failure = null;
            if (before == null || after == null)
            {
                if (before == after) return true;
                failure = "Mirror inventory is unavailable during parameter edit.";
                return false;
            }
            if (before.Count != after.Count)
            {
                failure = "Mirror feature count changed during parameter edit.";
                return false;
            }
            foreach (var entry in before)
            {
                Ug11TagIndependentMirrorDefinition other;
                bool downstream = downstreamFeatureIds != null && downstreamFeatureIds.Contains(entry.Key);
                if (!after.TryGetValue(entry.Key, out other) || !SameDefinition(entry.Value, other, false, downstream))
                {
                    failure = "Mirror linkage, plane or geometry changed during parameter edit: " + entry.Key;
                    return false;
                }
            }
            return true;
        }

        private const double UvEpsilon = 2.2204460492503131e-16;
        private const double UvFactor = 64.0 * UvEpsilon;

        private static bool Vector(object value, int length, out double[] vector)
        {
            vector = value as double[];
            if (vector == null || vector.Length != length) return false;
            foreach (double x in vector) if (!ReadSupport.IsFinite(x)) return false;
            return true;
        }
        private static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
        private static double Norm(double[] a) { return Math.Sqrt(Dot(a, a)); }
        private static double[] Cross(double[] a, double[] b) { return new double[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] }; }
        private static bool UvNear(double a, double b)
        { return ReadSupport.IsFinite(a) && ReadSupport.IsFinite(b) && Math.Abs(a - b) <= UvFactor * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b))); }
        private static double PointTolerance(double scale) { return Math.Min(1e-7, UvFactor * Math.Max(1.0, scale)); }
        private static bool HealthyBody(Map detail)
        {
            if (detail == null || !detail.ContainsKey("consistency_fault_count") || !Object.Equals(detail["consistency_fault_count"], 0)) return false;
            object types, tags;
            if (!detail.TryGetValue("consistency_fault_types", out types) || !detail.TryGetValue("consistency_fault_tags", out tags)) return false;
            IList typeList = types as IList, tagList = tags as IList;
            return typeList != null && tagList != null && typeList.Count == 0 && tagList.Count == 0;
        }

        // The caller separately proves the native Mirror association and complete
        // fixed-box geometry. Here each native planar grid is checked independently,
        // then only bounded UV and point changes are removed from exact comparison.
        private static bool UvFacePair(Map left, Map right, double bodyScale,
            out Map normalizedLeft, out Map normalizedRight, out Map evidence)
        {
            normalizedLeft = null;
            normalizedRight = null;
            evidence = new Map();
            if (left == null || right == null || !left.ContainsKey("tag") || !right.ContainsKey("tag") || !Object.Equals(left["tag"], right["tag"]) ||
                !left.ContainsKey("native_type") || !right.ContainsKey("native_type") || !Object.Equals(left["native_type"], 22) || !Object.Equals(right["native_type"], 22)) return false;
            object lv, rv;
            double[] leftUv, rightUv, leftOrigin, rightOrigin, leftDirection, rightDirection;
            if (!left.TryGetValue("uv_limits", out lv) || !right.TryGetValue("uv_limits", out rv) || !Vector(lv, 4, out leftUv) || !Vector(rv, 4, out rightUv) ||
                !left.TryGetValue("origin_mm", out lv) || !right.TryGetValue("origin_mm", out rv) || !Vector(lv, 3, out leftOrigin) || !Vector(rv, 3, out rightOrigin) ||
                !left.TryGetValue("direction", out lv) || !right.TryGetValue("direction", out rv) || !Vector(lv, 3, out leftDirection) || !Vector(rv, 3, out rightDirection)) return false;
            if (!(leftUv[0] < leftUv[1] && leftUv[2] < leftUv[3] && rightUv[0] < rightUv[1] && rightUv[2] < rightUv[3])) return false;
            for (int i = 0; i < 4; i++) if (!UvNear(leftUv[i], rightUv[i])) return false;
            if (!left.TryGetValue("surface_samples", out lv) || !right.TryGetValue("surface_samples", out rv)) return false;
            List<object> ls = lv as List<object>, rs = rv as List<object>;
            if (ls == null || rs == null || ls.Count != 25 || rs.Count != 25) return false;
            object lsense, rsense;
            if (!left.TryGetValue("normal_sense", out lsense) || !right.TryGetValue("normal_sense", out rsense) ||
                !(lsense is int) || !(rsense is int) || Math.Abs((int)lsense) != 1 || Math.Abs((int)rsense) != 1) return false;
            List<object>[] source = new List<object>[] { ls, rs };
            double[][] limits = new double[][] { leftUv, rightUv }, origins = new double[][] { leftOrigin, rightOrigin }, directions = new double[][] { leftDirection, rightDirection };
            List<object>[] normalized = new List<object>[] { new List<object>(), new List<object>() };
            double maxPointDelta = 0, maxUvDelta = 0, maxPlane = 0, maxAffine = 0, maxNormalError = 0, maxTangentError = 0;
            for (int i = 0; i < 4; i++) maxUvDelta = Math.Max(maxUvDelta, Math.Abs(leftUv[i] - rightUv[i]));
            for (int side = 0; side < 2; side++)
            {
                Map first = source[side][0] as Map;
                double[] baseUv, basePoint;
                if (first == null || !first.TryGetValue("uv", out lv) || !Vector(lv, 2, out baseUv) || !first.TryGetValue("point_mm", out lv) || !Vector(lv, 3, out basePoint)) return false;
                double[] origin = origins[side], direction = directions[side];
                double dlen = Norm(direction);
                if (!ReadSupport.IsFinite(dlen) || dlen <= 0 || Math.Abs(dlen - 1) > UvFactor) return false;
                int sense = (int)(side == 0 ? lsense : rsense);
                for (int i = 0; i < 25; i++)
                {
                    Map sample = source[side][i] as Map;
                    double[] uv, point, normal, du, dv;
                    if (sample == null || !sample.TryGetValue("uv", out lv) || !Vector(lv, 2, out uv) ||
                        !sample.TryGetValue("point_mm", out lv) || !Vector(lv, 3, out point) ||
                        !sample.TryGetValue("normal", out lv) || !Vector(lv, 3, out normal) ||
                        !sample.TryGetValue("du", out lv) || !Vector(lv, 3, out du) ||
                        !sample.TryGetValue("dv", out lv) || !Vector(lv, 3, out dv)) return false;
                    double expectedU = limits[side][0] + (limits[side][1] - limits[side][0]) * (i / 5) / 4.0;
                    double expectedV = limits[side][2] + (limits[side][3] - limits[side][2]) * (i % 5) / 4.0;
                    if (uv[0] != expectedU || uv[1] != expectedV) return false;
                    double scale = bodyScale;
                    for (int j = 0; j < 3; j++) scale = Math.Max(scale, Math.Max(Math.Abs(point[j]), Math.Abs(origin[j])));
                    double pointTolerance = PointTolerance(scale), nlen = Norm(normal), ulen = Norm(du), vlen = Norm(dv), crosslen = Norm(Cross(du, dv));
                    if (!ReadSupport.IsFinite(nlen) || !ReadSupport.IsFinite(ulen) || !ReadSupport.IsFinite(vlen) || !ReadSupport.IsFinite(crosslen) || ulen <= 1e-12 || vlen <= 1e-12 || crosslen <= 1e-12 || Math.Abs(nlen - 1) > UvFactor) return false;
                    double normalError = Math.Abs(1.0 - Dot(normal, direction) / (nlen * dlen));
                    double tangency = Math.Max(Math.Abs(Dot(normal, du)) / (nlen * ulen), Math.Abs(Dot(normal, dv)) / (nlen * vlen));
                    double crossError = Math.Abs(1.0 - sense * Dot(normal, Cross(du, dv)) / (nlen * crosslen));
                    if (!ReadSupport.IsFinite(normalError) || !ReadSupport.IsFinite(tangency) || !ReadSupport.IsFinite(crossError) || normalError > UvFactor || tangency > UvFactor || crossError > UvFactor) return false;
                    double[] delta = new double[3], affine = new double[3]; for (int j = 0; j < 3; j++) { delta[j] = point[j] - origin[j]; affine[j] = point[j] - (basePoint[j] + du[j] * (uv[0] - baseUv[0]) + dv[j] * (uv[1] - baseUv[1])); }
                    double plane = Math.Abs(Dot(delta, direction)) / dlen, affineError = Norm(affine);
                    if (!ReadSupport.IsFinite(plane) || !ReadSupport.IsFinite(affineError) || plane > pointTolerance || affineError > pointTolerance) return false;
                    maxPlane = Math.Max(maxPlane, plane);
                    maxAffine = Math.Max(maxAffine, affineError);
                    maxNormalError = Math.Max(maxNormalError, Math.Max(normalError, crossError));
                    maxTangentError = Math.Max(maxTangentError, tangency);
                    Map sampleCopy = new Map(sample, StringComparer.Ordinal);
                    sampleCopy["uv"] = "<validated UV>";
                    sampleCopy["point_mm"] = "<validated planar point>";
                    normalized[side].Add(sampleCopy);
                    if (side == 1)
                    {
                        Map other = source[0][i] as Map;
                        double[] priorUv, priorPoint;
                        if (other == null || !other.TryGetValue("uv", out lv) || !Vector(lv, 2, out priorUv) || !other.TryGetValue("point_mm", out lv) || !Vector(lv, 3, out priorPoint)) return false;
                        for (int j = 0; j < 2; j++) { if (!UvNear(priorUv[j], uv[j])) return false; maxUvDelta = Math.Max(maxUvDelta, Math.Abs(priorUv[j] - uv[j])); }
                        double[] displacement = new double[3]; for (int j = 0; j < 3; j++) { displacement[j] = point[j] - priorPoint[j]; scale = Math.Max(scale, Math.Abs(priorPoint[j])); }
                        double pd = Norm(displacement);
                        if (!ReadSupport.IsFinite(pd) || pd > PointTolerance(scale)) return false;
                        maxPointDelta = Math.Max(maxPointDelta, pd);
                    }
                }
            }
            normalizedLeft = new Map(left, StringComparer.Ordinal);
            normalizedRight = new Map(right, StringComparer.Ordinal);
            normalizedLeft["uv_limits"] = "<validated UV limits>";
            normalizedRight["uv_limits"] = "<validated UV limits>";
            normalizedLeft["surface_samples"] = normalized[0];
            normalizedRight["surface_samples"] = normalized[1];
            evidence = new Map { { "face_tag", left["tag"] }, { "max_uv_delta", maxUvDelta }, { "max_point_delta_mm", maxPointDelta },
                { "max_plane_residual_mm", maxPlane }, { "max_affine_residual_mm", maxAffine }, { "max_normal_error", maxNormalError }, { "max_tangent_error", maxTangentError }, { "body_scale_mm", bodyScale } };
            return true;
        }
        // F12 native snapshots contain multidimensional arrays and integral CLR
        // types outside the JSON transport's direct domain. Preserve every value
        // and array shape while materializing a JSON-compatible diagnostic record.
        private static object DiagnosticJson(object value)
        {
            if (value is double && !ReadSupport.IsFinite((double)value)) return ((double)value).ToString(CultureInfo.InvariantCulture);
            if (value == null || value is string || value is bool || value is int || value is long || value is double || value is decimal) return value;
            if (value is float) return (double)(float)value;
            if (value is short || value is ushort || value is byte || value is sbyte || value is uint) return Convert.ToInt64(value);
            IDictionary map = value as IDictionary;
            if (map != null)
            {
                Map result = new Map(StringComparer.Ordinal);
                foreach (DictionaryEntry row in map)
                { if (!(row.Key is string)) throw new InvalidOperationException("unsupported diagnostic map key"); result.Add((string)row.Key, DiagnosticJson(row.Value)); }
                return result;
            }
            Array array = value as Array;
            if (array != null)
            {
                List<object> dimensions = new List<object>(), lowerBounds = new List<object>(), values = new List<object>();
                for (int i = 0; i < array.Rank; i++) { dimensions.Add(array.GetLength(i)); lowerBounds.Add(array.GetLowerBound(i)); }
                foreach (object item in array) values.Add(DiagnosticJson(item));
                return new Map { { "array_rank", array.Rank }, { "dimensions", dimensions }, { "lower_bounds", lowerBounds }, { "values", values } };
            }
            IEnumerable sequence = value as IEnumerable;
            if (sequence != null) { List<object> result = new List<object>(); foreach (object item in sequence) result.Add(DiagnosticJson(item)); return result; }
            throw new InvalidOperationException("unsupported diagnostic value: " + value.GetType().Name);
        }

        private static bool AreaEqual(object left, object right, out long ulps)
        {
            ulps = -1;
            if (!(left is double) || !(right is double)) return false;
            double a = (double)left, b = (double)right;
            if (!ReadSupport.IsFinite(a) || !ReadSupport.IsFinite(b) || a < 0 || b < 0) return false;
            long x = BitConverter.DoubleToInt64Bits(a), y = BitConverter.DoubleToInt64Bits(b);
            if (x < 0 || y < 0) return false;
            ulps = x >= y ? x - y : y - x;
            return ulps <= 8;
        }

        // Recursive exact comparison, with bounded 8-ULP mass-property exceptions on
        // the output instance's native face areas and volume. Other numeric fields remain bitwise-exact.
        internal static bool MirrorGeometryCompare(object before, object after, string path, List<object> differences)
        {
            if (before == null || after == null)
            { if (before == after) return true; differences.Add(new Map { { "path", path }, { "reason", "null differs" } }); return false; }
            IDictionary a = before as IDictionary, b = after as IDictionary;
            if (a != null || b != null)
            {
                if (a == null || b == null || a.Count != b.Count) { differences.Add(new Map { { "path", path }, { "reason", "map differs" } }); return false; }
                bool same = true;
                foreach (DictionaryEntry item in a)
                {
                    if (!(item.Key is string) || !b.Contains(item.Key)) { differences.Add(new Map { { "path", path }, { "reason", "map key differs" } }); same = false; continue; }
                    string child = path + "/" + (string)item.Key;
                    if (!MirrorGeometryCompare(item.Value, b[item.Key], child, differences)) same = false;
                }
                return same;
            }
            Array arrayBefore = before as Array, arrayAfter = after as Array;
            if ((arrayBefore != null && arrayBefore.Rank > 1) || (arrayAfter != null && arrayAfter.Rank > 1))
            {
                if (arrayBefore == null || arrayAfter == null || arrayBefore.Rank != arrayAfter.Rank || arrayBefore.Length != arrayAfter.Length)
                { differences.Add(new Map { { "path", path }, { "reason", "array shape differs" } }); return false; }
                for (int d = 0; d < arrayBefore.Rank; d++) if (arrayBefore.GetLength(d) != arrayAfter.GetLength(d))
                { differences.Add(new Map { { "path", path }, { "reason", "array dimensions differ" } }); return false; }
                IEnumerator ae = arrayBefore.GetEnumerator(), be = arrayAfter.GetEnumerator();
                bool same = true;
                int i = 0;
                while (ae.MoveNext() && be.MoveNext()) { if (!MirrorGeometryCompare(ae.Current, be.Current, path + "/flat/" + i, differences)) same = false; i++; }
                return same;
            }
            IList x = before as IList, y = after as IList;
            if (x != null || y != null)
            {
                if (x == null || y == null || x.Count != y.Count) { differences.Add(new Map { { "path", path }, { "reason", "list differs" } }); return false; }
                bool same = true;
                for (int i = 0; i < x.Count; i++) if (!MirrorGeometryCompare(x[i], y[i], path + "/" + i, differences)) same = false;
                return same;
            }
            string[] parts = path.Split('/');
            int faceIndex;
            bool isOutputMassProp =
                (parts.Length == 7 && parts[1] == "instances" && parts[2] == "0" && parts[3] == "native_geometry" &&
                    parts[4] == "faces" && Int32.TryParse(parts[5], out faceIndex) && faceIndex >= 0 && parts[6] == "area_mm2") ||
                (parts.Length == 5 && parts[1] == "instances" && parts[2] == "0" && parts[3] == "native_geometry" &&
                    parts[4] == "volume_mm3");
            if (isOutputMassProp)
            {
                long ulps;
                bool same = AreaEqual(before, after, out ulps);
                differences.Add(new Map { { "path", path }, { "before", DiagnosticJson(before) }, { "after", DiagnosticJson(after) }, { "ulp_distance", ulps }, { "accepted", same } }); return same;
            }
            bool exact = before.GetType() == after.GetType() && Object.Equals(before, after);
            if (exact && before is double) exact = BitConverter.DoubleToInt64Bits((double)before) == BitConverter.DoubleToInt64Bits((double)after);
            if (!exact)
            { differences.Add(new Map { { "path", path }, { "reason", "value differs" }, { "before", DiagnosticJson(before) },
                { "after", DiagnosticJson(after) }, { "before_type", before.GetType().FullName }, { "after_type", after.GetType().FullName } }); return false; }
            return true;
        }

        internal static bool DetailedMirrorBodyCompare(Map before, Map after, out Map evidence)
        {
            List<object> areas = new List<object>(), uvEvidence = new List<object>();
            bool ok = before != null && after != null;
            Map left = before == null ? null : new Map(before, StringComparer.Ordinal);
            Map right = after == null ? null : new Map(after, StringComparer.Ordinal);
            object lfaces = null, rfaces = null;
            if (before != null) before.TryGetValue("faces", out lfaces);
            if (after != null) after.TryGetValue("faces", out rfaces);
            List<object> lf = lfaces as List<object>, rf = rfaces as List<object>;
            if (lf == null || rf == null || lf.Count != 6 || rf.Count != 6 || !HealthyBody(before) || !HealthyBody(after)) ok = false;
            double bodyScale = 1;
            if (lf != null && rf != null) foreach (object value in lf)
            {
                Map face = value as Map;
                object boxValue;
                double[] box;
                if (face == null || !face.TryGetValue("box_mm", out boxValue) || !Vector(boxValue, 6, out box)) { ok = false; continue; }
                foreach (double coordinate in box) bodyScale = Math.Max(bodyScale, Math.Abs(coordinate));
            }
            List<object> lc = new List<object>(), rc = new List<object>();
            if (lf != null && rf != null && lf.Count == rf.Count) for (int i = 0; i < lf.Count; i++)
            {
                Map l = lf[i] as Map, r = rf[i] as Map;
                if (l == null || r == null || !l.ContainsKey("tag") || !r.ContainsKey("tag") || !l.ContainsKey("area_mm2") || !r.ContainsKey("area_mm2")) { ok = false; continue; }
                long distance = -1;
                bool area = Object.Equals(l["tag"], r["tag"]) && AreaEqual(l["area_mm2"], r["area_mm2"], out distance);
                if (!Object.Equals(l["tag"], r["tag"])) distance = -1;
                areas.Add(new Map { { "face_tag_before", l["tag"] }, { "face_tag_after", r["tag"] }, { "before", DiagnosticJson(l["area_mm2"]) }, { "after", DiagnosticJson(r["area_mm2"]) }, { "ulp_distance", distance }, { "accepted", area } });
                if (!area) ok = false;
                Map lcopy, rcopy, faceUv;
                bool uv = UvFacePair(l, r, bodyScale, out lcopy, out rcopy, out faceUv);
                if (!uv) { ok = false; lcopy = new Map(l, StringComparer.Ordinal); rcopy = new Map(r, StringComparer.Ordinal); }
                uvEvidence.Add(new Map { { "face_tag", l["tag"] }, { "validated", uv }, { "details", faceUv } });
                lcopy["area_mm2"] = 0.0;
                rcopy["area_mm2"] = 0.0;
                lc.Add(lcopy);
                rc.Add(rcopy);
            }
            if (left != null) left["faces"] = lc;
            if (right != null) right["faces"] = rc;
            bool remainder = ok && left != null && right != null && F12BodyGeometrySnapshot.Canonical(left) == F12BodyGeometrySnapshot.Canonical(right);
            List<object> differences = new List<object>();
            if (!remainder && left != null && right != null)
            {
                MirrorGeometryCompare(left, right, "/body", differences);
            }
            evidence = new Map { { "areas", areas }, { "uv_validation", uvEvidence }, { "non_area_record_exact_after_validated_uv", remainder }, { "differences", differences } };
            return ok && remainder;
        }

        internal static bool MirrorBodyPrintsCompare(Dictionary<string, string> before, Dictionary<string, string> after,
            Dictionary<string, Map> beforeDetails, Dictionary<string, Map> afterDetails,
            HashSet<string> allowed, out Map evidence)
        {
            Map strict;
            Ug11ExtrudeSupport.BodyFingerprintsEqual(before, after, out strict);
            List<object> details = new List<object>();
            bool ok = before != null && after != null && before.Count == after.Count;
            if (before != null) foreach (KeyValuePair<string, string> row in before)
            {
                string current; if (after == null || !after.TryGetValue(row.Key, out current)) { ok = false; continue; }
                bool mirrorDiagnostic = allowed != null && allowed.Contains(row.Key);
                if (row.Value == current) continue;
                Map b = null, a = null, detail = null;
                if (beforeDetails != null) beforeDetails.TryGetValue(row.Key, out b);
                if (afterDetails != null) afterDetails.TryGetValue(row.Key, out a);
                bool permitted = mirrorDiagnostic && b != null && a != null && DetailedMirrorBodyCompare(b, a, out detail);
                if (detail == null) detail = new Map { { "reason", "body is not an eligible verified mirror or details are missing" } };
                details.Add(new Map { { "body_tag", row.Key }, { "accepted_area_only", permitted }, { "comparison", detail },
                    { "raw_before", !mirrorDiagnostic || b == null || row.Value == current ? null : DiagnosticJson(b) }, { "raw_after", !mirrorDiagnostic || a == null || row.Value == current ? null : DiagnosticJson(a) } });
                if (!permitted) ok = false;
            }
            if (after != null) foreach (string tag in after.Keys) if (before == null || !before.ContainsKey(tag)) ok = false;
            evidence = new Map { { "status", ok ? "VERIFIED" : "MISMATCH" }, { "strict_f12", strict }, { "differences", details } }; return ok;
        }
    }
}
#endif
