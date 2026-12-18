using System;
using System.Globalization;
using System.IO;
using NXOpen;
using NXOpen.UF;

public static class P1Fixture
{
    public static void Main(string[] args)
    {
        string output = Path.GetFullPath(Environment.GetEnvironmentVariable("UG11_P1_PRT"));
        string evidence = Environment.GetEnvironmentVariable("UG11_P1_FIXTURE_EVIDENCE");
        if (File.Exists(output) || File.Exists(evidence))
            throw new InvalidOperationException("Expected new model and evidence paths");
        Session session = Session.GetSession();
        if (!session.IsBatch || session.Parts.Work != null)
            throw new InvalidOperationException("Expected an empty UG11 batch session");

        Part part = session.Parts.NewDisplay(output, Part.Units.Millimeters);
        UFSession uf = UFSession.GetUFSession();
        Point3d[] corners = { new Point3d(11, -7, 4), new Point3d(35, -7, 4),
            new Point3d(35, -7, 14), new Point3d(11, -7, 24) };
        Tag[] outline = new Tag[corners.Length];
        for (int i = 0; i < corners.Length; i++)
            outline[i] = part.Curves.CreateLine(corners[i], corners[(i + 1) % corners.Length]).Tag;
        Tag[] features;
        uf.Modl.CreateExtruded(outline, "0", new string[] { "0", "14" }, new double[3],
            new double[] { 0, 1, 0 }, FeatureSigns.Nullsign, out features);
        Body[] created = part.Bodies.ToArray();
        if (created.Length != 1 || features.Length != 1)
            throw new InvalidOperationException("Expected one native extruded body");
        uf.Modl.DeleteBodyParms(new Tag[] { created[0].Tag });
        foreach (Tag curve in outline) uf.Obj.DeleteObject(curve);
        Body[] bodies = part.Bodies.ToArray();
        if (part.PartUnits != BasePart.Units.Millimeters || !String.Equals(part.FullPath, output, StringComparison.OrdinalIgnoreCase)
            || bodies.Length != 1 || !bodies[0].IsSolidBody || bodies[0].GetFaces().Length != 6)
            throw new InvalidOperationException("Expected one six-faced solid in the new millimeter part");
        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0) throw new InvalidOperationException("Could not save the new test part");
        using (StreamWriter log = new StreamWriter(evidence))
        {
            log.WriteLine("part=" + part.FullPath);
            log.WriteLine("build=" + session.GetEnvironmentVariableValue("NX_FULL_VERSION"));
            foreach (NXOpen.Features.Feature feature in part.Features.GetFeatures())
                log.WriteLine("feature_type=" + feature.FeatureType);
            foreach (Face face in bodies[0].GetFaces())
            {
                double[] limits = new double[4], point = new double[3], normal = new double[3];
                uf.Modl.AskFaceUvMinmax(face.Tag, limits);
                double[] uv = { (limits[0] + limits[1]) / 2, (limits[2] + limits[3]) / 2 };
                uf.Modl.AskFaceProps(face.Tag, uv, point, new double[3], new double[3], new double[3], new double[3], normal, new double[2]);
                log.WriteLine("body=" + bodies[0].JournalIdentifier + "\tface=" + face.JournalIdentifier
                    + "\tnormal=" + Vector(normal) + "\tpoint=" + Vector(point));
            }
            log.WriteLine("modified=" + uf.Part.IsModified(part.Tag));
        }
    }

    private static string Vector(double[] values)
    { return String.Join(",", Array.ConvertAll(values, value => value.ToString("R", CultureInfo.InvariantCulture))); }

    public static int GetUnloadOption(string arg) { return (int)Session.LibraryUnloadOption.Immediately; }
}
