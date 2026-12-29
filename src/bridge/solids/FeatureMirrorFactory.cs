using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

// The caller owns the outer transaction, verification and inventory.
public static class V2FeatureMirrorFactory
{
    public sealed class ReadStateUnknownException : Exception
    {
        public ReadStateUnknownException(string message, Exception inner) : base(message, inner) { }
    }

    private static bool InPart(Part part, NXObject item)
    { return part != null && item != null && !item.IsOccurrence && item.OwningPart != null && part.Tag.Equals(item.OwningPart.Tag); }

    private static bool Finite(double x)
    { return !Double.IsNaN(x) && !Double.IsInfinity(x); }

    private static void ValidatePlane(double[] origin, double[] normal)
    { ValidatePlane(origin, normal, 1e-9); }

    private static void ValidatePlane(double[] origin, double[] normal, double unitTolerance)
    {
        if (origin == null || normal == null || origin.Length != 3 || normal.Length != 3)
            throw new ArgumentException("A three-component origin and normal are required.");
        foreach (double v in origin) if (!Finite(v)) throw new ArgumentException("Plane origin must be finite.");
        foreach (double v in normal) if (!Finite(v)) throw new ArgumentException("Plane normal must be finite.");
        // Unit vectors have bounded components; guard before squaring to avoid overflow.
        foreach (double v in normal) if (Math.Abs(v) > 1.0 + Math.Max(1e-6, unitTolerance)) throw new ArgumentException("Plane normal must be unit length.");
        double length = Math.Sqrt(normal[0] * normal[0] + normal[1] * normal[1] + normal[2] * normal[2]);
        if (Math.Abs(length - 1.0) > unitTolerance) throw new ArgumentException("Plane normal must be unit length.");
    }

    private static double[] Components(Point3d p) { return new double[] { p.X, p.Y, p.Z }; }
    private static double[] Components(Vector3d v) { return new double[] { v.X, v.Y, v.Z }; }
    private static string Id(NXObject item, string label)
    {
        if (item == null || String.IsNullOrEmpty(item.JournalIdentifier))
            throw new InvalidOperationException(label + " has no journal identifier.");
        return item.JournalIdentifier;
    }

    private static string DatumPlaneFallbackId(DatumPlane datum)
    {
        return !String.IsNullOrEmpty(datum.JournalIdentifier)
            ? datum.JournalIdentifier
            : ("datum-plane-tag-" + ((uint)datum.Tag).ToString(CultureInfo.InvariantCulture));
    }

    private static Feature ResolveDatumPlaneOwner(Part part, DatumPlane datum)
    {
        if (part == null || datum == null) return null;
        Feature owner = null;
        try { owner = datum.Feature; }
        catch { owner = null; }
        if (owner != null) return owner;
        Feature[] features = part.Features.GetFeatures();
        if (features == null) return null;
        UFSession uf = UFSession.GetUFSession();
        foreach (Feature candidate in features)
        {
            DatumCsys csys = candidate as DatumCsys;
            if (csys == null || !InPart(part, csys)) continue;
            try
            {
                Tag csysTag, originTag;
                Tag[] axisTags, planeTags;
                uf.Modl.AskDatumCsysComponents(csys.Tag, out csysTag, out originTag, out axisTags, out planeTags);
                if (planeTags == null) continue;
                for (int i = 0; i < planeTags.Length; i++)
                    if (planeTags[i].Equals(datum.Tag)) return csys;
            }
            catch
            {
                // Skip unreadable DatumCsys components during owner lookup.
            }
        }
        return null;
    }

