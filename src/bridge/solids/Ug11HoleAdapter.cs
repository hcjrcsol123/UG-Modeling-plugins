#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using M2NxBridge;
using Map = System.Collections.Generic.Dictionary<string, object>;
using ReadSupport = Ug11P2ReadSupport;

public sealed partial class M2OpenModelAdapter : IM3HoleOperationAdapter
{
    private const string HoleKind = "create_hole";
    private const string HoleUnknown = "M3_ANALYSIS_STATE_UNKNOWN";

    public M3PlanSnapshot PrepareHole(M2ModelBinding binding, M3HoleRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        return Ug11Preparation(binding, delegate
        {
            M3HoleRequest input = Ug11HoleSupport.NormalizeAndValidateRequest(request);
            input.FeatureName = request.FeatureName;
            Map captured;
            State state = Ug11PrepareState(binding, input.RevisionId, out captured);
            Ug11FeaturePlan plan = CreateBasePlan(binding, state, HoleKind, captured);
            Part part = state.Part;
            UFSession uf = UFSession.GetUFSession();
            Body targetBody;
            try { targetBody = ReadSupport.FindBody(part, input.TargetBodyId); }
            catch (M2ModelException ex)
            {
                if (ex.Code != "BODY_NOT_FOUND" && ex.Code != "AMBIGUOUS_BODY") throw;
                throw new M2ModelException("UNSUPPORTED_BODY", ex.Message);
            }
            if (targetBody == null || !targetBody.IsSolidBody || targetBody.IsOccurrence)
                throw new M2ModelException("UNSUPPORTED_BODY", "Hole target must identify one solid body.");
            plan.TargetBody = targetBody;
            plan.TargetBodyId = input.TargetBodyId;
            plan.TargetBodyTag = targetBody.Tag.ToString();
            Map entry = Ug11HoleSupport.VerifyEntryEvidence(uf, targetBody, input);
            F14ThreadStandardResult standard = input.Kind == "threaded"
                ? Ug11HoleSupport.ReadThreadStandard(state.Session, input) : null;
            Ug11HoleState hole = new Ug11HoleState {
                Binding = binding, Request = input, ThreadStandard = standard, EntryCheck = entry
            };
            try
            {
                CaptureHoleInventory(state, hole);
                hole.HolesBefore = Ug11HoleSupport.CaptureHoleBaseline(state.Session, uf, part);
                hole.CurveInventoryBefore = Ug11HoleSupport.CaptureCurveInventory(part, uf);
            }
            catch (Exception ex)
            {
                if (HoleUnknownError(ex)) throw Ug11ExtrudeSupport.AnalysisStateUnknown("Hole preparation cleanup failed", ex);
                throw;
            }
            if (!ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf)))
                throw new M2ModelException(HoleUnknown, "Hole preparation changed the work part inventory.");
            if (!hole.SelectorsValidBefore)
                throw new M2ModelException("M4_SUPPORT_ASSOCIATION_FAILED", "Invalid M4 selector support.",
                    new Map { { "support_associations", hole.AssociationsBefore } });
            hole.TargetBodyBefore = Ug11HoleSupport.ToBodyMeasurementRecord(
                Ug11ExtrudeSupport.FindBodyMeasure(hole.BodiesBefore, plan.TargetBodyId));
            hole.NonTargetBodiesBefore = Ug11HoleSupport.ToBodyMeasurementRecords(hole.BodiesBefore, plan.TargetBodyId);
            plan.Hole = hole;
            Map view = new Map(StringComparer.Ordinal) {
                { "kind", HoleKind }, { "revision_id", plan.RevisionId },
                { "target_body_id", plan.TargetBodyId }, { "hole_kind", input.Kind },
                { "depth_mode", input.DepthMode }, { "position_mm", ReadSupport.NumberList(input.PositionMm) },
                { "direction", ReadSupport.NumberList(input.Direction) },
                { "target_body_before", hole.TargetBodyBefore }, { "non_target_bodies_before", hole.NonTargetBodiesBefore },
                { "physical_thread_geometry", false }, { "entry_check", entry }
            };
            if (input.DepthMode == "blind") view.Add("hole_depth_mm", input.HoleDepthMm);
            if (input.Kind != "threaded") view.Add("diameter_mm", input.DiameterMm);
            if (input.Kind == "counterbore") { view.Add("counterbore_diameter_mm", input.CounterboreDiameterMm); view.Add("counterbore_depth_mm", input.CounterboreDepthMm); }
            if (input.Kind == "countersink") { view.Add("countersink_diameter_mm", input.CountersinkDiameterMm); view.Add("countersink_angle_deg", input.CountersinkAngleDeg); }
            if (input.Kind == "threaded")
            {
                view.Add("thread_standard", input.ThreadStandard); view.Add("thread_size", input.ThreadSize);
                view.Add("radial_engage", input.RadialEngage); view.Add("pitch_mm", input.PitchMm);
                view.Add("hand", input.Hand); view.Add("thread_depth_mm", input.ThreadDepthMm);
            }
            if (standard != null) view.Add("thread_standard_table", Ug11HoleSupport.StandardEvidence(standard));
            return new M3PlanSnapshot { Kind = HoleKind, RevisionId = plan.RevisionId,
                BodyId = plan.TargetBodyId, PublicView = view, AdapterState = plan };
        });
    }

    private static bool HoleBaselineMatches(State state, Ug11FeaturePlan plan, Ug11HoleState hole,
        Map captured, Map evidence, out bool geometry)
    {
        UFSession uf = UFSession.GetUFSession();
        Ug11HoleState before = hole, now = new Ug11HoleState();
        CaptureHoleInventory(state, now);
        Dictionary<string, double?> volumes;
        bool canonical = Ug11InventoryRevision.SemanticProjection(captured, out volumes) == plan.CanonicalBefore &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        Map measurements, fingerprints;
        bool measured = Ug11BooleanSupport.BooleanBodyMeasuresEqual(before.BodiesBefore, now.BodiesBefore, null, false, out measurements);
        bool prints = Ug11ExtrudeSupport.BodyFingerprintsEqual(before.BodyPrintsBefore, now.BodyPrintsBefore, out fingerprints);
        bool signatures = StringDictionariesEqual(plan.BodySignaturesBefore, ReadSupport.CaptureAllBodySignaturesByTag(state.Part));
        bool helpers = Ug11HoleSupport.HelpersMatch(before.PointsBefore, now.PointsBefore, before.DirectionTagsBefore, now.DirectionTagsBefore,
            null, null, null);
        bool curves = Ug11HoleSupport.CurveInventoriesEqual(hole.CurveInventoryBefore,
            Ug11HoleSupport.CaptureCurveInventory(state.Part, uf));
        geometry = measured && prints && signatures && helpers && curves;
        bool expressions = M2Json.CanonicalText(before.ExpressionsBefore) == M2Json.CanonicalText(now.ExpressionsBefore);
        bool selectors = HoleSelectorsPreserved(before, now);
        bool definitions = HoleDefinitionsPreserved(before, now, evidence);
        string reason;
        bool holes = Ug11HoleSupport.HoleBaselinesEqual(hole.HolesBefore,
            Ug11HoleSupport.CaptureHoleBaseline(state.Session, uf, state.Part), null, out reason);
        evidence["canonical_restored"] = canonical;
        evidence["body_measures_restored"] = measured;
        evidence["fingerprints_restored"] = prints;
        evidence["body_signatures_restored"] = signatures;
        evidence["helpers_restored"] = helpers;
        evidence["curves_restored"] = curves;
        evidence["expressions_restored"] = expressions;
        evidence["support_associations_restored"] = selectors;
        evidence["existing_holes_restored"] = holes;
        if (!holes) evidence["hole_difference"] = reason;
        if (!measured) evidence["measurements"] = measurements;
        if (!prints) evidence["fingerprints"] = fingerprints;
        return geometry && canonical && expressions && selectors && definitions && holes;
    }

    private static bool HoleHistoryPreserved(Ug11FeaturePlan plan, List<object> features, HashSet<string> owned)
    {
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (Map prior in plan.FeaturesBefore)
            if (((List<object>)prior["body_ids"]).Contains(plan.TargetBodyId))
                owners.Add((string)prior["journal_id"]);
        var added = new HashSet<string>(StringComparer.Ordinal);
        var retained = new List<object>();
        foreach (Map row in features)
        {
            string id = (string)row["journal_id"];
            if (owned.Contains(id))
            {
                if (!added.Add(id)) return false;
                foreach (string parent in (List<object>)row["parent_ids"])
                    if (!owned.Contains(parent) && !owners.Contains(parent)) return false;
                continue;
            }
            var copy = new Map(row, StringComparer.Ordinal);
            var children = new List<object>((List<object>)row["child_ids"]);
            if (owners.Contains(id)) children.RemoveAll(child => owned.Contains((string)child));
            copy["child_ids"] = children;
            retained.Add(copy);
        }
        return added.SetEquals(owned) && M2Json.CanonicalText(retained) == M2Json.CanonicalText(plan.FeaturesBefore);
    }

    private static bool HoleExpressionsPreserved(Map before, Map after, Map definition,
        HashSet<string> owned, HashSet<string> ownedFeatureTags, Map evidence)
    {
        var errors = new List<string>();
        foreach (var pair in before)
        {
            object current;
            if (!after.TryGetValue(pair.Key, out current) || M2Json.CanonicalText(current) != M2Json.CanonicalText(pair.Value))
                errors.Add("prior_expression_modified:" + pair.Key);
        }
        var proved = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Map row in (List<Map>)definition["feature_expressions"])
        {
            string tag = (string)row["tag"];
            if (before.ContainsKey(tag)) continue;
            // UG11 can list an unused depth on the internal hole without an owner or users.
            string listedBy = row["listed_by_feature_id"] as string;
            string owner = row["owner_feature_tag"] as string;
            string[] users = (string[])row["user_feature_tags"];
            bool listedByOwned = listedBy != null && owned.Contains(listedBy);
            bool ownerOwned = owner != null && ownedFeatureTags.Contains(owner);
            bool usersAllOwned = Array.TrueForAll(users, ownedFeatureTags.Contains);
            bool hasOwnedProvenance = listedByOwned || ownerOwned || (users.Length > 0 && usersAllOwned);
            if (!after.ContainsKey(tag) ||
                (listedBy != null && !owned.Contains(listedBy)) ||
                (owner != null && !ownedFeatureTags.Contains(owner)) ||
                !usersAllOwned ||
                !hasOwnedProvenance)
                errors.Add("expression_ownership:" + tag);
            proved.Add(tag);
            names.Add((string)row["name"]);
        }
        foreach (string tag in after.Keys)
            if (!before.ContainsKey(tag) && !proved.Contains(tag)) errors.Add("unexpected_expression:" + tag);
        evidence["errors"] = errors;
        evidence["owned_expression_names"] = ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(names));
        return errors.Count == 0;
    }

    private static Map HoleCheck(bool ok, Map evidence)
    {
        return new Map { { "status", ok ? "VERIFIED" : "MISMATCH" }, { "evidence", evidence } };
    }

    private static M3VerificationResult ReadHoleResult(M2ModelBinding binding, State state,
        Ug11FeaturePlan plan, bool committing)
    {
        Ug11HoleState hole = plan.Hole;
        M3HoleRequest input = hole.Request;
        bool threaded = input.Kind == "threaded";
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Ug11WriteScope.Validate(state.Session, part);
        HolePackage package = (HolePackage)ReadSupport.FindFeature(part, hole.CreatedFeatureId);
        Body target = ReadSupport.FindBody(part, plan.TargetBodyId);
        Map definition = Ug11HoleFactory.Read(state.Session, uf, part, package);
        List<string> failed;
        Map definitionEvidence = Ug11HoleSupport.VerifyDefinitionMatches(input, hole.ThreadStandard, definition, out failed);
        bool identity = package.Tag.Equals(hole.CreatedFeatureTag) && target.Tag.ToString() == plan.TargetBodyTag &&
            ((string[])definition["target_body_tags"])[0] == plan.TargetBodyTag &&
            (committing || Ug11HoleSupport.NativeIdentitiesMatch(hole.NativeDefinition, definition, threaded));
        bool native = failed.Count == 0 && identity;
        if (!identity)
        {
            definitionEvidence["status"] = "MISMATCH";
            ((List<object>)definitionEvidence["failed_fields"]).Add("native_identity");
        }
        if (committing && !native)
        {
            hole.Failure = new Map { { "hole_definition", definitionEvidence } };
            throw new M2ModelException("F14_DEFINITION_MISMATCH", "Native hole definition differs from its request.");
        }

        Map coverage;
        double tap = threaded ? hole.ThreadStandard.TapDrillDiameterMm : 0.0;
        bool covered = V2HoleCoverage.Verify(part, target, package, input, tap, out coverage);
        bool associated = Ug11HoleSupport.VerifyThreadWallAssociation(input, plan.TargetBodyTag, definition, coverage);
        if (committing && (!covered || !associated))
        {
            hole.Failure = new Map { { "hole_definition", definitionEvidence }, { "hole_coverage", coverage },
                { "thread_wall_association", associated ? "VERIFIED" : "MISMATCH" } };
            throw new M2ModelException(covered ? "F14_DEFINITION_MISMATCH" : "F14_COVERAGE_UNPROVEN",
                "Native hole coverage or thread wall association could not be verified.");
        }
        if (!associated) coverage["thread_wall_association"] = "MISMATCH";
        covered &= associated;

        Map captured = Capture(binding, state);
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(captured, out volumes);
        Ug11HoleState before = hole, now = new Ug11HoleState();
        CaptureHoleInventory(state, now);
        var signatures = ReadSupport.CaptureAllBodySignaturesByTag(part);
        var affected = Ug11ExtrudeSupport.ResolveAffectedBodies(now.BodiesBefore, package);
        Map effect;
        bool effectOk = Ug11HoleSupport.VerifyBodyEffect(before.BodiesBefore, plan.TargetBodyId, plan.TargetBodyTag,
            affected, now.BodiesBefore, before.BodyPrintsBefore, now.BodyPrintsBefore, plan.BodySignaturesBefore, signatures, out effect);
        Map geometry = Ug11RevolveSupport.CaptureF13RevolveOutputGeometry(part, affected);
        Map geometryCompEv = null;
        bool geometryOk = committing || Ug11BooleanSupport.BooleanOutputGeometryEqual(
            hole.ResultGeometry, geometry, true, out geometryCompEv);
        Map geometryEvidence = new Map {
            { "matches_execute", geometryOk },
            { "comparison", "native hole output geometry with bounded measurement roundoff" }
        };
        if (!committing) geometryEvidence["result_geometry_comparison"] = geometryCompEv;
        List<Map> curves = Ug11HoleSupport.CaptureCurveInventory(part, uf);
        bool curvesOk;
        Map curveEvidence = Ug11HoleSupport.VerifyCurveInventory(hole.CurveInventoryBefore, curves, threaded,
            threaded ? Ug11HoleFactory.GetSymbolicThreadArcTags(part, package) : null, out curvesOk);
        curveEvidence["native_symbol_entities"] = threaded ? definition["thread_symbol_entities"] : null;
        curvesOk &= committing || Ug11HoleSupport.CurveInventoriesEqual(hole.CurveInventoryAfter, curves);
        bool helpers = Ug11HoleSupport.HelpersMatch(before.PointsBefore, now.PointsBefore, before.DirectionTagsBefore, now.DirectionTagsBefore,
            (string)definition["point_tag"], (string)definition["section_source_point_tag"], (string)definition["direction_tag"])
           ;
        bool support = HoleSelectorsPreserved(before, now);
        Map internalHole = (Map)definition["hole_ownership"];
        var owned = new HashSet<string>(StringComparer.Ordinal) {
            hole.CreatedFeatureId, (string)internalHole["id"]
        };
        var ownedFeatureTags = new HashSet<string>(StringComparer.Ordinal) {
            hole.CreatedFeatureTag.ToString(), (string)internalHole["tag"]
        };
        if (threaded)
        {
            Map thread = (Map)definition["thread_ownership"];
            owned.Add((string)thread["id"]);
            ownedFeatureTags.Add((string)thread["tag"]);
        }
        bool features = owned.Count == (threaded ? 3 : 2) &&
            HoleHistoryPreserved(plan, (List<object>)captured["features"], owned);
        bool sketches = Ug11InventoryRevision.SketchesEqualIgnoringTransientPlaneIds(plan.SketchesBefore, captured["sketches"]);
        string reason;
        bool holes = Ug11HoleSupport.HoleBaselinesEqual(hole.HolesBefore,
            Ug11HoleSupport.CaptureHoleBaseline(state.Session, uf, part, hole.CreatedFeatureId), null, out reason);
        Map preservation = new Map {
            { "owned_feature_ids", ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(owned)) },
            { "feature_history_preserved", features }, { "sketches_preserved", sketches },
            { "existing_hole_definitions_preserved", holes }, { "curves_preserved", curvesOk },
            { "helpers_preserved", helpers }
        };
        if (!holes) preservation["hole_difference"] = reason;
        bool definitions = HoleDefinitionsPreserved(before, now, preservation);
        bool expressions = HoleExpressionsPreserved(before.ExpressionsBefore, now.ExpressionsBefore, definition,
            owned, ownedFeatureTags, preservation);
        expressions &= committing || M2Json.CanonicalText(hole.ExpressionsAfter) == M2Json.CanonicalText(now.ExpressionsBefore);
        preservation["expression_preservation"] = new Map { { "preserved", expressions } };
        bool preserved = features && sketches && holes && curvesOk && helpers && definitions && expressions;
        preservation["status"] = preserved ? "VERIFIED" : "MISMATCH";
        bool history = features && binding.RevisionId != plan.RevisionId;
        Map bodies = new Map();
        bool bodiesOk = effectOk;
        if (!committing)
        {
            Map measurements, fingerprints;
            bool measured = Ug11BooleanSupport.BooleanBodyMeasuresEqual(plan.ExtrudeBodiesAfter, now.BodiesBefore,
                Ug11BooleanSupport.BodyMeasureTagSet(plan.AffectedBodies), true, out measurements);
            bool exact;
            List<string> acceptedTags;
            List<object> acceptedDiffs;
            int acceptedCount, omittedCount;
            bool prints = Ug11RevolveSupport.F13AffectedBodyFingerprintsMatch(
                plan.BodyFingerprintsAfter, now.BodyPrintsBefore, plan.AffectedBodies, affected,
                out fingerprints, out exact, out acceptedTags, out acceptedDiffs, out acceptedCount, out omittedCount);
            if (!exact)
                Ug11RevolveSupport.AddF13FingerprintCanonicalDiffEvidence(plan.BodyFingerprintsAfter,
                    now.BodyPrintsBefore, acceptedTags, acceptedDiffs, acceptedCount, omittedCount, fingerprints);
            bodiesOk = measured && prints;
            bodies["measurements"] = measurements;
            bodies["complete_geometry_fingerprints"] = fingerprints;
            history &= binding.RevisionId == plan.AppliedRevision && canonical == plan.CanonicalAfter &&
                Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumes) &&
                StringDictionariesEqual(plan.BodySignaturesAfter, signatures);
            preservation["curve_inventory"] = curveEvidence;
        }
        Map checks = new Map {
            { "hole_definition", HoleCheck(native, definitionEvidence) },
            { "hole_coverage", HoleCheck(covered, coverage) },
            { "model_preservation", HoleCheck(preserved, preservation) },
            { "body_effect", HoleCheck(effectOk, effect) },
            { "geometry", HoleCheck(geometryOk, geometryEvidence) },
            { "bodies", HoleCheck(bodiesOk, bodies) },
            { "history", HoleCheck(history, new Map { { "matches_execute", history } }) },
            { "support_associations", HoleCheck(support, new Map { { "associations", now.AssociationsBefore } }) }
        };
        bool verified = native && covered && preserved && effectOk && geometryOk && bodiesOk && history && support;
        var ids = new List<string>();
        foreach (Ug11BodyMeasure body in affected) ids.Add(body.Id);
        ids.Sort(StringComparer.Ordinal);
        Map result = new Map {
            { "kind", HoleKind }, { "feature_id", hole.CreatedFeatureId }, { "body_id", ids.Count == 1 ? ids[0] : null },
            { "body_ids", ReadSupport.ObjectStrings(ids) }, { "bodies", Ug11HoleSupport.ToBodyMeasurementRecords(affected, null) },
            { "target_body_id", plan.TargetBodyId }, { "hole_kind", input.Kind }, { "depth_mode", input.DepthMode },
            { "native_definition", definition }, { "result_geometry", geometry },
            { "physical_thread_geometry", false }, { "revision_id", binding.RevisionId }
        };
        if (committing && verified)
        {
            hole.NativeDefinition = definition;
            hole.HoleCoverage = coverage;
            hole.ResultGeometry = geometry;
            hole.CurveInventoryAfter = curves;
            hole.ExpressionsAfter = now.ExpressionsBefore;
            plan.ExtrudeBodiesAfter = now.BodiesBefore;
            plan.AffectedBodies = affected;
            plan.BodyFingerprintsAfter = now.BodyPrintsBefore;
            plan.BodySignaturesAfter = signatures;
            plan.CanonicalAfter = canonical;
            plan.VolumesAfter = volumes;
            result["hole_definition"] = definitionEvidence;
            result["hole_coverage"] = coverage;
            result["model_preservation"] = preservation;
            result["body_effect"] = effect;
            result["curve_inventory"] = curveEvidence;
        }
        return new M3VerificationResult {
            Verified = verified, RevisionId = binding.RevisionId, Result = result, Checks = checks,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Native hole definition, geometry or model preservation differs."
        };
    }

    private static bool HoleDefinitionsPreserved(Ug11HoleState before, Ug11HoleState now,
        Map evidence)
    {
        bool chamfers = Ug11ChamferSupport.ChamferDefinitionsEqual(before.ChamfersBefore, now.ChamfersBefore, false);
        bool blends = Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(before.BlendsBefore, now.BlendsBefore, false);
        bool booleans = Ug11BooleanSupport.BooleanDefinitionsEqual(before.BooleansBefore, now.BooleansBefore);
        bool mirrors = Ug11FeatureMirrorSupport.MirrorDefinitionsEqual(before.MirrorsBefore, now.MirrorsBefore, false);
        bool patterns = Ug11FeaturePatternSupport.PatternDefinitionsEqual(before.PatternsBefore, now.PatternsBefore, false);
        evidence["chamfers_preserved"] = chamfers;
        evidence["edge_blends_preserved"] = blends;
        evidence["booleans_preserved"] = booleans;
        evidence["mirrors_preserved"] = mirrors;
        evidence["patterns_preserved"] = patterns;
        return chamfers && blends && booleans && mirrors && patterns;
    }

    private static bool HoleSelectorsPreserved(Ug11HoleState before, Ug11HoleState now)
    {
        return now.SelectorsValidBefore && M2Json.CanonicalText(before.AssociationsBefore) == M2Json.CanonicalText(now.AssociationsBefore);
    }

    private static void CaptureHoleInventory(State state, Ug11HoleState inventory)
    {
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        inventory.BooleansBefore = Ug11BooleanSupport.CaptureExistingBooleanDefinitions(part, null, HoleUnknown);
        inventory.ChamfersBefore = Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(part, null, HoleUnknown);
        inventory.BlendsBefore = Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(part, null, HoleUnknown);
        inventory.MirrorsBefore = Ug11FeatureMirrorFactory.CaptureTagIndependentMirrorDefinitions(state.Session, uf, part);
        inventory.PatternsBefore = Ug11FeaturePatternFactory.CaptureTagIndependentPatternDefinitions(state.Session, uf, part);
        inventory.BodiesBefore = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(part);
        inventory.BodyPrintsBefore = new Dictionary<string, string>(StringComparer.Ordinal);
        inventory.BodyDetailsBefore = new Dictionary<string, Map>(StringComparer.Ordinal);
        foreach (Ug11BodyMeasure body in inventory.BodiesBefore)
        {
            Map detail = Ug11ExtrudeSupport.CaptureAuditedBodyGeometry(part, body.Body);
            inventory.BodyDetailsBefore.Add(body.TagText, detail);
            inventory.BodyPrintsBefore.Add(body.TagText, F12BodyGeometrySnapshot.Canonical(detail));
        }
        inventory.ExpressionsBefore = Ug11FeatureMirrorSupport.CaptureMirrorExpressions(part);
        inventory.PointsBefore = Ug11HoleSupport.CapturePoints(part);
        inventory.DirectionTagsBefore = Ug11HoleSupport.CaptureDirectionTags(part);
        Map association, frame;
        inventory.SelectorsValidBefore = ValidateAllM4SelectorSketches(part, null,
            out inventory.AssociationsBefore, out association, out frame);
    }

    private static bool HoleUnknownError(Exception ex)
    {
        return ex is V2HoleCoverage.CleanupException ||
            ex is Ug11HoleBuilderCleanupException ||
            IsAnalysisStateUnknownException(ex);
    }

    private static T HoleRead<T>(State state, Func<T> read)
    {
        bool before;
        try { before = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot read hole dirty state", ex); }
        bool unknownAlreadyThrown = false;
        try { return read(); }
        catch (Exception ex)
        {
            unknownAlreadyThrown = HoleUnknownError(ex);
            if (unknownAlreadyThrown && !(ex is M2ModelException))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Hole read cleanup failed", ex);
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool after;
                try { after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag); }
                catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot confirm hole dirty state", ex); }
                if (before != after)
                    throw new M2ModelException(HoleUnknown, "Hole read changed the work part dirty state.");
            }
        }
    }

    private M3VerificationResult VerifyHolePlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        try
        {
            if (plan == null || plan.Kind != HoleKind || plan.Hole == null || !plan.Applied ||
                plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
                throw new M2ModelException("INVALID_PLAN", "Fresh verification requires an applied hole.");
            State state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Hole.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Hole binding changed.");
            return HoleRead(state, delegate
            {
                if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "End the active sketch.");
                return ReadHoleResult(binding, state, plan, false);
            });
        }
        catch (Exception ex)
        {
            if (HoleUnknownError(ex))
            {
                if (plan != null) plan.AnalysisStateUnknown = true;
                if (ex is M2ModelException) throw;
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Hole verification cleanup failed", ex);
            }
            M2ModelException model = ex as M2ModelException;
            Map checks = new Map(StringComparer.Ordinal);
            foreach (string key in new string[] {
                "hole_definition", "hole_coverage", "model_preservation",
                "body_effect", "geometry", "bodies", "history", "support_associations"
            })
                checks.Add(key, HoleCheck(false, new Map { { "error", ex.GetType().Name } }));
            return new M3VerificationResult
            {
                RevisionId = binding == null ? null : binding.RevisionId,
                Checks = checks,
                ErrorCode = model == null ? "PART_VERIFICATION_FAILED" : model.Code,
                ErrorMessage = ex.Message
            };
        }
    }

    private M3ExecutionResult ExecuteHolePlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        State state;
        UFSession uf = UFSession.GetUFSession();
        try
        {
            if (plan == null || plan.Kind != HoleKind || plan.Hole == null)
                throw new M2ModelException("INVALID_PLAN", "Hole plan is unavailable.");
            state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Hole.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Hole binding changed.");
            HoleRead(state, delegate
            {
                if (plan.Applied || plan.AnalysisStateUnknown || binding.RevisionId != plan.RevisionId)
                    throw new M2ModelException("STALE_PLAN", "Hole plan is no longer current.");
                Map current;
                Ug11PrepareState(binding, plan.RevisionId, out current);
                Map evidence = new Map(StringComparer.Ordinal);
                Ug11HoleState hole = plan.Hole;
                Body target = ReadSupport.FindBody(state.Part, plan.TargetBodyId);
                if (!target.IsSolidBody || target.Tag.ToString() != plan.TargetBodyTag)
                    throw new M2ModelException("STALE_GEOMETRY", "Hole target changed.");
                Ug11HoleSupport.VerifyEntryEvidence(uf, target, hole.Request);
                if (hole.Request.Kind == "threaded" && !Ug11HoleSupport.StandardsEqual(hole.ThreadStandard,
                    Ug11HoleSupport.ReadThreadStandard(state.Session, hole.Request)))
                    throw new M2ModelException("STALE_PLAN", "Thread standard row or directory changed.");
                bool geometry;
                if (!HoleBaselineMatches(state, plan, hole, current, evidence, out geometry))
                    throw new M2ModelException(geometry ? "STALE_PLAN" : "STALE_GEOMETRY",
                        "Hole inputs or model inventory changed.", evidence);
                if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore ||
                    !ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf)))
                    throw new M2ModelException("STALE_PLAN", "Work part changed after preparation.");
                return true;
            });
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            bool unknown = HoleUnknownError(ex);
            if (unknown && plan != null) plan.AnalysisStateUnknown = true;
            string code = model == null ? "MODEL_READ_FAILED" : model.Code;
            if (code == "BODY_NOT_FOUND" || code == "AMBIGUOUS_BODY") code = "STALE_GEOMETRY";
            return new M3ExecutionResult
            {
                State = unknown ? "UNKNOWN" : "UNCHANGED",
                RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = unknown ? HoleUnknown : code == "STALE_REVISION" ? "STALE_PLAN" : code,
                ErrorMessage = ex.Message,
                Result = model == null ? null : model.Diagnostics
            };
        }

        Ug11HoleState retained = plan.Hole;
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(state.Session, plan.RevisionId,
            delegate
            {
                return state.Session.ActiveSketch == null && binding.RevisionId == plan.RevisionId &&
                    uf.Part.IsModified(state.Part.Tag) == plan.DirtyBefore &&
                    ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf));
            },
            delegate
            {
                Session.UndoMarkId mark = state.Session.SetUndoMark(
                    Session.MarkVisibility.Invisible, "UG11 F14 native hole step update");
                Exception original = null;
                try
                {
                    HolePackage created = Ug11HoleFactory.Create(state.Session, uf, state.Part,
                        plan.TargetBody, retained.Request, retained.ThreadStandard);
                    NxFeatureNameHelper.Apply(created, retained.Request.FeatureName);
                    plan.FeatureId = retained.CreatedFeatureId = ReadSupport.RequiredJournalId(created, "hole feature");
                    plan.CreatedFeature = created;
                    retained.CreatedFeatureTag = created.Tag;
                    int errors = state.Session.UpdateManager.DoUpdate(mark);
                    if (errors != 0)
                    {
                        retained.Failure = new Map(StringComparer.Ordinal) { { "update_error_count", errors } };
                        throw new M2ModelException("M3_UPDATE_FAILED", "Hole update failed.");
                    }
                    M3VerificationResult committed = ReadHoleResult(binding, state, plan, true);
                    retained.Failure = committed.Checks;
                    if (!committed.Verified)
                        throw new M2ModelException("F14_PRESERVATION_FAILED", committed.ErrorMessage);
                    if (plan.ForcePostCommitVerificationFailureForTesting)
                        throw new M2ModelException("F14_FORCED_POST_COMMIT_FAILURE", "Test failure after hole verification.");
                    plan.AppliedRevision = committed.RevisionId;
                    return committed.Result;
                }
                catch (Exception ex)
                {
                    original = ex;
                    plan.AnalysisStateUnknown = HoleUnknownError(ex);
                    throw;
                }
                finally
                {
                    try { state.Session.DeleteUndoMark(mark, null); }
                    catch (Exception ex)
                    {
                        plan.AnalysisStateUnknown = true;
                        if (retained.Failure == null) retained.Failure = new Map(StringComparer.Ordinal);
                        retained.Failure["cleanup_stage"] = "DeleteUndoMark(stepMark)";
                        retained.Failure["cleanup_exception_type"] = ex.GetType().Name;
                        if (original != null) retained.Failure["original_exception_type"] = original.GetType().Name;
                        if (original is M2ModelException) retained.Failure["original_error_code"] = ((M2ModelException)original).Code;
                        throw Ug11ExtrudeSupport.AnalysisStateUnknown("Hole step undo mark cleanup failed", ex);
                    }
                }
            },
            delegate
            {
                try
                {
                    if (state.Session.ActiveSketch != null) return false;
                    M3VerificationResult fresh = HoleRead(state, delegate
                    {
                        return ReadHoleResult(binding, state, plan, false);
                    });
                    if (!fresh.Verified) retained.Failure = new Map(StringComparer.Ordinal) { { "immediate_verification_checks", fresh.Checks } };
                    return fresh.Verified;
                }
                catch (Exception ex)
                {
                    plan.AnalysisStateUnknown = HoleUnknownError(ex);
                    throw;
                }
            },
            delegate { return VerifyHoleRollbackRestored(binding, state, plan); },
            delegate { return retained.RollbackRevision ?? plan.AppliedRevision; });

        if (outcome.State == "APPLIED")
        {
            retained.Failure = null;
            plan.Applied = true;
            plan.ExecutionResult = outcome;
            return outcome;
        }
        if (outcome.State == "UNCHANGED") return outcome;

        Map failure = outcome.Result ?? new Map(StringComparer.Ordinal);
        outcome.Result = failure;
        if (plan.RollbackFailureEvidence == null && failure.ContainsKey("recovery_error"))
        {
            plan.RollbackFailureEvidence = new Map(StringComparer.Ordinal)
            {
                { "executed", false }, { "verified", false },
                { "failed_check", "undo_to_mark" }, { "recovery_error", failure["recovery_error"] }
            };
        }
        Map diagnostics = retained.Failure ?? new Map(StringComparer.Ordinal);
        if (plan.RollbackFailureEvidence != null)
        {
            diagnostics["rollback_verification"] = plan.RollbackFailureEvidence;
            failure["rollback_verification"] = plan.RollbackFailureEvidence;
            failure["rollback_diagnostics"] = plan.RollbackFailureEvidence;
        }
        failure["operation_diagnostics"] = diagnostics;
        foreach (string key in new string[] { "model_error_code", "nx_error_code", "exception_type" })
            if (failure.ContainsKey(key)) { failure["operation_exception_code"] = failure[key]; break; }

        if (plan.AnalysisStateUnknown || outcome.ErrorCode == "UNDO_CLEANUP_UNKNOWN")
        {
            outcome.State = "UNKNOWN";
            outcome.ErrorCode = HoleUnknown;
        }
        else if (outcome.State == "ROLLED_BACK")
        {
            try
            {
                failure["rollback_revision_advance"] = AdvanceVerifiedUg11HoleRollbackRevision(binding, state, plan);
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                failure["rollback_revision_advance_error"] = ex.GetType().Name;
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "Hole rollback revision could not be advanced.";
            }
        }
        else if (outcome.ErrorCode == "OPERATION_OUTCOME_UNKNOWN")
        {
            outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
        }
        if (outcome.State == "UNKNOWN") plan.AnalysisStateUnknown = true;
        return outcome;
    }

    private static bool VerifyHoleRollbackRestored(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        plan.AppliedRevision = null;
        Map evidence = plan.RollbackFailureEvidence = new Map(StringComparer.Ordinal) { { "executed", true }, { "verified", false } };
        try
        {
            if (plan.AnalysisStateUnknown)
            {
                evidence["failed_check"] = "analysis_state_unknown";
                return false;
            }
            UFSession uf = UFSession.GetUFSession();
            Part part = state.Part;
            bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool tags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
            evidence["dirty_restored"] = dirty;
            evidence["tags_restored"] = tags;
            if (!dirty || !tags || state.Session.ActiveSketch != null)
            {
                evidence["failed_check"] = !dirty ? "dirty_restored" : !tags ? "tags_restored" : "active_sketch_inactive";
                return false;
            }
            Map current = Capture(binding, state);
            bool geometry;
            bool baseline = HoleBaselineMatches(state, plan, plan.Hole, current, evidence, out geometry);
            bool clean = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool sameTags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
            bool synced = state.Canonical == binding.CanonicalSnapshot &&
                state.Revision.ToString(CultureInfo.InvariantCulture) == binding.RevisionId;
            evidence["dirty_restored_post_read"] = clean;
            evidence["tags_restored_post_read"] = sameTags;
            evidence["binding_synchronized"] = synced;
            if (!baseline || !clean || !sameTags || !synced)
            {
                evidence["failed_check"] = !baseline ? "hole_inventory" : !clean ? "dirty_restored_post_read" :
                    !sameTags ? "tags_restored_post_read" : "binding_synchronized";
                return false;
            }
            plan.Hole.RollbackRevision = binding.RevisionId;
            evidence["verified"] = true;
            return true;
        }
        catch (Exception ex)
        {
            plan.AnalysisStateUnknown = HoleUnknownError(ex);
            evidence["failed_check"] = "exception";
            evidence["exception_type"] = ex.GetType().Name;
            M2ModelException model = ex as M2ModelException;
            if (model != null)
            {
                evidence["model_error_code"] = model.Code;
                evidence["model_diagnostics"] = model.Diagnostics;
            }
            return false;
        }
    }

    private static Map AdvanceVerifiedUg11HoleRollbackRevision(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        int prepared = Int32.Parse(plan.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture);
        int before = state.Revision;
        if (before <= prepared) state.Revision = checked(prepared + 1);
        binding.RevisionId = state.Revision.ToString(CultureInfo.InvariantCulture);
        return new Map(StringComparer.Ordinal)
        {
            { "prepared_revision_id", plan.RevisionId },
            { "revision_counter_before_advance", before },
            { "binding_revision_before_advance", plan.Hole.RollbackRevision },
            { "revision_id_after_rollback", binding.RevisionId },
            { "revision_advanced_past_prepared", state.Revision > prepared },
            { "snapshot_state_synchronized", true }
        };
    }
}
#endif
