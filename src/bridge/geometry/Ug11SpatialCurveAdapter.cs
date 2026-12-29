#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using NXOpen;
using NXOpen.UF;
using NxSketchMcp.M2;
using M2NxBridge;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Read = Ug11P2ReadSupport;

public sealed partial class M2OpenModelAdapter : IM3SpatialCurveOperationAdapter
{
    private sealed class Ug11SpatialCurveState
    {
        internal M2ModelBinding Binding;
        internal F20SpatialGeometry Geometry;
        internal bool Consumed;
        internal Dictionary<string, SpatialCurveRecord> PriorCurvesBefore;
        internal Dictionary<Tag, string> SketchGeometryJidsBefore;
        internal string SemanticWithoutCurvesBefore;
        internal string CurveTag, CurveId, GeometryAfter;
        internal string FeatureName;
    }

    private sealed class SpatialCurveRecord
    {
        internal Curve Curve;
        internal string Id, Signature;
    }

    private static string SemanticWithoutCurves(Map snapshot, Dictionary<string, string> afterToBeforeEntityJids = null)
    {
        Map copy = new Map(snapshot);
        copy.Remove("curve_ids");
        copy.Remove("spatial_curves");
        Dictionary<string, double?> volumes;
        return Ug11InventoryRevision.SemanticProjection(copy, out volumes, afterToBeforeEntityJids);
    }

    private static Dictionary<Tag, string> CaptureSketchGeometryJids(Part part)
    {
        var jids = new Dictionary<Tag, string>();
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketches.ToArray returned null during spatial curve preparation");
        foreach (Sketch sketch in sketches)
        {
            if (sketch == null) throw new M2ModelException("MODEL_READ_FAILED", "null sketch in spatial curve inventory");
            NXObject[] members = sketch.GetAllGeometry();
            if (members == null) throw new M2ModelException("MODEL_READ_FAILED", "sketch membership unavailable");
            foreach (NXObject member in members)
            {
                if (member == null || member.Tag == Tag.Null) continue;
                string jid = Read.RequiredJournalId(member, "sketch geometry");
                string existing;
                if (jids.TryGetValue(member.Tag, out existing))
                {
                    if (!String.Equals(existing, jid, StringComparison.Ordinal))
                        throw new M2ModelException("MODEL_READ_FAILED", "inconsistent sketch geometry JournalIdentifier for tag " + member.Tag.ToString());
                }
                else
                {
                    jids.Add(member.Tag, jid);
                }
            }
        }
        return jids;
    }