    private static void AddSeedBodyTags(Feature feature, HashSet<Tag> target)
    {
        if (feature == null || target == null) return;
        Body[] featureBodies = SimpleFeatureVerification.GetFeatureBodies(feature);
        if (featureBodies != null)
        {
            foreach (Body featureBody in featureBodies)
                if (featureBody != null && featureBody.Tag != Tag.Null) target.Add(featureBody.Tag);
        }
        Body[] associatedBodies = null;
        PatternFeature pattern = feature as PatternFeature;
        if (pattern != null)
        {
            associatedBodies = pattern.GetAssociatedBodies();
        }
        else
        {
            InstanceFeature instance = feature as InstanceFeature;
            if (instance != null)
                associatedBodies = instance.GetAssociatedBodies();
        }
        if (associatedBodies != null)
        {
            foreach (Body associatedBody in associatedBodies)
                if (associatedBody != null && associatedBody.Tag != Tag.Null) target.Add(associatedBody.Tag);
        }
    }

    private static void ReadPlanarFace(Face face, out double[] origin, out double[] normal)
    {
        int faceType;
        int normalSense;
        double radius;
        double radiusData;
        double[] point = new double[3];
        double[] direction = new double[3];
        double[] box = new double[6];
        UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out faceType, point, direction,
            box, out radius, out radiusData, out normalSense);
        if (faceType != UFConstants.UF_MODL_PLANAR_FACE)
            throw new InvalidOperationException("Mirror plane face must be planar.");
        double length = Math.Sqrt(direction[0] * direction[0] + direction[1] * direction[1] + direction[2] * direction[2]);
        if (!Finite(length) || length <= 1e-12)
            throw new InvalidOperationException("Mirror plane face normal is degenerate.");
        origin = point;
        normal = new double[] { direction[0] / length, direction[1] / length, direction[2] / length };
    }

    public static MirrorFeature Create(Part part, Feature seed, double[] origin, double[] normal, DatumPlaneFeature datumFeature)
    {
        if (datumFeature != null && (!InPart(part, datumFeature) || datumFeature.DatumPlane == null))
            throw new ArgumentException("An exclusive, native work-part datum plane is required.");
        return Create(part, seed, origin, normal, datumFeature == null ? null : (ISurface)datumFeature.DatumPlane);
    }

    public static MirrorFeature Create(Part part, Feature seed, double[] origin, double[] normal, ISurface existingPlane)
    {
        if (part == null || !InPart(part, seed)) throw new ArgumentException("A seed feature in the work part is required.");
        if (existingPlane == null)
        {
            ValidatePlane(origin, normal);
        }
        else
        {
            NXObject planeObject = existingPlane as NXObject;
            if (origin != null || normal != null || !InPart(part, planeObject))
                throw new ArgumentException("An exclusive, native work-part datum plane or planar face is required.");
            Face face = existingPlane as Face;
            if (face != null)
            {
                double[] ignoredOrigin;
                double[] ignoredNormal;
                ReadPlanarFace(face, out ignoredOrigin, out ignoredNormal);
            }
            else if (!(existingPlane is DatumPlane))
            {
                throw new ArgumentException("Mirror plane reference must be a DatumPlane or planar Face.");
            }
        }
        MirrorFeatureBuilder b = null;
        try
        {
            b = part.Features.CreateMirrorFeatureBuilder(null);
            if (b == null || !b.FeatureSet.Add(new Feature[] { seed })) throw new InvalidOperationException("NX rejected the mirror seed.");
            if (existingPlane == null)
            {
                b.PlaneOption = MirrorFeatureBuilder.PlaneOptions.New;
                b.PlaneConstructor = part.Planes.CreatePlane(new Point3d(origin[0], origin[1], origin[2]),
                    new Vector3d(normal[0], normal[1], normal[2]), SmartObject.UpdateOption.WithinModeling);
                if (b.PlaneConstructor == null) throw new InvalidOperationException("NX did not create the mirror plane.");
            }
            else
            {
                b.PlaneOption = MirrorFeatureBuilder.PlaneOptions.Existing;
                b.Plane.Value = existingPlane;
            }
            if (!b.Validate()) throw new InvalidOperationException("NX rejected the mirror definition.");
            MirrorFeature result = b.CommitFeature() as MirrorFeature;
            if (result == null) throw new InvalidOperationException("NX did not return a MirrorFeature.");
            return result;
        }
        finally
        {
            if (b != null) try { b.Destroy(); }
            catch (Exception ex) { throw new ReadStateUnknownException("Mirror builder destruction failed.", ex); }
        }
    }

    // No NX object escapes this method. The builder is opened only within the inner undo mark.
    private static Dictionary<string, object> ReadMaterialized(Part part, MirrorFeature mirror, out string planeSurfaceTag)
    {
        planeSurfaceTag = null;
        MirrorFeatureBuilder b = null;
        try
        {
            if (!InPart(part, mirror) || !String.Equals(mirror.FeatureType, "MIRROR_SET", StringComparison.Ordinal))
                throw new InvalidOperationException("A native work-part MIRROR_SET is required.");
            b = part.Features.CreateMirrorFeatureBuilder(mirror);
            if (b == null) throw new InvalidOperationException("NX did not open the mirror builder.");
            TaggedObject[] selected = b.FeatureSet.GetArray();
            if (selected == null || selected.Length < 1)
                throw new InvalidOperationException("Mirror must select at least one native work-part seed.");
            Feature seed = selected[0] as Feature;
            if (!InPart(part, seed))
                throw new InvalidOperationException("Mirror seed must be a native work-part feature.");
            for (int i = 1; i < selected.Length; i++)
            {
                Feature extra = selected[i] as Feature;
                if (!InPart(part, extra))
                    throw new InvalidOperationException("Mirror contains an invalid seed feature.");
            }
            Feature datumOwner = null;
            string datumPlaneId = null;
            double[] origin;
            double[] normal;
            string mode;
            if (b.PlaneOption == MirrorFeatureBuilder.PlaneOptions.New)
            {
                Plane plane = b.PlaneConstructor;
                if (plane == null)
                    throw new InvalidOperationException("Mirror plane definition is missing.");
                origin = Components(plane.Origin);
                normal = Components(plane.Normal);
                mode = "numeric";
            }
            else if (b.PlaneOption == MirrorFeatureBuilder.PlaneOptions.Existing)
            {
                ISurface selectedSurface = b.Plane.Value;
                DatumPlane datum = selectedSurface as DatumPlane;
                Face face = selectedSurface as Face;
                if (datum != null)
                {
                    if (!InPart(part, datum))
                        throw new InvalidOperationException("Mirror datum plane is not native to the work part.");
                    Feature owner = ResolveDatumPlaneOwner(part, datum);
                    DatumPlaneFeature datumFeature = owner as DatumPlaneFeature;
                    DatumCsys csys = owner as DatumCsys;
                    datumOwner = (Feature)datumFeature ?? csys;
                    if (datumFeature != null)
                    {
                        if (!InPart(part, datumFeature))
                            throw new InvalidOperationException("Mirror datum plane feature is not native to the work part.");
                        datumPlaneId = Id(datumFeature, "datum");
                    }
                    else if (csys != null)
                    {
                        if (!InPart(part, csys))
                            throw new InvalidOperationException("Mirror DatumCsys is not native to the work part.");
                        string planeJid = DatumPlaneFallbackId(datum);
                        datumPlaneId = !String.IsNullOrEmpty(csys.JournalIdentifier)
                            ? csys.JournalIdentifier + ":" + planeJid
                            : planeJid;
                    }
                    else
                    {
                        datumPlaneId = DatumPlaneFallbackId(datum);
                    }
                    origin = Components(datum.Origin);
                    normal = Components(datum.Normal);
                    mode = "datum";
                    planeSurfaceTag = datum.Tag.ToString();
                }
                else if (face != null)
                {
                    if (!InPart(part, face))
                        throw new InvalidOperationException("Mirror plane face is not native to the work part.");
                    ReadPlanarFace(face, out origin, out normal);
                    datumPlaneId = Id(face, "mirror plane face");
                    mode = "face";
                    planeSurfaceTag = face.Tag.ToString();
                }
                else
                {
                    throw new InvalidOperationException("Mirror reference is not a native work-part DatumPlane or planar Face.");
                }
            }
            else throw new InvalidOperationException("Unsupported mirror plane option.");
            ValidatePlane(origin, normal, 1e-6);
            Feature[] parents = mirror.GetParents();
            if (parents == null)
                throw new InvalidOperationException("Mirror parent features are unavailable.");
            bool hasSeed = false;
            bool hasDatum = datumOwner == null;
            foreach (Feature parent in parents)
            {
                if (parent == null) continue;
                if (parent.Tag.Equals(seed.Tag)) hasSeed = true;
                if (datumOwner != null && parent.Tag.Equals(datumOwner.Tag)) hasDatum = true;
            }
            if (!hasSeed || !hasDatum)
                throw new InvalidOperationException("Mirror seed or datum parent does not match the builder.");
            Body[] rawBodies = SimpleFeatureVerification.GetFeatureBodies(mirror);
            List<Body> liveBodies = new List<Body>();
            HashSet<Tag> seenBodyTags = new HashSet<Tag>();
            if (rawBodies != null)
            {
                foreach (Body candidateBody in rawBodies)
                {
                    if (candidateBody == null || !InPart(part, candidateBody)) continue;
                    if (seenBodyTags.Add(candidateBody.Tag)) liveBodies.Add(candidateBody);
                }
            }
            HashSet<Tag> seedBodyTags = new HashSet<Tag>();
            AddSeedBodyTags(seed, seedBodyTags);
            List<string> bodyIds = new List<string>();
            foreach (Body liveBody in liveBodies)
            {
                if (!String.IsNullOrEmpty(liveBody.JournalIdentifier))
                    bodyIds.Add(liveBody.JournalIdentifier);
            }
            bodyIds.Sort(StringComparer.Ordinal);
            Body body = (liveBodies.Count == 1 && !seedBodyTags.Contains(liveBodies[0].Tag)) ? liveBodies[0] : null;
            Feature output = null;
            if (body != null)
            {
                bool ambiguous = false;
                foreach (Feature candidate in part.Features.GetFeatures())
                {
                    if (candidate == null || candidate.Tag.Equals(mirror.Tag) || candidate.Tag.Equals(seed.Tag)) continue;
                    if (!InPart(part, candidate)) continue;
                    Body[] candidateBodies = SimpleFeatureVerification.GetFeatureBodies(candidate);
                    if (candidateBodies == null || candidateBodies.Length != 1 || candidateBodies[0] == null) continue;
                    if (!candidateBodies[0].Tag.Equals(body.Tag)) continue;
                    if (output != null) { ambiguous = true; break; }
                    output = candidate;
                }
                if (ambiguous) output = null;
            }
            return new Dictionary<string, object> {
                { "feature_id", Id(mirror, "mirror") },
                { "seed_feature_id", Id(seed, "seed") },
                { "seed_feature_count", selected.Length },
                { "plane_mode", mode },
                { "plane_origin_mm", origin },
                { "plane_normal", normal },
                { "datum_plane_id", datumPlaneId },
                { "body_id", body == null || String.IsNullOrEmpty(body.JournalIdentifier) ? null : body.JournalIdentifier },
                { "body_tag", body == null ? null : body.Tag.ToString() },
                { "body_ids", bodyIds },
                { "body_count", liveBodies.Count },
                { "output_feature_id", output == null || String.IsNullOrEmpty(output.JournalIdentifier) ? null : output.JournalIdentifier },
                { "output_feature_tag", output == null ? null : output.Tag.ToString() }
            };
        }
        finally
        {
            if (b != null) try { b.Destroy(); }
            catch (Exception ex) { throw new ReadStateUnknownException("Mirror builder destruction failed.", ex); }
        }
    }

    public static Dictionary<string, object> ReadSimple(Session session, Part part, MirrorFeature mirror, out string planeSurfaceTag)
    {
        planeSurfaceTag = null;
        if (session == null || part == null || mirror == null)
            throw new ArgumentException("Mirror reader requires session, part, and feature.");
        Session.UndoMarkId mark;
        try { mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "S01 mirror reader"); }
        catch (Exception ex) { throw new ReadStateUnknownException("Mirror reader could not establish an undo mark.", ex); }
        Dictionary<string, object> data = null;
        Exception readError = null;
        try { data = ReadMaterialized(part, mirror, out planeSurfaceTag); }
        catch (Exception ex) { readError = ex; }
        try
        {
            session.UndoToMarkWithStatus(mark, "S01 mirror reader");
            int update = session.UpdateManager.DoUpdate(mark);
            if (update != 0) throw new InvalidOperationException("NX update returned " + update.ToString(CultureInfo.InvariantCulture));
            session.DeleteUndoMark(mark, "S01 mirror reader");
        }
        catch (Exception ex) { throw new ReadStateUnknownException("Mirror reader could not prove undo cleanup.", ex); }
        if (readError is ReadStateUnknownException) throw readError;
        if (readError != null)
        {
            InvalidOperationException invalid = readError as InvalidOperationException;
            throw new InvalidOperationException("Native mirror is not supported by the reader (" +
                readError.GetType().Name + (invalid == null ? "" : ": " + invalid.Message) + ").", readError);
        }
        return data;
    }

    // The supplied deterministic inventory must cover every relevant part object and value.
    public static Dictionary<string, object> ReadIsolated(Session session, Part part, MirrorFeature mirror, Func<string> inventory)
    {
        if (session == null || part == null || mirror == null || inventory == null)
            throw new ArgumentException("Mirror reader requires session, part, feature and inventory.");
        bool dirty = SimpleFeatureVerification.IsPartModified(part);
        string before;
        try
        {
            before = inventory();
            if (before == null || SimpleFeatureVerification.IsPartModified(part) != dirty) throw new InvalidOperationException("Initial inventory is missing or changed dirty state.");
        }
        catch (Exception ex) { throw new ReadStateUnknownException("Mirror reader could not establish an initial inventory.", ex); }
        Session.UndoMarkId mark;
        try { mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "F19 isolated mirror reader"); }
        catch (Exception ex) { throw new ReadStateUnknownException("Mirror reader could not establish an undo mark.", ex); }
        Dictionary<string, object> data = null;
        Exception readError = null;
        string ignoredPlaneTag;
        try { data = ReadMaterialized(part, mirror, out ignoredPlaneTag); }
        catch (Exception ex) { readError = ex; }
        try
        {
            session.UndoToMarkWithStatus(mark, "F19 isolated mirror reader");
            int update = session.UpdateManager.DoUpdate(mark);
            if (update != 0) throw new InvalidOperationException("NX update returned " + update.ToString(CultureInfo.InvariantCulture));
            session.DeleteUndoMark(mark, "F19 isolated mirror reader");
            if (SimpleFeatureVerification.IsPartModified(part) != dirty) throw new InvalidOperationException("Mirror read changed dirty state.");
            string after = inventory();
            if (SimpleFeatureVerification.IsPartModified(part) != dirty || !String.Equals(before, after, StringComparison.Ordinal))
                throw new InvalidOperationException("Mirror read did not restore the captured part state.");
        }
        catch (Exception ex) { throw new ReadStateUnknownException("Mirror reader could not prove state restoration.", ex); }
        if (readError is ReadStateUnknownException) throw readError;
        if (readError != null)
        {
            InvalidOperationException invalid = readError as InvalidOperationException;
            throw new InvalidOperationException("Native mirror is not supported by the reader (" +
                readError.GetType().Name + (invalid == null ? "" : ": " + invalid.Message) + ").", readError);
        }
        return data;
    }
}
