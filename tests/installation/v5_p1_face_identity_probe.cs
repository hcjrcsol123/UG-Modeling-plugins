// Offline topology double. Compile this with PlanarFaceSelector.cs and
// Ug11PlanarFace.cs without loading an NX installation.
using System;
using System.Collections.Generic;

namespace NXOpen
{
    public interface IParameterizedSurface { }
    public sealed class Face : IParameterizedSurface
    {
        public enum FaceType { Planar }
        public FaceType SolidFaceType { get { return FaceType.Planar; } }
        public int Tag;
        public string JournalIdentifier;
    }
    public sealed class Body
    {
        public int Tag;
        public string JournalIdentifier;
        public bool IsSolidBody = true;
        public Face[] Faces;
        public Face[] GetFaces() { return Faces; }
    }
    public sealed class UnitCollection
    { public object FindObject(string name) { return null; } }
    public sealed class MeasureFaces : IDisposable
    {
        public double Area = 1;
        public void Dispose() { }
    }
    public sealed class MeasureManager
    {
        public MeasureFaces NewFaceProperties(object area, object length, double tolerance, IParameterizedSurface[] faces)
        { return new MeasureFaces(); }
    }
    public sealed class Part
    {
        public List<Body> Bodies = new List<Body>();
        public UnitCollection UnitCollection = new UnitCollection();
        public MeasureManager MeasureManager = new MeasureManager();
    }
}

namespace NXOpen.UF
{
    public static class UFConstants { public const int UF_MODL_PLANAR_FACE = 22; }
    public sealed class UFSession
    {
        public readonly UFSession Modl;
        private UFSession() { Modl = this; }
        public static UFSession GetUFSession() { return new UFSession(); }
        public void AskFaceData(int tag, out int type, double[] point, double[] normal,
            double[] bounds, out double radius, out double data, out int sense)
        { type = UFConstants.UF_MODL_PLANAR_FACE; normal[2] = 1; radius = data = 0; sense = 1; }
    }
}

namespace NxSketchMcp.M2
{
    public sealed class M2ModelException : Exception
    { public M2ModelException(string code, string message) : base(code + ": " + message) { } }
}

internal sealed class Ug11PlanarBoundary
{
    internal Ug11PlanarBoundary(NXOpen.Face face, double[] origin, double[] x, double[] y, double tolerance) { }
    internal readonly double[] Centroid = { 0, 0, 0 };
    internal readonly int LoopCount = 1;
    internal readonly List<string> Types = new List<string> { "line" };
    internal readonly string Reason = null;
}

public sealed partial class M2OpenModelAdapter
{
    public static void Main()
    {
        NXOpen.Part work = new NXOpen.Part();
        string repeated = "face-with-repeated-native-identity";
        work.Bodies.Add(new NXOpen.Body { Tag = 9, JournalIdentifier = "test solid", Faces = new NXOpen.Face[] {
            new NXOpen.Face { Tag = 202, JournalIdentifier = repeated },
            new NXOpen.Face { Tag = 101, JournalIdentifier = repeated }
        }});
        Dictionary<string, object> result = QueryUg11PlanarFaces(work, "1", "all_planar", "test solid");
        List<object> candidates = (List<object>)result["candidates"];
        if (candidates.Count != 2) throw new InvalidOperationException("Repeated face identifier was lost");
        for (int i = 0; i < candidates.Count; i++)
        {
            Dictionary<string, object> candidate = (Dictionary<string, object>)candidates[i];
            string tag = i == 0 ? "101" : "202";
            string id = i == 0 ? "candidate-001" : "candidate-002";
            if (!Object.Equals(candidate["face_journal_id"], repeated) || !Object.Equals(candidate["face_tag"], tag)
                || !Object.Equals(candidate["candidate_id"], id) || !Object.Equals(candidate["body_tag"], "9"))
                throw new InvalidOperationException("Repeated face identifier did not preserve its session identity");
        }
        Dictionary<string, object> match = QueryUg11PlanarFaces(work, "1", "top", "test solid");
        if (!Object.Equals(match["selection_status"], "ambiguous") || !Object.Equals(match["clarification_required"], true))
            throw new InvalidOperationException("Directional selector silently selected a face");
        Console.WriteLine("PASS: repeated JournalIdentifier preserved in two candidates with distinct session Tags and stable order.");
    }
}
