using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.ExceptionServices;
using NXOpen;
using NxSketchMcp.M2;

/// <summary>Native result from one NX SketchOffsetBuilder operation.</summary>
public sealed class V2SketchOffsetNativeResult
{
    public Curve[] OutputCurves;
    public bool ReverseDirectionUsed;
    public bool CommitReturnedNull;
    public string NativeCapType;
    public int SideEvaluations;
    public string OutputCurvesSource;
    public int CopyCount;
    public bool IsSymmetric;
}

/// <summary>Creates native sketch offset curves using NX's SketchOffsetBuilder.</summary>
public static class V2SketchOffsetFactory
{
    /// <summary>
    /// Evaluates a positive offset, asks the caller whether its side matches the request,
    /// and reverses the native chain direction once when needed. The callback sees the
    /// evaluated, pre-commit curves. The returned curves are read back after commit.
    /// </summary>
    public static V2SketchOffsetNativeResult Execute(Part part, Curve[] orderedCurves,
        Point3d chainStart, double distanceMm, string joinMode,
        Func<Curve[], bool> matchesRequestedSide)
    {
        if (matchesRequestedSide == null) throw new ArgumentNullException("matchesRequestedSide");
        Func<Curve[], int> classifier = delegate(Curve[] curves)
        {
            return matchesRequestedSide(curves) ? 1 : -1;
        };
        return Execute(part, orderedCurves, chainStart, distanceMm, joinMode,
            classifier, 1, false, null, null);
    }

    /// <summary>
    /// Evaluates a native sketch offset with optional multi-copy, symmetry, best-effort
    /// side classification (+1 matches, -1 opposite, 0 inconclusive), and post-commit
    /// output curve resolution fallbacks.
    /// </summary>
    public static V2SketchOffsetNativeResult Execute(Part part, Curve[] orderedCurves,
        Point3d chainStart, double distanceMm, string joinMode,
        Func<Curve[], int> classifyRequestedSide, int copyCount, bool symmetric,
        Sketch targetSketch, HashSet<string> baselineCurveTags)
    {
        if (part == null) throw new ArgumentNullException("part");
        if (orderedCurves == null) throw new ArgumentNullException("orderedCurves");
        if (orderedCurves.Length == 0)
            throw new ArgumentException("At least one ordered curve is required.", "orderedCurves");
        for (int i = 0; i < orderedCurves.Length; i++)
            if (orderedCurves[i] == null)
                throw new ArgumentException("orderedCurves cannot contain null entries.", "orderedCurves");
        Curve[] chainCurves = (Curve[])orderedCurves.Clone();
        RequireFinite(chainStart.X, "chainStart.X");
        RequireFinite(chainStart.Y, "chainStart.Y");
        RequireFinite(chainStart.Z, "chainStart.Z");
        RequirePositiveFinite(distanceMm, "distanceMm");
        if (joinMode != "extension" && joinMode != "arc")
            throw new ArgumentOutOfRangeException("joinMode", "joinMode must be extension or arc.");
        int effectiveCopyCount = copyCount <= 0 ? 1 : copyCount;
        if (effectiveCopyCount > 64)
            throw new ArgumentOutOfRangeException("copyCount", "copyCount must be between 1 and 64.");

        SketchOffsetBuilder builder = null;
        V2SketchOffsetNativeResult result = null;
        Exception operationException = null;
        try
        {
            builder = part.Sketches.CreateSketchOffsetBuilder(null);
            builder.CapType = joinMode == "arc"
                ? SketchOffset.CapType.Arc
                : SketchOffset.CapType.Extension;
            builder.ConvertToReference = false;
            builder.CreateConstraint = false;
            builder.CreateDimension = false;
            builder.IsSymmetric = symmetric;
            builder.NumberOfCopies = effectiveCopyCount;
            builder.Distance.RightHandSide = NumberText(distanceMm);

            Section section = builder.CreateSection();
            section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
            section.AllowSelfIntersection(true);
            SelectionIntentRule rule = part.ScRuleFactory.CreateRuleCurveDumb(chainCurves);
            section.AddToSection(new SelectionIntentRule[] { rule }, chainCurves[0],
                null, null, chainStart, Section.Mode.Create, false);

            builder.UpdateLoopsAndCopies();
            if (symmetric)
                builder.UpdateSymmetry();
            builder.EvaluateOffset();

            int sideEvaluations = 0;
            bool reverseDirectionUsed = false;
            if (!symmetric && classifyRequestedSide != null)
            {
                Curve[] evaluatedCurves = TryReadOutputCurves(builder);
                if (evaluatedCurves != null && evaluatedCurves.Length > 0)
                {
                    sideEvaluations = 1;
                    int sideClass = classifyRequestedSide((Curve[])evaluatedCurves.Clone());
                    if (sideClass < 0)
                    {
                        builder.ReverseOffsetDirectionOfChain(chainCurves[0]);
                        reverseDirectionUsed = true;
                        builder.EvaluateOffset();
                        evaluatedCurves = TryReadOutputCurves(builder);
                        sideEvaluations++;
                        if (evaluatedCurves != null && evaluatedCurves.Length > 0)
                        {
                            sideClass = classifyRequestedSide((Curve[])evaluatedCurves.Clone());
                            if (sideClass < 0)
                                throw new M2ModelException("OFFSET_SIDE_UNSUPPORTED",
                                    "NX could not produce offset curves on the requested side after one chain-direction reversal");
                        }
                    }
                }
            }

            string nativeCapType = builder.CapType.ToString();
            NXObject committed = builder.Commit();
            string outputSource;
            Curve[] outputCurves = ReadCommittedOutputCurves(builder, targetSketch, baselineCurveTags, out outputSource);
            result = new V2SketchOffsetNativeResult
            {
                OutputCurves = outputCurves,
                ReverseDirectionUsed = reverseDirectionUsed,
                CommitReturnedNull = committed == null,
                NativeCapType = nativeCapType,
                SideEvaluations = sideEvaluations,
                OutputCurvesSource = outputSource,
                CopyCount = effectiveCopyCount,
                IsSymmetric = symmetric
            };
        }
        catch (Exception ex)
        {
            operationException = ex;
        }

        Exception destroyException = null;
        if (builder != null)
        {
            try { builder.Destroy(); }
            catch (Exception ex) { destroyException = ex; }
        }

        // Preserve the operation exception, including a side callback exception, while
        // still attempting builder cleanup exactly once.
        if (operationException != null)
            ExceptionDispatchInfo.Capture(operationException).Throw();
        if (destroyException != null)
            throw new InvalidOperationException(
                "NX sketch offset completed but its builder could not be destroyed.", destroyException);
        return result;
    }