    private static Dictionary<string, string> BuildSketchGeometryJidRemap(Part part, Dictionary<Tag, string> beforeByTag)
    {
        if (part == null || beforeByTag == null || beforeByTag.Count == 0) return null;
        var allBeforeJids = new HashSet<string>(StringComparer.Ordinal);
        foreach (string beforeJid in beforeByTag.Values)
            if (String.IsNullOrEmpty(beforeJid) || !allBeforeJids.Add(beforeJid)) return null;

        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null) return null;
        var currentByTag = new Dictionary<Tag, string>();
        foreach (Sketch sketch in sketches)
        {
            if (sketch == null) return null;
            NXObject[] members = sketch.GetAllGeometry();
            if (members == null) return null;
            foreach (NXObject member in members)
            {
                if (member == null || member.Tag == Tag.Null) return null;
                string afterJid = member.JournalIdentifier;
                if (String.IsNullOrEmpty(afterJid)) return null;
                string existing;
                if (currentByTag.TryGetValue(member.Tag, out existing))
                {
                    if (!String.Equals(existing, afterJid, StringComparison.Ordinal)) return null;
                }
                else
                {
                    currentByTag.Add(member.Tag, afterJid);
                }
            }
        }
        var seenAfterJids = new HashSet<string>(StringComparer.Ordinal);
        foreach (string afterJid in currentByTag.Values)
        {
            if (!seenAfterJids.Add(afterJid)) return null;
        }
        var afterToBefore = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenRemappedJids = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<Tag, string> entry in currentByTag)
        {
            string beforeJid;
            if (beforeByTag.TryGetValue(entry.Key, out beforeJid) &&
                !String.Equals(entry.Value, beforeJid, StringComparison.Ordinal))
            {
                if (String.IsNullOrEmpty(beforeJid)) return null;
                if (afterToBefore.ContainsKey(entry.Value)) return null;
                afterToBefore.Add(entry.Value, beforeJid);
                if (!seenRemappedJids.Add(beforeJid)) return null;
            }
            else
            {
                if (!seenRemappedJids.Add(entry.Value)) return null;
            }
        }
        return afterToBefore.Count == 0 ? null : afterToBefore;
    }

    // Include internal guides in preservation even though public spatial inventory omits them.
    private static Dictionary<string, SpatialCurveRecord> CaptureNonSketchCurves(Part part)
    {
        var sketchTags = new HashSet<Tag>();
        foreach (Sketch sketch in part.Sketches.ToArray())
            foreach (NXObject member in sketch.GetAllGeometry())
                if (member != null) sketchTags.Add(member.Tag);

        var records = new Dictionary<string, SpatialCurveRecord>(StringComparer.Ordinal);
        foreach (Curve curve in part.Curves.ToArray())
        {
            if (sketchTags.Contains(curve.Tag)) continue;
            Map row = (Map)Read.BuildSketchGeometry(null, new NXObject[] { curve }, "mm")[0];
            string id = (string)row["journal_id"];
            row.Remove("journal_id");
            if (!Object.Equals(row["detail_status"], "SUPPORTED"))
            {
                double[] limits = Read.NativeCurveParameterLimits(curve);
                var samples = new List<object>();
                for (int i = 0; i <= 4; i++)
                    samples.Add(Read.PointList(Read.NativeCurvePoint(curve, limits[0] + (limits[1] - limits[0]) * i / 4.0)));
                row["limits"] = limits;
                row["samples"] = samples;
            }
            records.Add(curve.Tag.ToString(), new SpatialCurveRecord {
                Curve = curve, Id = id, Signature = M2Json.CanonicalText(row)
            });
        }
        return records;
    }

    public M3PlanSnapshot PrepareSpatialCurve(M2ModelBinding binding, M3SpatialCurveRequest request)
    {
        F20SpatialGeometry geometry;
        try { geometry = F20SpatialGeometry.FromRequest(request); }
        catch (ArgumentException ex) { throw new M2ModelException("INVALID_REQUEST", ex.Message); }

        return Ug11Preparation(binding, delegate {
            Map captured;
            State state = Ug11PrepareState(binding, request.RevisionId, out captured);
            Ug11FeaturePlan plan = CreateBasePlan(binding, state, "create_spatial_curve", captured);
            plan.SpatialCurve = new Ug11SpatialCurveState {
                Binding = binding, Geometry = geometry,
                FeatureName = request.FeatureName,
                PriorCurvesBefore = CaptureNonSketchCurves(state.Part),
                SketchGeometryJidsBefore = CaptureSketchGeometryJids(state.Part),
                SemanticWithoutCurvesBefore = SemanticWithoutCurves(captured)
            };
            if (!Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(state.Part, UFSession.GetUFSession())))
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "Spatial curve preparation changed work-part objects.");
            Map view = new Map {
                { "kind", plan.Kind }, { "curve_type", request.CurveType }, { "definition_mode", request.DefinitionMode },
                { "revision_id", plan.RevisionId }, { "start_mm", F20Copy(geometry.Start) }, { "end_mm", F20Copy(geometry.End) },
                { "through_mm", F20Copy(geometry.Through) }, { "center_mm", F20Copy(geometry.Center) },
                { "normal", F20Copy(geometry.Normal) }, { "x_axis", F20Copy(geometry.X) },
                { "radius_mm", geometry.Radius }, { "signed_sweep_rad", geometry.SweepRadians }
            };
            if (geometry.Type == "spline")
            {
                view["degree"] = geometry.Degree;
                view["point_count"] = geometry.Points == null ? 0 : geometry.Points.Length;
                view["points_mm"] = F20CopyPoints(geometry.Points);
            }
            else if (geometry.Type == "helix")
            {
                view["center_mm"] = F20Copy(geometry.Center);
                view["normal"] = F20Copy(geometry.Normal);
                view["x_axis"] = F20Copy(geometry.X);
                view["radius_mm"] = geometry.Radius;
                view["pitch_mm"] = geometry.Pitch;
                view["turns"] = geometry.Turns;
                view["handedness"] = geometry.Handedness;
                view["expected_length_mm"] = geometry.ExpectedLength;
                view["point_count"] = geometry.Points == null ? 0 : geometry.Points.Length;
            }
            return new M3PlanSnapshot { Kind = plan.Kind, RevisionId = plan.RevisionId, PublicView = view, AdapterState = plan };
        });
    }

    private static bool SpatialBaselineMatches(Part part, Ug11FeaturePlan plan, Map current, Map evidence)
    {
        UFSession uf = UFSession.GetUFSession();
        Dictionary<string, double?> volumes;
        bool inventory = Ug11InventoryRevision.SemanticProjection(current, out volumes) == plan.CanonicalBefore &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        bool curves = Read.CapturePartCurvesSignature(part, null) == plan.CurvesSignatureBefore;
        bool bodies = StringDictionariesEqual(plan.BodySignaturesBefore, Read.CaptureAllBodySignaturesByTag(part));
        bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
        bool tags = Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(part, uf));
        evidence["inventory"] = inventory;
        evidence["curves"] = curves;
        evidence["body_geometry"] = bodies;
        evidence["dirty_restored"] = dirty;
        evidence["tags_restored"] = tags;
        return inventory && curves && bodies && dirty && tags;
    }

    private State RequireSpatialBinding(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        if (plan == null || plan.Kind != "create_spatial_curve" || plan.SpatialCurve == null)
            throw new M2ModelException("INVALID_PLAN", "Missing UG11 spatial curve plan.");
        State state = Require(binding);
        string reason = null;
        if (state != plan.Owner || binding != plan.SpatialCurve.Binding || !IsBindingCurrent(binding, out reason))
            throw new M2ModelException("STALE_BINDING", reason ?? "Spatial curve binding changed.");
        return state;
    }

    private M3ExecutionResult ExecuteSpatialCurvePlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        State state;
        try
        {
            state = RequireSpatialBinding(binding, plan);
            if (plan.SpatialCurve.Consumed)
                throw new M2ModelException("PLAN_ALREADY_USED", "Spatial curve plans are single-use.");
            plan.SpatialCurve.Consumed = true;
            Map current;
            Ug11PrepareState(binding, plan.RevisionId, out current);
            Map evidence = new Map();
            if (!SpatialBaselineMatches(state.Part, plan, current, evidence))
                throw new M2ModelException("STALE_PLAN", "Model changed since spatial curve preparation.", evidence);
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            bool unknown = IsAnalysisStateUnknownException(ex);
            string code = model == null ? "MODEL_READ_FAILED" : model.Code;
            return new M3ExecutionResult {
                State = unknown ? "UNKNOWN" : "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = unknown ? "M3_ANALYSIS_STATE_UNKNOWN" : code == "STALE_REVISION" ? "STALE_PLAN" : code,
                ErrorMessage = ex.Message, Result = model == null ? null : model.Diagnostics
            };
        }

        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Map result = new Map();
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(state.Session, plan.RevisionId,
            delegate {
                return state.Session.ActiveSketch == null && binding.RevisionId == plan.RevisionId &&
                    uf.Part.IsModified(part.Tag) == plan.DirtyBefore &&
                    Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(part, uf));
            },
            delegate {
                // Execute just set this mark. Use its rollback boundary for the NX update too.
                Session.UndoMarkId stepMark = state.Session.GetNewestUndoMark(Session.MarkVisibility.Invisible);
                F20SpatialGeometry g = plan.SpatialCurve.Geometry;
                Curve created;
                if (g.Type == "line")
                    created = part.Curves.CreateLine(F20Point(g.Start), F20Point(g.End));
                else if (g.Type == "arc" || g.Type == "circle")
                {
                    double sign = g.SweepRadians < 0 ? -1 : 1;
                    Vector3d y = new Vector3d(sign * g.Y[0], sign * g.Y[1], sign * g.Y[2]);
                    double start = sign * g.StartRadians;
                    while (start < 0) start += 2 * Math.PI;
                    while (start >= 2 * Math.PI) start -= 2 * Math.PI;
                    created = part.Curves.CreateArc(F20Point(g.Center), F20Vector(g.X), y,
                        g.Radius, start, start + Math.Abs(g.SweepRadians));
                }
                else if (g.Type == "spline" || g.Type == "helix")
                {
                    if (g.Points == null || g.Points.Length < 2 ||
                        (g.Parameters != null && g.Parameters.Length != g.Points.Length))
                        throw new M2ModelException("INVALID_REQUEST", "Spatial spline/helix points or parameters are invalid.");
                    UFCurve.PtSlopeCrvatr[] pts = new UFCurve.PtSlopeCrvatr[g.Points.Length];
                    for (int i = 0; i < g.Points.Length; i++)
                    {
                        pts[i] = new UFCurve.PtSlopeCrvatr {
                            point = (double[])g.Points[i].Clone(),
                            slope_type = -1,
                            slope = new double[3],
                            crvatr_type = -1,
                            crvatr = new double[3]
                        };
                    }
                    Tag splineTag;
                    UFSession.GetUFSession().Curve.CreateSplineThruPts(
                        g.Degree, 0, pts.Length, pts, g.Parameters, 1, out splineTag);
                    created = NXOpen.Utilities.NXObjectManager.Get(splineTag) as Curve;
                }
                else
                {
                    throw new M2ModelException("INVALID_REQUEST", "Unsupported spatial curve type: " + g.Type);
                }
                if (created == null) throw new M2ModelException("F20_CREATE_FAILED", "NX returned no curve.");
                NxFeatureNameHelper.Apply(created, plan.SpatialCurve.FeatureName);
                plan.SpatialCurve.CurveTag = created.Tag.ToString();
                plan.SpatialCurve.CurveId = Read.RequiredJournalId(created, "created spatial curve");
                int errors = state.Session.UpdateManager.DoUpdate(stepMark);
                if (errors != 0) throw new M2ModelException("F20_UPDATE_FAILED", "Spatial curve update error count " + errors);
                return result;
            },
            delegate {
                try
                {
                    M3VerificationResult immediate = VerifySpatialCurvePlan(binding, plan, true);
                    result["verification_checks"] = immediate.Checks;
                    if (!immediate.Verified || plan.ForcePostCommitVerificationFailureForTesting) return false;
                    foreach (var field in immediate.Result) result.Add(field.Key, field.Value);
                    plan.AppliedRevision = binding.RevisionId;
                    return true;
                }
                catch (Exception ex)
                {
                    plan.AnalysisStateUnknown = IsAnalysisStateUnknownException(ex);
                    throw;
                }
            },
            delegate {
                Map rollback = plan.RollbackFailureEvidence = new Map { { "executed", true }, { "verified", false } };
                if (plan.AnalysisStateUnknown || state.Session.ActiveSketch != null) return false;
                bool restored = SpatialBaselineMatches(part, plan, Capture(binding, state), rollback);
                rollback["verified"] = restored;
                return restored;
            },
            delegate { return binding.RevisionId; });

        if (outcome.State == "APPLIED")
        {
            SimpleFeatureVerification.RefreshViews(part);
            plan.Applied = true;
            plan.ExecutionResult = outcome;
            return outcome;
        }
        if (plan.RollbackFailureEvidence != null)
            outcome.Result["rollback_verification"] = plan.RollbackFailureEvidence;
        if (result.ContainsKey("verification_checks") && outcome.Result != result)
            outcome.Result["operation_diagnostics"] = result;
        if (outcome.State == "ROLLED_BACK")
        {
            try
            {
                outcome.Result["rollback_revision_advance"] = AdvanceVerifiedThreadRollbackRevision(binding, state, plan);
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "Spatial curve rollback revision advance failed. " + ex.Message;
            }
        }
        if (outcome.State == "UNKNOWN")
        {
            plan.AnalysisStateUnknown = true;
            if (outcome.ErrorCode == "OPERATION_OUTCOME_UNKNOWN") outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
        }
        return outcome;
    }

    private static Point3d F20Point(double[] p){return new Point3d(p[0],p[1],p[2]);}
    private static double[] F20Copy(double[] p){return p==null?null:(double[])p.Clone();}
    private static double[][] F20CopyPoints(double[][] points)
    {
        if (points == null) return null;
        double[][] copy = new double[points.Length][];
        for (int i = 0; i < points.Length; i++) copy[i] = F20Copy(points[i]);
        return copy;
    }
    private static Vector3d F20Vector(double[] p){return new Vector3d(p[0],p[1],p[2]);}
    private static double F20Distance(Point3d p,double[] q){double x=p.X-q[0],y=p.Y-q[1],z=p.Z-q[2];return Math.Sqrt(x*x+y*y+z*z);}
    private static double F20VectorDistance(Vector3d p,double[] q){double x=p.X-q[0],y=p.Y-q[1],z=p.Z-q[2];return Math.Sqrt(x*x+y*y+z*z);}
    private static bool F20ReadGeometry(Curve curve,F20SpatialGeometry expected,out Dictionary<string,object> evidence)
    {
        bool ok=false; evidence=new Dictionary<string,object>{{"curve_id",curve==null?null:curve.JournalIdentifier},{"native_curve_type",curve==null?null:curve.GetType().Name}};
        if(curve!=null)evidence["native_length_mm"]=curve.GetLength();
        Line line=curve as Line;Arc arc=curve as Arc;Spline spline=curve as Spline;
        if(expected.Type=="line" && line!=null)
        {
            ok=F20Distance(line.StartPoint,expected.Start)<=1e-6 && F20Distance(line.EndPoint,expected.End)<=1e-6;
            evidence["start_mm"]=Read.PointList(line.StartPoint);evidence["end_mm"]=Read.PointList(line.EndPoint);
        }
        else if((expected.Type=="arc" || expected.Type=="circle") && arc!=null)
        {
            Point3d center;Vector3d x,y;arc.GetOrientation(out center,out x,out y);
            Vector3d normal=Read.Cross(x,y); double sign=expected.SweepRadians<0?-1:1;
            double[] nativeNormal=new double[]{sign*expected.Normal[0],sign*expected.Normal[1],sign*expected.Normal[2]};
            Point3d start=Read.ConicPoint(center,x,y,arc.Radius,arc.Radius,0,arc.StartAngle);
            Point3d end=Read.ConicPoint(center,x,y,arc.Radius,arc.Radius,0,arc.EndAngle);
            Point3d mid=Read.ConicPoint(center,x,y,arc.Radius,arc.Radius,0,(arc.StartAngle+arc.EndAngle)/2);
            double sweep=arc.EndAngle-arc.StartAngle;
            ok=F20Distance(center,expected.Center)<=1e-6 && Math.Abs(arc.Radius-expected.Radius)<=1e-6 &&
                F20VectorDistance(normal,nativeNormal)<=1e-7 && F20Distance(start,expected.Start)<=1e-6 &&
                F20Distance(end,expected.End)<=1e-6 && F20Distance(mid,expected.Point(expected.StartRadians+expected.SweepRadians/2))<=1e-6 &&
                Math.Abs(sweep-Math.Abs(expected.SweepRadians))<=1e-7;
            if(expected.Through!=null)
            {
                double[] t=new double[]{expected.Through[0]-center.X,expected.Through[1]-center.Y,expected.Through[2]-center.Z};
                double angle=Math.Atan2(t[0]*y.X+t[1]*y.Y+t[2]*y.Z,t[0]*x.X+t[1]*x.Y+t[2]*x.Z);
                while(angle<arc.StartAngle)angle+=2*Math.PI;while(angle>arc.StartAngle+2*Math.PI)angle-=2*Math.PI;
                Point3d actual=Read.ConicPoint(center,x,y,arc.Radius,arc.Radius,0,angle);
                ok=ok && angle>arc.StartAngle && angle<arc.EndAngle && F20Distance(actual,expected.Through)<=1e-6;
                evidence["through_mm"]=Read.PointList(actual);evidence["requested_through_mm"]=F20Copy(expected.Through);evidence["through_parameter_rad"]=angle;
            }
            evidence["center_mm"]=Read.PointList(center);evidence["radius_mm"]=arc.Radius;evidence["start_mm"]=Read.PointList(start);evidence["end_mm"]=Read.PointList(end);
            evidence["mid_mm"]=Read.PointList(mid);evidence["native_normal"]=Read.VectorList(normal.X,normal.Y,normal.Z);evidence["requested_normal"]=F20Copy(expected.Normal);
            evidence["native_sweep_rad"]=sweep;evidence["requested_signed_sweep_rad"]=expected.SweepRadians;
            evidence["native_direction_mapping"]=sign<0?"reversed_native_normal_for_negative_sweep":"same_normal";
            evidence["curve_type"]=expected.Type;
        }
        else if((expected.Type=="spline" || expected.Type=="helix") && spline!=null)
        {
            evidence["curve_type"] = expected.Type;
            try
            {
                int deg, periodic, count;
                UFCurve.PtSlopeCrvatr[] pts;
                double[] parameters;
                UFSession uf = UFSession.GetUFSession();
                uf.Curve.AskSplineThruPts(spline.Tag, out deg, out periodic, out count, out pts, out parameters);
                evidence["degree"] = deg;
                evidence["point_count"] = count;
                bool metaOk = periodic == 0 && deg == expected.Degree &&
                    expected.Points != null && expected.Points.Length >= 2 &&
                    count == expected.Points.Length && pts != null && pts.Length == count &&
                    parameters != null && parameters.Length == count;
                ok = metaOk;
                if (metaOk)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (pts[i].point == null || pts[i].point.Length < 3 ||
                            !(F20Distance(new Point3d(pts[i].point[0], pts[i].point[1], pts[i].point[2]), expected.Points[i]) <= 1e-6))
                        {
                            ok = false;
                        }
                    }
                }
                if (parameters != null && parameters.Length == count && count >= 2)
                {
                    double[] startEval = new double[3];
                    double[] endEval = new double[3];
                    uf.Curve.EvaluateCurve(spline.Tag, parameters[0], 0, startEval);
                    uf.Curve.EvaluateCurve(spline.Tag, parameters[count - 1], 0, endEval);
                    Point3d startPt = new Point3d(startEval[0], startEval[1], startEval[2]);
                    Point3d endPt = new Point3d(endEval[0], endEval[1], endEval[2]);
                    if (expected.Start == null || !(F20Distance(startPt, expected.Start) <= 1e-6) ||
                        expected.End == null || !(F20Distance(endPt, expected.End) <= 1e-6))
                    {
                        ok = false;
                    }
                    evidence["start_mm"] = Read.PointList(startPt);
                    evidence["end_mm"] = Read.PointList(endPt);
                }
                else
                {
                    ok = false;
                }
                if (expected.Type == "helix")
                {
                    double tol = Math.Max(1e-2, 1e-3 * expected.Radius);
                    double[] sampleUs = new double[] { 0.25, 0.5, 0.75 };
                    double maxSampleError = 0.0;
                    bool helixSamplesOk = parameters != null && parameters.Length == count && count >= 2;
                    if (helixSamplesOk)
                    {
                        double t0 = parameters[0];
                        double t1 = parameters[count - 1];
                        for (int i = 0; i < sampleUs.Length; i++)
                        {
                            double u = sampleUs[i];
                            double[] eval = new double[3];
                            uf.Curve.EvaluateCurve(spline.Tag, t0 + (t1 - t0) * u, 0, eval);
                            double[] expectedPt = expected.HelixPoint(u);
                            double err = F20Distance(new Point3d(eval[0], eval[1], eval[2]), expectedPt);
                            if (err > maxSampleError) maxSampleError = err;
                            if (!(err <= tol)) helixSamplesOk = false;
                        }
                    }
                    if (!helixSamplesOk) ok = false;
                    evidence["pitch_mm"] = expected.Pitch;
                    evidence["turns"] = expected.Turns;
                    evidence["handedness"] = expected.Handedness;
                    evidence["radius_mm"] = expected.Radius;
                    evidence["center_mm"] = expected.Center == null ? null : Read.PointList(F20Point(expected.Center));
                    evidence["normal"] = expected.Normal == null ? null : Read.VectorList(expected.Normal[0], expected.Normal[1], expected.Normal[2]);
                    evidence["x_axis"] = expected.X == null ? null : Read.VectorList(expected.X[0], expected.X[1], expected.X[2]);
                    evidence["expected_length_mm"] = expected.ExpectedLength;
                    evidence["helix_sample_max_error_mm"] = maxSampleError;
                    evidence["helix_sample_tolerance_mm"] = tol;
                }
            }
            catch (NXException ex)
            {
                ok = false;
                evidence["read_error"] = ex.Message;
            }
        }
        evidence["status"]=ok?"VERIFIED":"MISMATCH";return ok;
    }

    private M3VerificationResult VerifySpatialCurvePlan(M2ModelBinding binding, Ug11FeaturePlan plan, bool immediate = false)
    {
        try
        {
            State state = RequireSpatialBinding(binding, plan);
            if (!immediate && (!plan.Applied || plan.ExecutionResult.State != "APPLIED"))
                throw new M2ModelException("INVALID_PLAN", "Verification requires an applied spatial curve.");
            if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "End the active sketch.");
            Part part = state.Part;
            Ug11WriteScope.Validate(state.Session, part);
            Map current = Capture(binding, state);
            Ug11SpatialCurveState spatial = plan.SpatialCurve;
            var now = CaptureNonSketchCurves(part);
            SpatialCurveRecord created;
            bool standalone = now.TryGetValue(spatial.CurveTag, out created) && created.Id == spatial.CurveId;
            Curve curve = standalone ? created.Curve : null;
            Map geometry;
            bool measured = F20ReadGeometry(curve, spatial.Geometry, out geometry);
            string geometryText = M2Json.CanonicalText(geometry);
            if (immediate)
            {
                spatial.GeometryAfter = geometryText;
                plan.CanonicalAfter = binding.CanonicalSnapshot;
            }
            else
            {
                measured &= spatial.GeometryAfter == geometryText && plan.CanonicalAfter == binding.CanonicalSnapshot &&
                    plan.AppliedRevision == binding.RevisionId;
            }

            var prior = spatial.PriorCurvesBefore;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            bool uniqueIds = true;
            foreach (SpatialCurveRecord record in now.Values)
                if (!ids.Add(record.Id)) uniqueIds = false;
            var differences = new List<object>();
            var identityMap = new List<object>();
            foreach (var pair in prior)
            {
                SpatialCurveRecord before = pair.Value, after;
                bool found = now.TryGetValue(pair.Key, out after);
                bool sameObject = found && before.Curve.Equals(after.Curve);
                bool sameGeometry = found && before.Signature == after.Signature;
                identityMap.Add(new Map {
                    { "tag", pair.Key }, { "before_id", before.Id }, { "after_id", found ? after.Id : null },
                    { "same_native_object", sameObject }, { "same_native_signature", sameGeometry },
                    { "journal_id_changed", found && before.Id != after.Id }
                });
                if (!sameObject || !sameGeometry)
                    differences.Add(new Map {
                        { "tag", pair.Key }, { "before_id", before.Id }, { "after_id", found ? after.Id : null },
                        { "before_signature", before.Signature }, { "after_signature", found ? after.Signature : null }
                    });
            }
            bool old = differences.Count == 0 && now.Count == prior.Count + 1 && uniqueIds;
            bool unique = standalone && !prior.ContainsKey(spatial.CurveTag);
            UFSession uf = UFSession.GetUFSession();
            var tags = Read.SnapshotPartObjectTags(part, uf);
            bool inventory = standalone && tags.Remove(curve.Tag);
            if (inventory && curve is Arc)
            {
                UFCurve.Arc arcData;
                uf.Curve.AskArcData(curve.Tag, out arcData);
                if (arcData.matrix_tag != Tag.Null && !plan.ObjectTagsBefore.Contains(arcData.matrix_tag))
                    tags.Remove(arcData.matrix_tag);
            }
            inventory = inventory && Read.SameTagSets(plan.ObjectTagsBefore, tags);
            Dictionary<string, string> afterToBeforeJids = BuildSketchGeometryJidRemap(part, spatial.SketchGeometryJidsBefore);
            bool semantic = spatial.SemanticWithoutCurvesBefore == SemanticWithoutCurves(current, afterToBeforeJids);
            bool bodies = Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, state.VolumeBaseline) &&
                StringDictionariesEqual(plan.BodySignaturesBefore, Read.CaptureAllBodySignaturesByTag(part));
            bool sketches = Ug11InventoryRevision.SketchesEqualIgnoringTransientPlaneIds(plan.SketchesBefore, current["sketches"], afterToBeforeJids);
            bool preserved = old && unique && standalone && semantic && inventory && bodies && sketches;
            Map preservation = new Map {
                { "prior_curves", old }, { "unique_new_curve", unique }, { "independent_of_sketch", standalone },
                { "prior_curve_differences", differences }, { "prior_curve_identity_map", identityMap },
                { "current_curve_ids_unique", uniqueIds },
                { "identity_rule", "JournalIdentifiers can be renumbered on insertion; re-inspect current IDs after the revision changes; Tags are session-local" },
                { "other_semantic_state", semantic }, { "inventory", inventory }, { "body_geometry", bodies },
                { "sketch_geometry", sketches }, { "status", preserved ? "VERIFIED" : "MISMATCH" }
            };
            bool verified = measured && preserved;
            return new M3VerificationResult {
                Verified = verified, RevisionId = binding.RevisionId,
                Checks = new Map {
                    { "curve_geometry", MakeCheck(measured, new Map { { "evidence", geometry } }) },
                    { "model_preservation", MakeCheck(preserved, new Map { { "evidence", preservation } }) }
                },
                Result = new Map {
                    { "kind", plan.Kind }, { "curve_id", spatial.CurveId }, { "revision_id", binding.RevisionId },
                    { "native_curve_type", geometry["native_curve_type"] }, { "geometry", geometry },
                    { "model_preservation", preservation }
                },
                ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
                ErrorMessage = verified ? null : "Spatial curve geometry or preservation differs."
            };
        }
        catch (Exception ex)
        {
            if (immediate) throw;
            if (IsAnalysisStateUnknownException(ex))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Spatial curve verification could not confirm model state", ex);
            M2ModelException model = ex as M2ModelException;
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId,
                model == null ? "PART_VERIFICATION_FAILED" : model.Code, ex.Message, "create_spatial_curve");
        }
    }
}
#endif
