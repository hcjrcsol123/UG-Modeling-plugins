#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using Map = System.Collections.Generic.Dictionary<string, object>;
using ReadSupport = Ug11P2ReadSupport;

namespace M2NxBridge
{
    public sealed class Ug11FeatureMirrorBuilderCleanupException : Exception
    {
        public Ug11FeatureMirrorBuilderCleanupException(string message, Exception inner) : base(message, inner) { }
    }

    public sealed class Ug11FeatureMirrorDefinition
    {
        public string FeatureTag, FeatureId, FeatureType, ContainerTag, ContainerId;
        public string PlaneMode, SeedFeatureTag, SeedFeatureId, SeedFeatureType;
        public string PlaneSurfaceTag;
        public string DatumFeatureTag, DatumFeatureId, DatumFeatureType;
        public double[] PlaneOriginMm, PlaneNormal;
        public string OutputFeatureTag, OutputFeatureId, OutputFeatureType, OutputBodyTag, OutputBodyId;
        public string[] ParentTags, ParentIds, ChildTags, ChildIds;

        public Map ToMap()
        {
            return new Map(StringComparer.Ordinal)
            {
                { "feature_tag", FeatureTag }, { "feature_id", FeatureId }, { "feature_type", FeatureType },
                { "container_tag", ContainerTag }, { "container_id", ContainerId },
                { "seed_feature_tag", SeedFeatureTag }, { "seed_feature_id", SeedFeatureId }, { "seed_feature_type", SeedFeatureType },
                { "plane_mode", PlaneMode }, { "plane_surface_tag", PlaneSurfaceTag }, { "plane_origin_mm", PlaneOriginMm }, { "plane_normal", PlaneNormal },
                { "datum_plane_tag", DatumFeatureTag }, { "datum_plane_id", DatumFeatureId }, { "datum_plane_type", DatumFeatureType },
                { "output_feature_tag", OutputFeatureTag }, { "output_feature_id", OutputFeatureId },
                { "output_feature_type", OutputFeatureType }, { "body_tag", OutputBodyTag }, { "body_id", OutputBodyId },
                { "parent_tags", ParentTags }, { "parent_ids", ParentIds }, { "child_tags", ChildTags }, { "child_ids", ChildIds }
            };
        }
    }

    // Nullable seed_body_id, body_id and bounds accommodate feature-level and parent-body mirrors.
    public sealed class Ug11TagIndependentMirrorDefinition
    {
        private readonly Map values;

        internal Ug11TagIndependentMirrorDefinition(Ug11FeatureMirrorDefinition definition,
            string seedBodyId, double[] seedBounds, double[] outputBounds)
        {
            values = definition.ToMap();
            foreach (string key in new List<string>(values.Keys))
                if (key.EndsWith("_tag", StringComparison.Ordinal) || key.EndsWith("_tags", StringComparison.Ordinal))
                    values.Remove(key);
            values.Add("seed_body_id", seedBodyId);
            values.Add("seed_bounds_mm", seedBounds);
            values.Add("output_bounds_mm", outputBounds);
        }

        public Map ToMap() { return new Map(values, StringComparer.Ordinal); }
    }

    public sealed class Ug11FeatureMirrorCreateResult
    {
        public MirrorFeature MirrorFeature;
        public BodyFeature OutputFeature;
        public Body OutputBody;
        public Ug11FeatureMirrorDefinition Definition;
    }

    public static class Ug11FeatureMirrorFactory
    {
        private const string Unknown = "M3_ANALYSIS_STATE_UNKNOWN";

        internal static bool InPart(Part part, NXObject item)
        {
            return item != null && !item.IsOccurrence && item.OwningPart != null && part != null && item.OwningPart.Tag.Equals(part.Tag);
        }

        private static void Destroy(Builder builder)
        {
            try { builder.Destroy(); }
            catch (Exception ex)
            {
                throw new Ug11FeatureMirrorBuilderCleanupException("UG11 mirror builder destruction failed.", ex);
            }
        }

        private static T Isolated<T>(Part part, Func<T> read)
        {
            return ReadSupport.ReadWithUndoMark<T>(part, Unknown, delegate
            {
                try { return read(); }
                catch (Ug11FeatureMirrorBuilderCleanupException ex)
                {
                    // ReadWithUndoMark classifies builder failures by an explicit list of type names.
                    throw new M2ModelException(Unknown, ex.Message, new Map {
                        { "exception_type", ex.InnerException.GetType().Name }, { "exception_message", ex.InnerException.Message }
                    });
                }
            });
        }