    private static Curve[] TryReadOutputCurves(SketchOffsetBuilder builder)
    {
        NXObject[] nativeObjects = builder.GetOutputCurvesOfOffset();
        if (nativeObjects == null || nativeObjects.Length == 0) return new Curve[0];
        List<Curve> curves = new List<Curve>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < nativeObjects.Length; i++)
        {
            Curve curve = nativeObjects[i] as Curve;
            if (curve == null) continue;
            string tag = curve.Tag.ToString();
            if (!String.IsNullOrEmpty(tag) && seen.Add(tag)) curves.Add(curve);
        }
        return curves.ToArray();
    }

    private static Curve[] ReadCommittedOutputCurves(SketchOffsetBuilder builder, Sketch targetSketch,
        HashSet<string> baselineCurveTags, out string source)
    {
        Curve[] direct = TryReadOutputCurves(builder);
        if (direct != null && direct.Length > 0)
        {
            source = "GetOutputCurvesOfOffset";
            return direct;
        }

        List<Curve> resolved = new List<Curve>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        NXObject[] committedAll = builder.GetCommittedObjects();
        if (committedAll != null)
        {
            for (int i = 0; i < committedAll.Length; i++)
            {
                Curve c = committedAll[i] as Curve;
                if (c == null) continue;
                string tag = c.Tag.ToString();
                if (String.IsNullOrEmpty(tag)) continue;
                if (baselineCurveTags != null && baselineCurveTags.Contains(tag)) continue;
                if (seen.Add(tag)) resolved.Add(c);
            }
        }
        if (resolved.Count > 0)
        {
            source = "GetCommittedObjects";
            return resolved.ToArray();
        }

        if (targetSketch != null)
        {
            NXObject[] sketchGeom = targetSketch.GetAllGeometry();
            if (sketchGeom != null)
            {
                for (int i = 0; i < sketchGeom.Length; i++)
                {
                    Curve c = sketchGeom[i] as Curve;
                    if (c == null) continue;
                    string tag = c.Tag.ToString();
                    if (String.IsNullOrEmpty(tag)) continue;
                    if (baselineCurveTags != null && baselineCurveTags.Contains(tag)) continue;
                    if (seen.Add(tag)) resolved.Add(c);
                }
            }
        }
        if (resolved.Count > 0)
        {
            source = "Sketch.GetAllGeometry";
            return resolved.ToArray();
        }

        throw new M2ModelException("OFFSET_OUTPUT_INVALID",
            "NX returned no offset curves after commit (committed_objects=" +
            (committedAll == null ? 0 : committedAll.Length) + ")");
    }

    private static string NumberText(double value)
    {
        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static void RequirePositiveFinite(double value, string name)
    {
        RequireFinite(value, name);
        if (value <= 0.0)
            throw new ArgumentOutOfRangeException(name, "Value must be greater than zero.");
    }

    private static void RequireFinite(double value, string name)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value))
            throw new ArgumentOutOfRangeException(name, "Value must be finite.");
    }
}
