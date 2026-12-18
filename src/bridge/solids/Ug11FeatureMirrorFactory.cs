#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using ReadSupport = Ug11P2ReadSupport;
using Map = System.Collections.Generic.Dictionary<string, object>;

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
                { "plane_mode", PlaneMode }, { "plane_origin_mm", PlaneOriginMm }, { "plane_normal", PlaneNormal },
                { "datum_plane_tag", DatumFeatureTag }, { "datum_plane_id", DatumFeatureId }, { "datum_plane_type", DatumFeatureType },
                { "output_feature_tag", OutputFeatureTag }, { "output_feature_id", OutputFeatureId },
                { "output_feature_type", OutputFeatureType }, { "body_tag", OutputBodyTag }, { "body_id", OutputBodyId },
                { "parent_tags", ParentTags }, { "parent_ids", ParentIds }, { "child_tags", ChildTags }, { "child_ids", ChildIds }
            };
        }
    }

    // Both boxes are checked at capture time. Only a downstream edit may change their dimensions.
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
            return item != null && !item.IsOccurrence && item.OwningPart != null && item.OwningPart.Tag.Equals(part.Tag);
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
        public static Ug11FeatureMirrorCreateResult Create(Session session, UFSession uf, Part part, Feature seed,
            DatumPlaneFeature datumOrNull, double[] originMm, double[] normal)
        {
            if (part.PartUnits != BasePart.Units.Millimeters || !InPart(part, seed))
                throw new ArgumentException("Mirror requires a native seed in the millimeter work part.");
            if (datumOrNull == null ? !Ug11FeatureMirrorSupport.ValidPlane(originMm, normal) :
                originMm != null || normal != null || !InPart(part, datumOrNull) || !InPart(part, datumOrNull.DatumPlane))
                throw new ArgumentException("Provide one numeric plane or one work-part datum.");

            MirrorFeature mirror;
            MirrorFeatureBuilder builder = part.Features.CreateMirrorFeatureBuilder(null);
            try
            {
                if (!builder.FeatureSet.Add(new Feature[] { seed }))
                    throw new InvalidOperationException("NX rejected the mirror seed.");
                if (datumOrNull == null)
                {
                    builder.PlaneOption = MirrorFeatureBuilder.PlaneOptions.New;
                    builder.PlaneConstructor = part.Planes.CreatePlane(new Point3d(originMm[0], originMm[1], originMm[2]),
                        new Vector3d(normal[0], normal[1], normal[2]), SmartObject.UpdateOption.WithinModeling);
                }
                else
                {
                    builder.PlaneOption = MirrorFeatureBuilder.PlaneOptions.Existing;
                    builder.Plane.Value = datumOrNull.DatumPlane;
                }
                if (!builder.Validate()) throw new InvalidOperationException("NX rejected the mirror definition.");
                mirror = builder.CommitFeature() as MirrorFeature;
                if (mirror == null) throw new InvalidOperationException("NX did not return a MirrorFeature.");
            }
            finally { Destroy(builder); }

            Ug11FeatureMirrorDefinition definition = Read(session, uf, part, mirror);
            return new Ug11FeatureMirrorCreateResult
            {
                MirrorFeature = mirror, Definition = definition,
                OutputFeature = (BodyFeature)ReadSupport.FindFeature(part, definition.OutputFeatureId),
                OutputBody = ReadSupport.FindBody(part, definition.OutputBodyId)
            };
        }

        public static BodyFeature FindOutputFeature(Part part, MirrorFeature mirror, Feature seed, Body mirroredBody)
        {
            BodyFeature output = null;
            foreach (Feature feature in part.Features.GetFeatures())
            {
                BodyFeature candidate = feature as BodyFeature;
                if (candidate == null || candidate.Tag.Equals(mirror.Tag) || candidate.Tag.Equals(seed.Tag)) continue;
                Body[] bodies = candidate.GetBodies();
                foreach (Body body in bodies)
                {
                    if (!body.Tag.Equals(mirroredBody.Tag)) continue;
                    if (output != null || bodies.Length != 1 || !InPart(part, candidate))
                        throw new InvalidOperationException("Mirror output body ownership is ambiguous.");
                    output = candidate;
                }
            }
            if (output == null || output.FeatureType != seed.FeatureType || output.ContainerFeature != null ||
                output.GetParents().Length != 0 || output.GetChildren().Length != 0)
                throw new InvalidOperationException("Expected an independent mirror output of the seed type.");
            return output;
        }

        private static void Relations(Feature[] features, out string[] ids, out string[] tags)
        {
            ids = new string[features.Length];
            tags = new string[features.Length];
            for (int i = 0; i < features.Length; i++)
            {
                ids[i] = ReadSupport.RequiredJournalId(features[i], "mirror relation");
                tags[i] = features[i].Tag.ToString();
            }
            Array.Sort(ids, tags, StringComparer.Ordinal);
        }

        public static Ug11FeatureMirrorDefinition Read(Session session, UFSession uf, Part part, MirrorFeature mirror)
        {
            if (!InPart(part, mirror) || mirror.FeatureType != "MIRROR_SET")
                throw new InvalidOperationException("Expected a native work-part MIRROR_SET.");
            return Isolated(part, delegate
            {
                MirrorFeatureBuilder builder = part.Features.CreateMirrorFeatureBuilder(mirror);
                try
                {
                    TaggedObject[] selected = builder.FeatureSet.GetArray();
                    Feature seed = selected.Length == 1 ? selected[0] as Feature : null;
                    if (!InPart(part, seed) || (!(seed is Block) && !(seed is Extrude)))
                        throw new InvalidOperationException("Expected one native Block or Extrude seed.");

                    DatumPlaneFeature datum = null;
                    Point3d origin;
                    Vector3d normal;
                    if (builder.PlaneOption == MirrorFeatureBuilder.PlaneOptions.New)
                    {
                        Plane plane = builder.PlaneConstructor;
                        if ((plane.Method != PlaneTypes.MethodType.Undefined && plane.Method != PlaneTypes.MethodType.Fixed) ||
                            plane.GetGeometry().Length != 0)
                            throw new InvalidOperationException("Numeric mirror plane has geometry references or an unsupported method.");
                        origin = plane.Origin;
                        normal = plane.Normal;
                    }
                    else if (builder.PlaneOption == MirrorFeatureBuilder.PlaneOptions.Existing)
                    {
                        DatumPlane plane = builder.Plane.Value as DatumPlane;
                        datum = plane == null ? null : plane.Feature as DatumPlaneFeature;
                        if (!InPart(part, plane) || !InPart(part, datum) || !datum.DatumPlane.Tag.Equals(plane.Tag))
                            throw new InvalidOperationException("Expected a native datum plane feature.");
                        origin = plane.Origin;
                        normal = plane.Normal;
                    }
                    else throw new InvalidOperationException("Unsupported mirror plane option.");

                    Body[] bodies = ((BodyFeature)mirror).GetBodies();
                    if (bodies.Length != 1 || !InPart(part, bodies[0]) || !bodies[0].IsSolidBody)
                        throw new InvalidOperationException("Expected one mirrored solid.");
                    BodyFeature output = FindOutputFeature(part, mirror, seed, bodies[0]);
                    Feature container = mirror.ContainerFeature as Feature;
                    Ug11FeatureMirrorDefinition d = new Ug11FeatureMirrorDefinition
                    {
                        FeatureTag = mirror.Tag.ToString(), FeatureId = ReadSupport.RequiredJournalId(mirror, "mirror"),
                        FeatureType = mirror.FeatureType, ContainerTag = container == null ? null : container.Tag.ToString(),
                        ContainerId = container == null ? null : container.JournalIdentifier,
                        PlaneMode = datum == null ? "numeric" : "datum", PlaneOriginMm = Ug11BoxEdgeSupport.Point(origin),
                        PlaneNormal = new double[] { normal.X, normal.Y, normal.Z },
                        SeedFeatureTag = seed.Tag.ToString(), SeedFeatureId = ReadSupport.RequiredJournalId(seed, "seed"),
                        SeedFeatureType = seed.FeatureType, DatumFeatureTag = datum == null ? null : datum.Tag.ToString(),
                        DatumFeatureId = datum == null ? null : ReadSupport.RequiredJournalId(datum, "datum"),
                        DatumFeatureType = datum == null ? null : datum.FeatureType,
                        OutputFeatureTag = output.Tag.ToString(), OutputFeatureId = ReadSupport.RequiredJournalId(output, "output"),
                        OutputFeatureType = output.FeatureType, OutputBodyTag = bodies[0].Tag.ToString(),
                        OutputBodyId = ReadSupport.RequiredJournalId(bodies[0], "mirrored body")
                    };
                    Relations(mirror.GetParents(), out d.ParentIds, out d.ParentTags);
                    Relations(mirror.GetChildren(), out d.ChildIds, out d.ChildTags);
                    if (!Ug11FeatureMirrorSupport.ValidPlane(d.PlaneOriginMm, d.PlaneNormal) ||
                        d.ParentTags.Length != (datum == null ? 1 : 2) || Array.IndexOf(d.ParentTags, d.SeedFeatureTag) < 0 ||
                        (datum != null && Array.IndexOf(d.ParentTags, d.DatumFeatureTag) < 0))
                        throw new InvalidOperationException("Mirror plane or parent set differs from its definition.");
                    return d;
                }
                finally { Destroy(builder); }
            });
        }

        public static SortedDictionary<string, Ug11FeatureMirrorDefinition> CaptureMirrorDefinitions(
            Session session, UFSession uf, Part part)
        {
            var result = new SortedDictionary<string, Ug11FeatureMirrorDefinition>(StringComparer.Ordinal);
            foreach (Feature feature in part.Features.GetFeatures())
            {
                MirrorFeature mirror = feature as MirrorFeature;
                if (mirror == null) continue;
                try
                {
                    Ug11FeatureMirrorDefinition definition = Read(session, uf, part, mirror);
                    result.Add(definition.FeatureId, definition);
                }
                catch (M2ModelException ex)
                {
                    if (ReadSupport.IsUnknownClassError(ex, Unknown)) throw;
                    throw new M2ModelException("UNSUPPORTED_MIRROR_PRESERVATION", ex.Message, ex.Diagnostics);
                }
            }
            return result;
        }

        public static SortedDictionary<string, Ug11TagIndependentMirrorDefinition> CaptureTagIndependentMirrorDefinitions(
            Session session, UFSession uf, Part part)
        {
            var result = new SortedDictionary<string, Ug11TagIndependentMirrorDefinition>(StringComparer.Ordinal);
            foreach (Ug11FeatureMirrorDefinition d in CaptureMirrorDefinitions(session, uf, part).Values)
            {
                Feature seed = ReadSupport.FindFeature(part, d.SeedFeatureId);
                Body output = ReadSupport.FindBody(part, d.OutputBodyId);
                Body source;
                double[] box;
                try
                {
                    source = Ug11FeatureMirrorSupport.SeedBox(session, uf, part, seed, false, out box);
                    ExpectedReflectedBox expected = new ExpectedReflectedBox(box, d.PlaneOriginMm, d.PlaneNormal);
                    if (d.ContainerTag != null || !Ug11FeatureMirrorSupport.MirroredBoxMatches(uf, part, output, expected))
                        throw new M2ModelException("UNSUPPORTED_MIRROR_PRESERVATION", "Existing mirror differs: " + d.FeatureId);
                    result.Add(d.FeatureId, new Ug11TagIndependentMirrorDefinition(d,
                        ReadSupport.RequiredJournalId(source, "seed body"), box, expected.BoundsMm));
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
