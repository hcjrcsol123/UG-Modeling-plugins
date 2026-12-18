using System;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.UF;

public static class T31Fixture
{
    public static void Main(string[] args)
    {
        Session session = Session.GetSession();
        UFSession uf = UFSession.GetUFSession();
        string path = Environment.GetEnvironmentVariable("T31_FIXTURE_PATH");
        string meta = Environment.GetEnvironmentVariable("T31_FIXTURE_META");
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;
        if (!session.IsBatch || session.Parts.Work != null || build != "11.0.0.33" ||
            Path.GetFileName(path) != "T31-Composition-Blank.prt" || File.Exists(path) ||
            String.IsNullOrWhiteSpace(meta) || File.Exists(meta) ||
            String.Equals(Path.GetFullPath(path), Path.GetFullPath(meta), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Expected fresh UG11 batch fixture and separate metadata output");

        Part part = session.Parts.NewDisplay(path, Part.Units.Millimeters);
        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0) throw new InvalidOperationException("Fixture save failed");

        if (part.PartUnits != BasePart.Units.Millimeters || part.Features.GetFeatures().Length != 0 ||
            part.Bodies.ToArray().Length != 0 || part.Curves.ToArray().Length != 0 ||
            part.Sketches.ToArray().Length != 0 || part.Expressions.ToArray().Length != 0 ||
            uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected a clean blank millimeter part");

        string json = "{\"build\":\"" + build + "\",\"part_path\":\"T31-Composition-Blank.prt\"," +
            "\"modified_after_save\":false,\"units\":\"Millimeters\",\"feature_count\":0," +
            "\"body_count\":0,\"curve_count\":0,\"sketch_count\":0,\"expression_count\":0}";
        File.WriteAllText(meta, json, new UTF8Encoding(false));
    }

    public static int GetUnloadOption(string arg) { return (int)Session.LibraryUnloadOption.Immediately; }
}
