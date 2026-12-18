using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NXOpen.UF;

public static class T09Fixture
{
    private static string Quote(string text)
    {
        return "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static string Numbers(double[] values)
    {
        return "[" + String.Join(",", Array.ConvertAll(values,
            delegate(double v) { return v.ToString("R", CultureInfo.InvariantCulture); })) + "]";
    }

    public static void Main(string[] args)
    {
        Session session = Session.GetSession();
        UFSession uf = UFSession.GetUFSession();
        string path = Environment.GetEnvironmentVariable("NX_T09_FIXTURE_PRT");
        string meta = Environment.GetEnvironmentVariable("NX_T09_FIXTURE_META");
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;
        if (!session.IsBatch || session.Parts.Work != null || build != "11.0.0.33" || File.Exists(path))
            throw new InvalidOperationException("Expected fresh UG11 batch fixture, build " + build);

        Part part = session.Parts.NewDisplay(path, Part.Units.Millimeters);
        BlockFeatureBuilder block = part.Features.CreateBlockFeatureBuilder(null);
        try
        {
            block.SetOriginAndLengths(new Point3d(0, 0, 0), "60", "40", "20");
            block.SetOrientation(new Vector3d(1, 0, 0), new Vector3d(0, 1, 0));
            block.SetBooleanOperationAndTarget(Feature.BooleanType.Create, null);
            block.CommitFeature();
        }
        finally { block.Destroy(); }

        Vector3d z = new Vector3d(0, 0, 1);
        CylinderBuilder hole = part.Features.CreateCylinderBuilder(null);
        try
        {
            hole.Type = CylinderBuilder.Types.AxisDiameterAndHeight;
            hole.Axis = part.Axes.CreateAxis(new Point3d(20, 20, 0), z, SmartObject.UpdateOption.WithinModeling);
            hole.Diameter.RightHandSide = "16";
            hole.Height.RightHandSide = "20";
            hole.BooleanOption.Type = BooleanOperation.BooleanType.Subtract;
            hole.BooleanOption.SetTargetBodies(part.Bodies.ToArray());
            hole.CommitFeature();
        }
        finally { hole.Destroy(); }

        ConeBuilder boss = part.Features.CreateConeBuilder(null);
        try
        {
            boss.Type = ConeBuilder.Types.DiametersAndHeight;
            boss.Axis = part.Axes.CreateAxis(new Point3d(45, 20, 20), z, SmartObject.UpdateOption.WithinModeling);
            boss.BaseDiameter.RightHandSide = "14";
            boss.TopDiameter.RightHandSide = "8";
            boss.Height.RightHandSide = "10";
            boss.BooleanOption.Type = BooleanOperation.BooleanType.Unite;
            boss.BooleanOption.SetTargetBodies(part.Bodies.ToArray());
            boss.CommitFeature();
        }
        finally { boss.Destroy(); }

        Body[] bodies = part.Bodies.ToArray();
        if (bodies.Length != 1 || !bodies[0].IsSolidBody)
            throw new InvalidOperationException("Expected one solid after subtract and unite");
        Body body = bodies[0];
        RemoveParametersBuilder builder = part.Features.CreateRemoveParametersBuilder();
        try
        {
            builder.Objects.Add(body);
            builder.Commit();
        }
        finally { builder.Destroy(); }

        int featureCount = part.Features.GetFeatures().Length;
        string journalIdentifier = body.JournalIdentifier;
        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0) throw new InvalidOperationException("Fixture save failed");

        List<string> faces = new List<string>();
        int planes = 0, cylinders = 0, cones = 0;
        foreach (Face face in body.GetFaces())
        {
            int type, sense;
            double radius, data;
            double[] origin = new double[3], direction = new double[3], box = new double[6];
            uf.Modl.AskFaceData(face.Tag, out type, origin, direction, box, out radius, out data, out sense);
            if (type == 22) planes++;
            if (type == 16) cylinders++;
            if (type == 17) cones++;
            faces.Add("{\"surface_type\":" + Quote(face.SolidFaceType.ToString()) +
                ",\"uf_type\":" + type + ",\"edge_count\":" + face.GetEdges().Length +
                ",\"bounding_box\":" + Numbers(box) + ",\"origin\":" + Numbers(origin) +
                ",\"direction\":" + Numbers(direction) +
                ",\"radius\":" + radius.ToString("R", CultureInfo.InvariantCulture) +
                ",\"radius_data\":" + data.ToString("R", CultureInfo.InvariantCulture) + "}");
        }
        if (planes != 7 || cylinders != 1 || cones != 1 || faces.Count != 9 || uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean block with through hole and frustum");
        string json = "{\"build\":" + Quote(build) + ",\"part_path\":" + Quote(part.FullPath) +
            ",\"modified_after_save\":false,\"units\":" + Quote(part.PartUnits.ToString()) +
            ",\"feature_count\":" + featureCount + ",\"body_count\":" + bodies.Length +
            ",\"journal_identifier\":" + Quote(journalIdentifier) +
            ",\"face_count\":" + faces.Count + ",\"edge_count\":" + body.GetEdges().Length +
            ",\"face_breakdown\":{\"Planar\":" + planes + ",\"Cylindrical\":" + cylinders +
            ",\"Conical\":" + cones + "},\"faces\":[" + String.Join(",", faces.ToArray()) + "]}";
        File.WriteAllText(meta, json, new UTF8Encoding(false));
    }

    public static int GetUnloadOption(string arg) { return (int)Session.LibraryUnloadOption.Immediately; }
}