        public static bool ReadSeedCreateMode(Session session, UFSession uf, Part part, Feature seed)
        {
            if (!InPart(part, seed) || (!(seed is Block) && !(seed is Extrude))) return false;
            return Isolated(part, delegate
            {
                if (seed is Block)
                {
                    BlockFeatureBuilder block = part.Features.CreateBlockFeatureBuilder((Block)seed);
                    try { return block.BooleanType.ToString() == "Create"; }
                    finally { Destroy(block); }
                }
                ExtrudeBuilder extrude = part.Features.CreateExtrudeBuilder((Extrude)seed);
                try { return extrude.BooleanOperation.Type == NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Create; }
                finally { Destroy(extrude); }
            });
        }

        // The adapter owns the outer undo mark and update.
        internal static MirrorFeature CreateFeature(Part part, Feature seed,
            ISurface existingPlaneOrNull, double[] originMm, double[] normal)
        {
            if (part == null || part.PartUnits != BasePart.Units.Millimeters || !InPart(part, seed))
                throw new ArgumentException("Mirror requires a native seed in the millimeter work part.");
            if (existingPlaneOrNull == null)
            {
                if (!Ug11FeatureMirrorSupport.ValidPlane(originMm, normal))
                    throw new ArgumentException("Provide a finite origin and unit normal for numeric mirror plane.");
            }
            else
            {
                NXObject surfaceObj = existingPlaneOrNull as NXObject;
                if (originMm != null || normal != null || surfaceObj == null || !InPart(part, surfaceObj))
                    throw new ArgumentException("Provide one work-part datum plane or planar face.");
            }

            MirrorFeature mirror;
            MirrorFeatureBuilder builder = part.Features.CreateMirrorFeatureBuilder(null);
            try
            {
                if (!builder.FeatureSet.Add(new Feature[] { seed }))
                    throw new InvalidOperationException("NX rejected the mirror seed.");
                if (existingPlaneOrNull == null)
                {
                    builder.PlaneOption = MirrorFeatureBuilder.PlaneOptions.New;
                    builder.PlaneConstructor = part.Planes.CreatePlane(
                        new Point3d(originMm[0], originMm[1], originMm[2]),
                        new Vector3d(normal[0], normal[1], normal[2]),
                        SmartObject.UpdateOption.WithinModeling);
                }
                else
                {
                    builder.PlaneOption = MirrorFeatureBuilder.PlaneOptions.Existing;
                    builder.Plane.Value = existingPlaneOrNull;
                }
                if (!builder.Validate()) throw new InvalidOperationException("NX rejected the mirror definition.");
                mirror = builder.CommitFeature() as MirrorFeature;
                if (mirror == null) throw new InvalidOperationException("NX did not return a MirrorFeature.");
            }
            finally { Destroy(builder); }
            return mirror;
        }

        public static Ug11FeatureMirrorCreateResult Create(Session session, UFSession uf, Part part, Feature seed,
            DatumPlaneFeature datumOrNull, double[] originMm, double[] normal)
        {
            if (datumOrNull != null && (!InPart(part, datumOrNull) || datumOrNull.DatumPlane == null || !InPart(part, datumOrNull.DatumPlane)))
                throw new ArgumentException("Provide a native work-part DatumPlaneFeature.");
            return Create(session, uf, part, seed, datumOrNull == null ? null : (ISurface)datumOrNull.DatumPlane, originMm, normal);
        }

        public static Ug11FeatureMirrorCreateResult Create(Session session, UFSession uf, Part part, Feature seed,
            ISurface existingPlaneOrNull, double[] originMm, double[] normal)
        {
            MirrorFeature mirror = CreateFeature(part, seed, existingPlaneOrNull, originMm, normal);
            Ug11FeatureMirrorDefinition definition = Read(session, uf, part, mirror);
            return new Ug11FeatureMirrorCreateResult
            {
                MirrorFeature = mirror,
                Definition = definition,
                OutputFeature = definition.OutputFeatureId == null ? null : ReadSupport.FindFeature(part, definition.OutputFeatureId) as BodyFeature,
                OutputBody = definition.OutputBodyId == null ? null : ReadSupport.FindBody(part, definition.OutputBodyId)
            };
        }

        private static bool SameBodyTag(Body[] bodies, Tag tag)
        {
            if (bodies == null) return false;
            for (int i = 0; i < bodies.Length; i++)
                if (bodies[i] != null && bodies[i].Tag.Equals(tag)) return true;
            return false;
        }

