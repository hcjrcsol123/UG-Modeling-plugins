// Concatenate after a common using preamble and the three UG11 factory sources.
// This diagnostic is not the public MCP adapter. Use a new, independent input
// part and unoccupied output/evidence paths in a serialized NX test session.
public static class Ug11A3SdkProbe
{
    static string stage = "preflight", evidence;
    static readonly System.Globalization.CultureInfo CI = System.Globalization.CultureInfo.InvariantCulture;
    static string N(double x) { return x.ToString("R", CI); }
    static void Log(string key, string value) {
        string line = System.DateTime.UtcNow.ToString("o", CI) + " " + key + "=" + value + System.Environment.NewLine;
        System.IO.File.AppendAllText(evidence, line); System.Console.Write(line);
    }
    static void Need(bool value, string reason) { if (!value) throw new System.InvalidOperationException(reason); }
    static string Id(NXOpen.NXObject o) { return o == null ? "null" : o.GetType().Name + ":" + o.JournalIdentifier + ":tag=" + o.Tag; }
    static string Pt(NXOpen.Point3d p) { return "(" + N(p.X) + "," + N(p.Y) + "," + N(p.Z) + ")"; }
    static bool Near(double a, double b) { return System.Math.Abs(a-b) <= 0.00001; }
    static void CheckPoint(NXOpen.Point3d p, double x, double y, double z, string where) { Need(Near(p.X,x) && Near(p.Y,y) && Near(p.Z,z), where + " endpoint mismatch " + Pt(p)); }
    static double Input(string name, double fallback) { string s=System.Environment.GetEnvironmentVariable(name); double x=string.IsNullOrEmpty(s) ? fallback : double.Parse(s, CI); Need(!double.IsNaN(x) && !double.IsInfinity(x),name+" not finite"); return x; }
    static void Update(NXOpen.Session s, string label) { NXOpen.Session.UndoMarkId mark=s.SetUndoMark(NXOpen.Session.MarkVisibility.Invisible,label); int count=s.UpdateManager.DoUpdate(mark); Log("update",label+" errors="+count); Need(count==0,"model update error"); }
    static void Snapshot(NXOpen.Session session, Ug11RectangleFactory.Result r, double x, double y, double z, double w, double h, string label) {
        Need(session.ActiveSketch==null,"unexpected active sketch before check");
        Log(label+".sketch",Id(r.Sketch)+" feature="+Id(r.Sketch.Feature));
        r.Sketch.Activate(NXOpen.Sketch.ViewReorient.False);
        Need(session.ActiveSketch!=null && session.ActiveSketch.Tag==r.Sketch.Tag,"activation identity mismatch");
        int dof; NXOpen.Sketch.Status st=r.Sketch.GetStatus(out dof);
        Log(label+".solver","active="+Id(session.ActiveSketch)+" status="+st+" dof="+dof);
        Need(dof==0 && st==NXOpen.Sketch.Status.WellConstrained,"sketch status not well constrained");
        r.Sketch.Deactivate(NXOpen.Sketch.ViewReorient.False,NXOpen.Sketch.UpdateLevel.SketchOnly);
        Log(label+".active_after",Id(session.ActiveSketch)); Need(session.ActiveSketch==null,"sketch still active");
        double[,] points={{x,y},{x+w,y},{x+w,y+h},{x,y+h}};
        for(int i=0;i<4;i++) { NXOpen.Line l=r.Lines[i]; NXOpen.Point3d a=l.StartPoint,b=l.EndPoint; Log(label+".line",Id(l)+" start="+Pt(a)+" end="+Pt(b)); CheckPoint(a,points[i,0],points[i,1],z,label); CheckPoint(b,points[(i+1)%4,0],points[(i+1)%4,1],z,label); }
        NXOpen.SketchDimensionalConstraint[] ds={r.Width,r.Height}; double[] expect={w,h};
        for(int i=0;i<ds.Length;i++) { NXOpen.Expression e=ds[i].AssociatedExpression; Log(label+".dimension",Id(ds[i])+" expression="+Id(e)+" state="+ds[i].DimensionState+" rhs="+e.RightHandSide+" value="+N(e.Value)); Need(ds[i].DimensionState==NXOpen.SketchDimensionalConstraint.DimensionStateType.Driving && Near(e.Value,expect[i]),"driving dimension mismatch"); }
    }
    static void LogOutputs(string label, NXOpen.NXObject[] objects) { Need(objects!=null,"null "+label); Log(label+".count",objects.Length.ToString(CI)); foreach(NXOpen.NXObject o in objects) { Need(o!=null,"null output object"); Log(label+".id",Id(o)); } Need(objects.Length==4,"section did not return four entities"); }
    static void CheckBox(NXOpen.Part p, double x, double y, double z, double w, double h, double depth, string label) {
        NXOpen.Body[] b=p.Bodies.ToArray(); Need(b.Length==1 && b[0].IsSolidBody,"expected one solid body"); double[] box=new double[6]; NXOpen.UF.UFSession.GetUFSession().Modl.AskBoundingBox(b[0].Tag,box); Log(label+".body",Id(b[0])+" bbox="+string.Join(",",System.Array.ConvertAll(box,N))); double[] exp={x,y,z,x+w,y+h,z+depth}; for(int i=0;i<6;i++) Need(Near(box[i],exp[i]),"bbox mismatch index "+i);
    }
    static void CheckReopenedSketch(NXOpen.Sketch sk, double x, double y, double z, double w, double h) {
        int dimensions=0; bool foundW=false,foundH=false; bool[] matched=new bool[4]; double[,] pts={{x,y},{x+w,y},{x+w,y+h},{x,y+h}};
        foreach(NXOpen.NXObject o in sk.GetAllGeometry()) { NXOpen.Line l=o as NXOpen.Line; Log("reopened.geometry",Id(o)+(l==null?"":" start="+Pt(l.StartPoint)+" end="+Pt(l.EndPoint))); if(l==null) continue; NXOpen.Point3d a=l.StartPoint,b=l.EndPoint; bool found=false; for(int i=0;i<4;i++) { int j=(i+1)%4; bool forward=Near(a.X,pts[i,0])&&Near(a.Y,pts[i,1])&&Near(b.X,pts[j,0])&&Near(b.Y,pts[j,1]); bool backward=Near(b.X,pts[i,0])&&Near(b.Y,pts[i,1])&&Near(a.X,pts[j,0])&&Near(a.Y,pts[j,1]); if((forward||backward)&&Near(a.Z,z)&&Near(b.Z,z)&&!matched[i]) { matched[i]=true; found=true; break; } } Need(found,"unexpected reopened segment"); }
        foreach(bool ok in matched) Need(ok,"missing reopened segment");
        foreach(NXOpen.SketchConstraint c in sk.GetAllConstraintsOfType(NXOpen.Sketch.ConstraintClass.Any,NXOpen.Sketch.ConstraintType.NoCon)) { NXOpen.SketchDimensionalConstraint d=c as NXOpen.SketchDimensionalConstraint; if(d==null) continue; NXOpen.Expression e=d.AssociatedExpression; Need(e!=null,"reopened dimension expression missing"); Log("reopened.dimension",Id(d)+" expression="+Id(e)+" rhs="+e.RightHandSide+" value="+N(e.Value)+" state="+d.DimensionState+" type="+d.ConstraintType); Need(d.DimensionState==NXOpen.SketchDimensionalConstraint.DimensionStateType.Driving,"reopened dimension not driving"); dimensions++; if(d.ConstraintType==NXOpen.Sketch.ConstraintType.HorizontalDim && Near(e.Value,w)) foundW=true; if(d.ConstraintType==NXOpen.Sketch.ConstraintType.VerticalDim && Near(e.Value,h)) foundH=true; }
        Need(dimensions==2 && foundW && foundH,"reopened dimensions mismatch");
    }
    static bool SameBytes(byte[] a,byte[] b) { if(a.Length!=b.Length)return false; for(int i=0;i<a.Length;i++) if(a[i]!=b[i])return false; return true; }
    public static void Main(string[] args) {
        evidence=System.Environment.GetEnvironmentVariable("UG11_PROBE_LOG"); string source=System.Environment.GetEnvironmentVariable("UG11_PROBE_SOURCE"), target=System.Environment.GetEnvironmentVariable("UG11_PROBE_TARGET");
        if(string.IsNullOrEmpty(evidence) || !System.IO.Path.IsPathRooted(evidence) || System.IO.File.Exists(evidence)) throw new System.InvalidOperationException("log must be a new absolute path");
        try {
            Need(!string.IsNullOrEmpty(source) && !string.IsNullOrEmpty(target) && System.IO.Path.IsPathRooted(source) && System.IO.Path.IsPathRooted(target),"absolute source and target required"); source=System.IO.Path.GetFullPath(source); target=System.IO.Path.GetFullPath(target); Need(System.IO.File.Exists(source) && !System.IO.File.Exists(target) && !System.IO.Directory.Exists(target) && !string.Equals(source,target,System.StringComparison.OrdinalIgnoreCase),"source or target invalid");
            byte[] baseline=System.IO.File.ReadAllBytes(source); Log("source",source+" bytes="+baseline.Length); Log("target",target);
            double ox=Input("UG11_PROBE_ORIGIN_X",3.5),oy=Input("UG11_PROBE_ORIGIN_Y",-4.25),oz=Input("UG11_PROBE_ORIGIN_Z",2),x=Input("UG11_PROBE_X",-8.5),y=Input("UG11_PROBE_Y",6.25),w=Input("UG11_PROBE_WIDTH",17.5),h=Input("UG11_PROBE_HEIGHT",9.75),edited=Input("UG11_PROBE_EDIT_WIDTH",23.25),depth=Input("UG11_PROBE_DEPTH",4.5); Need(w>0 && h>0 && edited>0 && depth>0 && !Near(w,edited),"invalid dimensions"); Log("inputs_mm","origin="+Pt(new NXOpen.Point3d(ox,oy,oz))+" offset="+N(x)+","+N(y)+" width="+N(w)+" height="+N(h)+" edit_width="+N(edited)+" depth="+N(depth));
            stage="open"; NXOpen.Session session=NXOpen.Session.GetSession(); Need(session.Parts.Work==null && session.Parts.Display==null && session.ActiveSketch==null,"NX session not empty"); NXOpen.PartLoadStatus load; NXOpen.Part p=session.Parts.OpenDisplay(source,out load); using(load) { Log("open","part="+Id(p)+" unloaded="+load.NumberUnloadedParts); Need(load.NumberUnloadedParts==0,"unloaded parts"); } Need(p!=null && p.IsFullyLoaded && p.PartUnits==NXOpen.BasePart.Units.Millimeters && string.Equals(System.IO.Path.GetFullPath(p.FullPath),source,System.StringComparison.OrdinalIgnoreCase),"wrong source part or units"); Need(p.Sketches.ToArray().Length==0 && p.Bodies.ToArray().Length==0,"input must contain no sketches or bodies");
            stage="rectangle_create"; Log("dispatch",stage); Ug11RectangleFactory.Result r=Ug11RectangleFactory.Create(p,new NXOpen.Point3d(ox,oy,oz),x,y,w,h); Update(session,"rectangle"); Snapshot(session,r,ox+x,oy+y,oz,w,h,"initial");
            stage="edit_width"; Log("dispatch",stage+" operand="+Id(r.Width.AssociatedExpression)); r.Width.AssociatedExpression.RightHandSide=N(edited); Update(session,"edit_width"); Snapshot(session,r,ox+x,oy+y,oz,edited,h,"edited");
            stage="section"; Log("dispatch",stage+" sketch_feature="+Id(r.Sketch.Feature)+" seed="+Id(r.Lines[0])); NXOpen.Section sec=p.Sections.CreateSection(0.0095,0.01,0.5); NXOpen.CurveFeatureRule rule=p.ScRuleFactory.CreateRuleCurveFeature(new NXOpen.Features.Feature[]{r.Sketch.Feature}); sec.SetAllowedEntityTypes(NXOpen.Section.AllowTypes.OnlyCurves); sec.SetAllowRefCrvs(false); sec.AddToSection(new NXOpen.SelectionIntentRule[]{rule},r.Lines[0],null,null,new NXOpen.Point3d(ox+x,oy+y,oz),NXOpen.Section.Mode.Create,true); NXOpen.NXObject[] curves,entities; sec.GetOutputCurves(out curves); LogOutputs("section.GetOutputCurves",curves); sec.EvaluateAndAskOutputEntities(out entities); LogOutputs("section.EvaluateAndAskOutputEntities",entities);
            stage="extrude"; Log("dispatch",stage+" section="+Id(sec)); NXOpen.Features.Feature ext=Ug11ExtrudeFactory.Create(p,sec,new NXOpen.Point3d(ox,oy,oz),0,depth); Need(ext!=null,"extrude missing"); Log("extrude",Id(ext)); bool hasSketchParent=false; foreach(NXOpen.Features.Feature parent in ext.GetParents()) { Log("extrude.parent",Id(parent)); if(parent.Tag==r.Sketch.Feature.Tag) hasSketchParent=true; } Need(hasSketchParent,"extrude does not report sketch parent"); Update(session,"extrude"); CheckBox(p,ox+x,oy+y,oz,edited,h,depth,"created"); Need(SameBytes(baseline,System.IO.File.ReadAllBytes(source)),"source persisted bytes changed before save as"); Log("source_persisted_before_saveas","byte-for-byte equal");
            stage="save_reload"; Log("dispatch",stage+" source="+p.FullPath+" target="+target); Ug11SaveReloadResult save=Ug11SaveReload.SaveReload(session,p,target); Log("save_reload","state="+save.State+" phase="+save.Phase+" error="+save.ErrorCode); foreach(System.Collections.Generic.KeyValuePair<string,object> item in save.Evidence) Log("save_reload."+item.Key,System.Convert.ToString(item.Value,CI)); Need(save.State=="SAVED_REOPENED" && save.Part!=null,"save/reload unresolved"); Need(SameBytes(baseline,System.IO.File.ReadAllBytes(source)),"source persisted bytes changed"); Log("source_persisted_after_reopen","byte-for-byte equal");
            stage="reopened_verify"; NXOpen.Sketch[] sk=save.Part.Sketches.ToArray(); Need(sk.Length==1,"reopened sketch count mismatch"); int dof; NXOpen.Sketch.Status status=sk[0].GetStatus(out dof); Log("reopened.sketch",Id(sk[0])+" status="+status+" dof="+dof); CheckReopenedSketch(sk[0],ox+x,oy+y,oz,edited,h); CheckBox(save.Part,ox+x,oy+y,oz,edited,h,depth,"reopened"); Log("result","PASS");
        } catch(System.Exception ex) { Log("result","STOP stage="+stage+" type="+ex.GetType().FullName+" nx_error="+(ex is NXOpen.NXException ? ((NXOpen.NXException)ex).ErrorCode.ToString(CI) : "none")+" message="+ex.Message.Replace('\r',' ').Replace('\n',' ')+"; inspect possible side effects; do not replay automatically"); }
    }
    public static int GetUnloadOption(string arg) { return (int)NXOpen.Session.LibraryUnloadOption.Immediately; }
}

