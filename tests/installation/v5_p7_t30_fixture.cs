using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NXOpen.UF;

public static class T30Fixture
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

    private static void SubtractCylinder(Part part, double x, double y, double z0, double diameter, double height)
    {
        CylinderBuilder hole = part.Features.CreateCylinderBuilder(null);
        try
        {
            hole.Type = CylinderBuilder.Types.AxisDiameterAndHeight;
            hole.Axis = part.Axes.CreateAxis(new Point3d(x, y, z0), new Vector3d(0, 0, 1), SmartObject.UpdateOption.WithinModeling);
            hole.Diameter.RightHandSide = diameter.ToString("R", CultureInfo.InvariantCulture);
            hole.Height.RightHandSide = height.ToString("R", CultureInfo.InvariantCulture);
            hole.BooleanOption.Type = BooleanOperation.BooleanType.Subtract;
            hole.BooleanOption.SetTargetBodies(part.Bodies.ToArray());
            hole.CommitFeature();
        }
        finally { hole.Destroy(); }
    }

    public static void Main(string[] args)
    {
        Session session = Session.GetSession();
        UFSession uf = UFSession.GetUFSession();
        string path = Environment.GetEnvironmentVariable("NX_T30_FIXTURE_PRT");
        string meta = Environment.GetEnvironmentVariable("NX_T30_FIXTURE_META");
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;
        if (!session.IsBatch || session.Parts.Work != null || build != "11.0.0.33" || File.Exists(path))
            throw new InvalidOperationException("Expected fresh UG11 batch fixture, build " + build);

        Part part = session.Parts.NewDisplay(path, Part.Units.Millimeters);
        Vector3d z = new Vector3d(0, 0, 1);

        // Base block [-50..50, -50..50, 0..20] mm
        BlockFeatureBuilder block = part.Features.CreateBlockFeatureBuilder(null);
        try
        {
            block.SetOriginAndLengths(new Point3d(-50, -50, 0), "100", "100", "20");
            block.SetOrientation(new Vector3d(1, 0, 0), new Vector3d(0, 1, 0));
            block.SetBooleanOperationAndTarget(Feature.BooleanType.Create, null);
            block.CommitFeature();
        }
        finally { block.Destroy(); }

        // Coaxial cylindrical boss (R=16, Z=20..35)
        CylinderBuilder boss = part.Features.CreateCylinderBuilder(null);
        try
        {
            boss.Type = CylinderBuilder.Types.AxisDiameterAndHeight;
            boss.Axis = part.Axes.CreateAxis(new Point3d(0, 0, 20), z, SmartObject.UpdateOption.WithinModeling);
            boss.Diameter.RightHandSide = "32";
            boss.Height.RightHandSide = "15";
            boss.BooleanOption.Type = BooleanOperation.BooleanType.Unite;
            boss.BooleanOption.SetTargetBodies(part.Bodies.ToArray());
            boss.CommitFeature();
        }
        finally { boss.Destroy(); }

        // Coaxial conical frustum (R1=16 -> R2=12, Z=35..41)
        ConeBuilder frustum = part.Features.CreateConeBuilder(null);
        try
        {
            frustum.Type = ConeBuilder.Types.DiametersAndHeight;
            frustum.Axis = part.Axes.CreateAxis(new Point3d(0, 0, 35), z, SmartObject.UpdateOption.WithinModeling);
            frustum.BaseDiameter.RightHandSide = "32";
            frustum.TopDiameter.RightHandSide = "24";
            frustum.Height.RightHandSide = "6";
            frustum.BooleanOption.Type = BooleanOperation.BooleanType.Unite;
            frustum.BooleanOption.SetTargetBodies(part.Bodies.ToArray());
            frustum.CommitFeature();
        }
        finally { frustum.Destroy(); }

        // Central through-hole (R=6, Z=0..41) + bottom countersink cone (R=8 -> R=6, Z=0..2)
        SubtractCylinder(part, 0, 0, 0, 12, 41);
        ConeBuilder countersink = part.Features.CreateConeBuilder(null);
        try
        {
            countersink.Type = ConeBuilder.Types.DiametersAndHeight;
            countersink.Axis = part.Axes.CreateAxis(new Point3d(0, 0, 0), z, SmartObject.UpdateOption.WithinModeling);
            countersink.BaseDiameter.RightHandSide = "16";
            countersink.TopDiameter.RightHandSide = "12";
            countersink.Height.RightHandSide = "2";
            countersink.BooleanOption.Type = BooleanOperation.BooleanType.Subtract;
            countersink.BooleanOption.SetTargetBodies(part.Bodies.ToArray());
            countersink.CommitFeature();
        }
        finally { countersink.Destroy(); }

        // 4 equally spaced through holes on bolt circle R_bc=34 mm (0, 90, 180, 270 deg), R_hole=4 mm, Z=0..20
        SubtractCylinder(part, 34, 0, 0, 8, 20);
        SubtractCylinder(part, 0, 34, 0, 8, 20);
        SubtractCylinder(part, -34, 0, 0, 8, 20);
        SubtractCylinder(part, 0, -34, 0, 8, 20);

        Body[] bodies = part.Bodies.ToArray();
        if (bodies.Length != 1 || !bodies[0].IsSolidBody)
            throw new InvalidOperationException("Expected one solid after unite and subtract operations");
        Body body = bodies[0];
        RemoveParametersBuilder builder = part.Features.CreateRemoveParametersBuilder();
        try
        {
            builder.Objects.Add(body);
            builder.Commit();
        }
        finally { builder.Destroy(); }

        int featureCount = part.Features.GetFeatures().Length;
        string bodyId = body.JournalIdentifier;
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
                ",\"uf_type\":" + type + ",\"normal_sense\":" + sense +
                ",\"edge_count\":" + face.GetEdges().Length +
                ",\"bounding_box\":" + Numbers(box) + ",\"origin\":" + Numbers(origin) +
                ",\"direction\":" + Numbers(direction) +
                ",\"radius\":" + radius.ToString("R", CultureInfo.InvariantCulture) +
                ",\"radius_data\":" + data.ToString("R", CultureInfo.InvariantCulture) + "}");
        }
        if (planes != 7 || cylinders != 6 || cones != 2 || faces.Count != 15 || uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException(
                "Expected clean solid with 7 planar, 6 cylindrical, 2 conical faces; got " +
                planes + "/" + cylinders + "/" + cones);
        string json = "{\"build\":" + Quote(build) + ",\"part_path\":" + Quote(part.FullPath) +
            ",\"modified_after_save\":false,\"units\":" + Quote(part.PartUnits.ToString()) +
            ",\"feature_count\":" + featureCount + ",\"body_count\":" + bodies.Length +
            ",\"body_id\":" + Quote(bodyId) + ",\"journal_identifier\":" + Quote(bodyId) +
            ",\"face_count\":" + faces.Count + ",\"edge_count\":" + body.GetEdges().Length +
            ",\"face_breakdown\":{\"Planar\":" + planes + ",\"Cylindrical\":" + cylinders +
            ",\"Conical\":" + cones + "},\"faces\":[" + String.Join(",", faces.ToArray()) + "]}";
        File.WriteAllText(meta, json, new UTF8Encoding(false));
    }

    public static int GetUnloadOption(string arg) { return (int)Session.LibraryUnloadOption.Immediately; }
}