        internal static Body[] GetSeedBodies(Feature seed)
        {
            List<Body> result = new List<Body>();
            HashSet<Tag> seen = new HashSet<Tag>();
            if (seed == null) return result.ToArray();
            Body[] direct = SimpleFeatureVerification.GetFeatureBodies(seed);
            if (direct != null)
            {
                for (int i = 0; i < direct.Length; i++)
                {
                    Body body = direct[i];
                    if (body != null && seen.Add(body.Tag))
                        result.Add(body);
                }
            }
            PatternFeature pattern = seed as PatternFeature;
            InstanceFeature instance = seed as InstanceFeature;
            if (pattern != null || instance != null)
            {
                Body[] associated = pattern != null
                    ? pattern.GetAssociatedBodies()
                    : instance.GetAssociatedBodies();
                if (associated != null)
                {
                    for (int i = 0; i < associated.Length; i++)
                    {
                        Body body = associated[i];
                        if (body != null && seen.Add(body.Tag))
                            result.Add(body);
                    }
                }
            }
            return result.ToArray();
        }

        private static Feature ResolveDatumPlaneOwner(UFSession uf, Part part, DatumPlane plane)
        {
            if (plane == null) return null;
            Feature direct = null;
            try { direct = plane.Feature; }
            catch { direct = null; }
            if (InPart(part, direct))
                return direct;
            if (uf == null || part == null) return null;
            Feature[] features = part.Features.GetFeatures();
            if (features == null) return null;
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
                        if (planeTags[i].Equals(plane.Tag)) return csys;
                }
                catch
                {
                    // Skip unreadable DatumCsys components during owner lookup.
                }
            }
            return null;
        }

        public static BodyFeature FindOutputFeature(Part part, MirrorFeature mirror, Feature seed, Body mirroredBody)
        {
            if (part == null || mirror == null || seed == null || mirroredBody == null)
                return null;
            if (SameBodyTag(GetSeedBodies(seed), mirroredBody.Tag))
                return null;
            BodyFeature output = null;
            Feature[] features = part.Features.GetFeatures();
            if (features == null) return null;
            foreach (Feature feature in features)
            {
                BodyFeature candidate = feature as BodyFeature;
                if (candidate == null || candidate.Tag.Equals(mirror.Tag) || candidate.Tag.Equals(seed.Tag)) continue;
                Body[] bodies = SimpleFeatureVerification.GetFeatureBodies(candidate);
                foreach (Body body in bodies)
                {
                    if (body == null || !body.Tag.Equals(mirroredBody.Tag)) continue;
                    if (output != null || bodies.Length != 1 || !InPart(part, candidate))
                        return null;
                    output = candidate;
                }
            }
            if (output == null || !String.Equals(output.FeatureType, seed.FeatureType, StringComparison.Ordinal))
                return null;
            return output;
        }

        private static void Relations(Feature[] features, out string[] ids, out string[] tags)
        {
            if (features == null || features.Length == 0)
            {
                ids = new string[0];
                tags = new string[0];
                return;
            }
            List<string> idList = new List<string>(features.Length);
            List<string> tagList = new List<string>(features.Length);
            for (int i = 0; i < features.Length; i++)
            {
                if (features[i] == null) continue;
                idList.Add(ReadSupport.RequiredJournalId(features[i], "mirror relation"));
                tagList.Add(features[i].Tag.ToString());
            }
            ids = idList.ToArray();
            tags = tagList.ToArray();
            Array.Sort(ids, tags, StringComparer.Ordinal);
        }

        public static Ug11FeatureMirrorDefinition Read(Session session, UFSession uf, Part part, MirrorFeature mirror)
        {
            if (!InPart(part, mirror) || !String.Equals(mirror.FeatureType, "MIRROR_SET", StringComparison.Ordinal))
                throw new InvalidOperationException("Expected a native work-part MIRROR_SET.");
            UFSession activeUf = uf ?? UFSession.GetUFSession();
            return Isolated(part, delegate
            {
                MirrorFeatureBuilder builder = part.Features.CreateMirrorFeatureBuilder(mirror);
                try
                {
                    TaggedObject[] selected = builder.FeatureSet == null ? null : builder.FeatureSet.GetArray();
                    Feature seed = selected != null && selected.Length == 1 ? selected[0] as Feature : null;
                    if (!InPart(part, seed))
                        throw new InvalidOperationException("Expected one native work-part seed feature.");

                    string planeMode;
                    string planeSurfaceTag = null;
                    string datumFeatureTag = null;
                    string datumFeatureId = null;
                    string datumFeatureType = null;
                    double[] originArr;
                    double[] normalArr;
                    if (builder.PlaneOption == MirrorFeatureBuilder.PlaneOptions.New)
                    {
                        Plane plane = builder.PlaneConstructor;
                        NXObject[] geometry = plane == null ? null : plane.GetGeometry();
                        if (plane == null ||
                            (plane.Method != PlaneTypes.MethodType.Undefined && plane.Method != PlaneTypes.MethodType.Fixed) ||
                            (geometry != null && geometry.Length != 0))
                            throw new InvalidOperationException("Numeric mirror plane has geometry references or an unsupported method.");
                        planeMode = "numeric";
                        originArr = Ug11BoxEdgeSupport.Point(plane.Origin);
                        Vector3d n = plane.Normal;
                        normalArr = new double[] { n.X, n.Y, n.Z };
                    }
                    else if (builder.PlaneOption == MirrorFeatureBuilder.PlaneOptions.Existing)
                    {
                        DatumPlane datumPlane = builder.Plane.Value as DatumPlane;
                        if (datumPlane != null)
                        {
                            Feature owner = ResolveDatumPlaneOwner(activeUf, part, datumPlane);
                            if (!InPart(part, datumPlane) || !InPart(part, owner))
                                throw new InvalidOperationException("Expected a native work-part DatumPlaneFeature or DatumCsys internal plane.");
                            planeMode = "datum";
                            planeSurfaceTag = datumPlane.Tag.ToString();
                            datumFeatureTag = owner.Tag.ToString();
                            datumFeatureId = ReadSupport.FormatDatumPlaneReferenceId(datumPlane, owner);
                            datumFeatureType = owner.FeatureType;
                            originArr = Ug11BoxEdgeSupport.Point(datumPlane.Origin);
                            Vector3d n = datumPlane.Normal;
                            normalArr = new double[] { n.X, n.Y, n.Z };
                        }
                        else
                        {
                            Face face = builder.Plane.Value as Face;
                            if (!InPart(part, face))
                                throw new InvalidOperationException("Expected a native datum plane or planar face.");
                            int nativeType;
                            double[] point = new double[3];
                            double[] dir = new double[3];
                            double[] box = new double[6];
                            double radius;
                            double radiusData;
                            int sense;
                            activeUf.Modl.AskFaceData(face.Tag, out nativeType, point, dir, box, out radius, out radiusData, out sense);
                            if (nativeType != UFConstants.UF_MODL_PLANAR_FACE)
                                throw new InvalidOperationException("Existing mirror plane face must be planar.");
                            planeMode = "face";
                            planeSurfaceTag = face.Tag.ToString();
                            datumFeatureTag = null;
                            datumFeatureId = ReadSupport.RequiredJournalId(face, "mirror plane face");
                            datumFeatureType = "PLANAR_FACE";
                            originArr = point;
                            normalArr = dir;
                        }
                    }
                    else throw new InvalidOperationException("Unsupported mirror plane option.");

                    double[] unitNormal;
                    if (!Array.TrueForAll(originArr, ReadSupport.IsFinite) ||
                        !Ug11FeatureMirrorSupport.TryNormalizeDirection(normalArr, out unitNormal))
                        throw new InvalidOperationException("Mirror plane origin or normal is invalid.");

                    Body[] bodies = SimpleFeatureVerification.GetFeatureBodies(mirror);
                    Body[] seedBodies = GetSeedBodies(seed);
                    BodyFeature output = null;
                    string outputBodyTag = null;
                    string outputBodyId = null;
                    if (bodies.Length == 1 && InPart(part, bodies[0]) && !SameBodyTag(seedBodies, bodies[0].Tag))
                    {
                        outputBodyTag = bodies[0].Tag.ToString();
                        outputBodyId = ReadSupport.RequiredJournalId(bodies[0], "mirrored body");
                        output = FindOutputFeature(part, mirror, seed, bodies[0]);
                    }

                    Feature container = mirror.ContainerFeature as Feature;
                    Ug11FeatureMirrorDefinition d = new Ug11FeatureMirrorDefinition
                    {
                        FeatureTag = mirror.Tag.ToString(),
                        FeatureId = ReadSupport.RequiredJournalId(mirror, "mirror"),
                        FeatureType = mirror.FeatureType,
                        ContainerTag = container == null ? null : container.Tag.ToString(),
                        ContainerId = container == null ? null : container.JournalIdentifier,
                        PlaneMode = planeMode,
                        PlaneSurfaceTag = planeSurfaceTag,
                        PlaneOriginMm = originArr,
                        PlaneNormal = unitNormal,
                        SeedFeatureTag = seed.Tag.ToString(),
                        SeedFeatureId = ReadSupport.RequiredJournalId(seed, "seed"),
                        SeedFeatureType = seed.FeatureType,
                        DatumFeatureTag = datumFeatureTag,
                        DatumFeatureId = datumFeatureId,
                        DatumFeatureType = datumFeatureType,
                        OutputFeatureTag = output == null ? null : output.Tag.ToString(),
                        OutputFeatureId = output == null ? null : ReadSupport.RequiredJournalId(output, "output"),
                        OutputFeatureType = output == null ? null : output.FeatureType,
                        OutputBodyTag = outputBodyTag,
                        OutputBodyId = outputBodyId
                    };
                    Relations(mirror.GetParents(), out d.ParentIds, out d.ParentTags);
                    Relations(mirror.GetChildren(), out d.ChildIds, out d.ChildTags);
                    if (Array.IndexOf(d.ParentTags, d.SeedFeatureTag) < 0 ||
                        (d.DatumFeatureTag != null && Array.IndexOf(d.ParentTags, d.DatumFeatureTag) < 0))
                        throw new InvalidOperationException("Mirror parent set is missing seed or datum feature.");
                    return d;
                }
                finally { Destroy(builder); }
            });
        }

        public static SortedDictionary<string, Ug11FeatureMirrorDefinition> CaptureMirrorDefinitions(
            Session session, UFSession uf, Part part)
        {
            var result = new SortedDictionary<string, Ug11FeatureMirrorDefinition>(StringComparer.Ordinal);
            if (part == null || part.Features == null) return result;
            Feature[] features = part.Features.GetFeatures();
            if (features == null) return result;
            foreach (Feature feature in features)
            {
                MirrorFeature mirror = feature as MirrorFeature;
                if (mirror == null) continue;
                try
                {
                    Ug11FeatureMirrorDefinition definition = Read(session, uf, part, mirror);
                    result.Add(definition.FeatureId, definition);
                }
                catch (Ug11FeatureMirrorBuilderCleanupException)
                {
                    throw;
                }
                catch (M2ModelException ex)
                {
                    if (ReadSupport.IsUnknownClassError(ex, Unknown)) throw;
                    throw new M2ModelException("UNSUPPORTED_MIRROR_PRESERVATION", ex.Message, ex.Diagnostics);
                }
                catch (InvalidOperationException ex)
                {
                    throw new M2ModelException("UNSUPPORTED_MIRROR_PRESERVATION", ex.Message);
                }
            }
            return result;
        }

        private static double[] TryAskBoundingBox(UFSession uf, Body body)
        {
            if (uf == null || body == null) return null;
            try
            {
                double[] box = new double[6];
                uf.Modl.AskBoundingBox(body.Tag, box);
                return Array.TrueForAll(box, ReadSupport.IsFinite) ? box : null;
            }
            catch
            {
                return null;
            }
        }

        public static SortedDictionary<string, Ug11TagIndependentMirrorDefinition> CaptureTagIndependentMirrorDefinitions(
            Session session, UFSession uf, Part part)
        {
            UFSession activeUf = uf ?? UFSession.GetUFSession();
            var result = new SortedDictionary<string, Ug11TagIndependentMirrorDefinition>(StringComparer.Ordinal);
            foreach (Ug11FeatureMirrorDefinition d in CaptureMirrorDefinitions(session, activeUf, part).Values)
            {
                string seedBodyId = null;
                double[] seedBounds = null;
                double[] outputBounds = null;
                try
                {
                    Feature seed = ReadSupport.FindFeature(part, d.SeedFeatureId);
                    Body[] seedBodies = GetSeedBodies(seed);
                    if (seedBodies.Length == 1 && InPart(part, seedBodies[0]))
                    {
                        seedBodyId = ReadSupport.RequiredJournalId(seedBodies[0], "seed body");
                        seedBounds = TryAskBoundingBox(activeUf, seedBodies[0]);
                    }
                    if (d.OutputBodyId != null)
                    {
                        Body output = ReadSupport.FindBody(part, d.OutputBodyId);
                        outputBounds = TryAskBoundingBox(activeUf, output);
                    }
                    result.Add(d.FeatureId, new Ug11TagIndependentMirrorDefinition(d, seedBodyId, seedBounds, outputBounds));
                }
                catch (M2ModelException ex)
                {
                    if (ReadSupport.IsUnknownClassError(ex, Unknown)) throw;
                    throw new M2ModelException("UNSUPPORTED_MIRROR_PRESERVATION", ex.Message, ex.Diagnostics);
                }
            }
            return result;
        }
    }
}
#endif
