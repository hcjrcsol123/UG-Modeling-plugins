using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
{
    internal sealed class F21SweepPlanData
    {
        internal M3SweepRequest Request;
        internal Curve[] Path;
        internal double[][] Points;
        internal string ProfileFingerprint;
        internal Dictionary<string, object> PriorDefinitions, SeedDefinitions, SketchDatumDefinitions, DefinitionAfter, GeometryAfter;
        internal Dictionary<string, object> ExpressionsBefore;
        internal Dictionary<string, Dictionary<string, object>> BodyDetailsBefore;
        internal HashSet<string> OldMirrorBodyTags;
        internal string Mode;
        internal string TargetBodyId;
        internal string TargetBodyTag;
        internal string SweptFeatureId;
        internal string BooleanFeatureId;
        internal string BooleanFeatureTag;
        internal string OutputBodyTag;
        internal bool IsLightS01;

        internal F21SweepPlanData()
        {
            PriorDefinitions = null;
            SeedDefinitions = null;
            SketchDatumDefinitions = null;
            ExpressionsBefore = null;
            BodyDetailsBefore = null;
            OldMirrorBodyTags = null;
        }
    }

    private const double F21Tol = 1.0e-6;
    private const double F21PathConnectTol = 1.0e-2;
    private static double[] F21Point(Point3d p) { return new double[] { p.X, p.Y, p.Z }; }
    private static double F21Distance(double[] a, double[] b)
    { double x=a[0]-b[0],y=a[1]-b[1],z=a[2]-b[2]; return Math.Sqrt(x*x+y*y+z*z); }
    private static double F21Dot(double[] a,double[] b) { return a[0]*b[0]+a[1]*b[1]+a[2]*b[2]; }
    private static double[] F21Unit(double[] a)
    {
        double n=Math.Sqrt(F21Dot(a,a));
        if(!IsFinite(n) || n<=1.0e-12) throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","path tangent is degenerate");
        return new double[]{a[0]/n,a[1]/n,a[2]/n};
    }
    private static bool F21InPart(Part part,NXObject item)
    { return item!=null && !item.IsOccurrence && item.OwningPart!=null && item.OwningPart.Tag.Equals(part.Tag); }

    private static void F21Ends(Curve curve,out double[][] ends,out double[][] tangents)
    {
        UFSession uf=UFSession.GetUFSession(); IntPtr ev=IntPtr.Zero;
        try
        {
            uf.Eval.Initialize2(curve.Tag,out ev);
            if(ev==IntPtr.Zero) throw new InvalidOperationException("path evaluator unavailable");
            double[] limits=new double[2]; uf.Eval.AskLimits(ev,limits);
            if(!IsFinite(limits[0]) || !IsFinite(limits[1]) || limits[0]>=limits[1]) throw new InvalidOperationException("invalid path domain");
            ends=new double[2][]; tangents=new double[2][];
            for(int i=0;i<2;i++)
            {
                double[] p=new double[3],d=new double[3]; uf.Eval.Evaluate(ev,1,limits[i],p,d);
                for(int j=0;j<3;j++) if(!IsFinite(p[j]) || !IsFinite(d[j])) throw new InvalidOperationException("nonfinite path geometry");
                ends[i]=p; tangents[i]=F21Unit(d);
            }
            if(F21Distance(ends[0],ends[1])<=F21Tol)
            {
                double length=curve.GetLength();
                if(!IsFinite(length) || length<=F21Tol)
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","degenerate path element");
            }
        }
        finally
        {
            if(ev!=IntPtr.Zero) try { uf.Eval.Free(ev); }
            catch(Exception ex) { throw M3AnalysisStateUnknown("sweep path evaluator cleanup failed",ex); }
        }
    }

    private static void F21Path(Part part,Sketch sketch,string[] ids,out Curve[] path,out double[][] points,out double[] firstTangent)
    {
        HashSet<string> selfSketchTags=new HashSet<string>(StringComparer.Ordinal);
        NXObject[] selfGeometry=sketch.GetAllGeometry();
        if(selfGeometry==null) throw new M2ModelException("MODEL_READ_FAILED","sketch geometry unavailable");
        foreach(NXObject obj in selfGeometry) if(obj!=null) selfSketchTags.Add(obj.Tag.ToString());
        Dictionary<string,Curve> available=new Dictionary<string,Curve>(StringComparer.Ordinal);
        HashSet<string> addedTags=new HashSet<string>(StringComparer.Ordinal);
        foreach(Curve c in part.Curves.ToArray())
        {
            if(c==null || selfSketchTags.Contains(c.Tag.ToString()) || !addedTags.Add(c.Tag.ToString()) ||
                c.HasUserAttribute(M7HelperAttribute, NXObject.AttributeType.String, -1)) continue;
            string id=RequiredJournalId(c,"path curve");
            if(available.ContainsKey(id)) throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","ambiguous curve identifier");
            available.Add(id,c);
        }
        foreach(Sketch s in part.Sketches.ToArray())
        {
            if(s==null || s.Tag.Equals(sketch.Tag)) continue;
            NXObject[] otherGeometry=s.GetAllGeometry();
            if(otherGeometry==null) continue;
            foreach(NXObject obj in otherGeometry)
            {
                Curve c=obj as Curve;
                if(c==null || selfSketchTags.Contains(c.Tag.ToString()) || !addedTags.Add(c.Tag.ToString()) ||
                    c.HasUserAttribute(M7HelperAttribute, NXObject.AttributeType.String, -1)) continue;
                string id=RequiredJournalId(c,"path curve");
                if(available.ContainsKey(id)) throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","ambiguous curve identifier");
                available.Add(id,c);
            }
        }
        path=new Curve[ids.Length]; double[][][] ends=new double[ids.Length][][],tangents=new double[ids.Length][][];
        HashSet<string> seen=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<ids.Length;i++)
        {
            Curve c;
            if(String.IsNullOrWhiteSpace(ids[i]) || ids[i].Length>4096 || !seen.Add(ids[i]) || !available.TryGetValue(ids[i],out c) ||
                selfSketchTags.Contains(c.Tag.ToString()) || !F21InPart(part,c) ||
                (!(c is Line) && !(c is Arc) && !(c is Ellipse) && !(c is Spline)))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","path requires unique work-part Line, Arc, Ellipse, or Spline IDs not belonging to the section sketch");
            path[i]=c; F21Ends(c,out ends[i],out tangents[i]);
        }
        points=new double[ids.Length+1][];
        if(path.Length==1)
        {
            points[0]=ends[0][0];
            points[1]=ends[0][1];
            firstTangent=tangents[0][0];
            return;
        }
        double d0=Math.Min(F21Distance(ends[0][0],ends[1][0]),F21Distance(ends[0][0],ends[1][1]));
        double d1=Math.Min(F21Distance(ends[0][1],ends[1][0]),F21Distance(ends[0][1],ends[1][1]));
        if(Math.Min(d0,d1)>F21PathConnectTol)
            throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","ordered path segments must connect within 0.01 mm");
        int startEnd;
        if(Math.Abs(d0-d1)<=F21PathConnectTol)
        {
            double[] origin=F21Point(sketch.Origin);
            startEnd=F21Distance(ends[0][1],origin)+F21Tol<F21Distance(ends[0][0],origin)?1:0;
        }
        else
        {
            startEnd=d1<d0?0:1;
        }
        points[0]=ends[0][startEnd];
        points[1]=ends[0][1-startEnd];
        firstTangent=startEnd==0
            ? tangents[0][0]
            : new double[]{-tangents[0][1][0],-tangents[0][1][1],-tangents[0][1][2]};
        for(int i=1;i<path.Length;i++)
        {
            double dist0=F21Distance(points[i],ends[i][0]);
            double dist1=F21Distance(points[i],ends[i][1]);
            int matchEnd=dist1<dist0?1:0;
            double matchDist=matchEnd==1?dist1:dist0;
            if(matchDist>F21PathConnectTol)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","ordered path segments must connect within 0.01 mm");
            points[i+1]=ends[i][1-matchEnd];
        }
    }

    private static void F21Profile(Part part,Sketch sketch,string output,double[] start,double[] tangent)
    {
        NXObject[] geometry=sketch.GetAllGeometry(); if(geometry==null) throw new M2ModelException("UNSUPPORTED_PROFILE","sketch geometry unavailable");
        UFSession uf=UFSession.GetUFSession();
        int activeCount=0;
        foreach(NXObject item in geometry)
        {
            Curve curve=item as Curve; if(curve==null) continue;
            UFSket.ReferenceStatus status; uf.Sket.AskReferenceStatus(sketch.Tag,curve.Tag,out status);
            if(status==UFSket.ReferenceStatus.Reference) continue;
            if(status!=UFSket.ReferenceStatus.Active || !F21InPart(part,curve) ||
                (!(curve is Line) && !(curve is Arc) && !(curve is Ellipse) && !(curve is Spline)))
                throw new M2ModelException("UNSUPPORTED_PROFILE","only active same-part Line, Arc, Ellipse, or Spline profile geometry is supported");
            activeCount++;
        }
        if(activeCount==0) throw new M2ModelException("UNSUPPORTED_PROFILE","sketch has no active profile curves");
    }

    private static Dictionary<string,object> F21CaptureSeedDefinitions(Part part)
    {
        Dictionary<string,object> records=new Dictionary<string,object>(StringComparer.Ordinal);
        foreach(Feature f in part.Features)
        {
            if(!(f is Block) && !(f is Extrude)) continue;
            string id=RequiredJournalId(f,"sweep prior feature");
            try { records.Add(id,V2FeaturePatternFactory.ReadSeedIsolated(Session.GetSession(),part,f,delegate{return F19Inventory(part);})); }
            catch(V2FeaturePatternFactory.ReadStateUnknownException ex) { throw M3AnalysisStateUnknown("sweep prior feature reader could not restore state",ex); }
            catch(Exception ex) { throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","prior block or extrude definition is unavailable ("+ex.GetType().Name+")"); }
        }
        return records;
    }

    // No undo or update: an unexpected state change makes the read outcome unknown.
    private static T F21AuditRead<T>(Part part, Func<T> read)
    {
        bool dirty; string before;
        try
        {
            dirty=part.IsModified; before=F19Inventory(part);
            if(part.IsModified!=dirty)throw new InvalidOperationException("initial inventory changed dirty state");
        }
        catch(Exception ex){throw M3AnalysisStateUnknown("sweep datum initial state could not be established",ex);}
        T result=default(T); Exception failure=null;
        try {result=read();} catch(Exception ex){failure=ex;}
        try
        {
            if(part.IsModified!=dirty)throw new InvalidOperationException("datum read changed dirty state");
            string after=F19Inventory(part);
            if(part.IsModified!=dirty || !String.Equals(before,after,StringComparison.Ordinal))
                throw new InvalidOperationException("datum read changed captured inventory");
        }
        catch(Exception ex){throw M3AnalysisStateUnknown("sweep datum read state could not be proven unchanged",ex);}
        if(failure!=null)throw failure;
        return result;
    }

    private static NXObject F21DatumObject(Part part,Tag tag,string label)
    {
        if(tag==Tag.Null)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION",label+" tag is null");
        NXObject item=NXOpen.Utilities.NXObjectManager.Get(tag) as NXObject;
        if(!F21InPart(part,item) || !item.Tag.Equals(tag))
            throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION",label+" is not a unique native work-part object");
        return item;
    }

    private static void F21DatumVector(double[] value,string label)
    {
        if(value==null || value.Length!=3 || !IsFinite(value[0]) || !IsFinite(value[1]) || !IsFinite(value[2]))
            throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION",label+" is not a finite vector");
    }

    private static double[] F21Vector(Vector3d v){return new double[]{v.X,v.Y,v.Z};}
    private static double[] F21Cross(double[] a,double[] b)
    {return new double[]{a[1]*b[2]-a[2]*b[1],a[2]*b[0]-a[0]*b[2],a[0]*b[1]-a[1]*b[0]};}

    // UF_SO_ASK_ALL_PARENTS, UF_SO_ASK_UNLOADED_PARENTS and
    // UF_SO_ASK_DUMB_SO_PARENTS are defined in the installed uf_so.h.
    private static HashSet<string> F21DatumParents(Part part,Tag tag,HashSet<string> allowed,bool recursive)
    {
        HashSet<string> result=new HashSet<string>(StringComparer.Ordinal);
        foreach(NXObject item in F21QueryDatumParents(part,tag,recursive))
        {
            string key=item.Tag.ToString();
            if(!allowed.Contains(key) || !result.Add(key))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum has an unexpected or duplicate parent");
        }
        return result;
    }

    private static List<NXObject> F21QueryDatumParents(Part part,Tag tag,bool recursive)
    {
        UFSession uf=UFSession.GetUFSession();bool isSo,isSubclass;
        uf.So.IsSo(tag,out isSo);uf.So.IsSubclass(tag,out isSubclass);
        if(!isSo || !isSubclass)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","parent query requires a parameterized smart object");
        int status;uf.So.AskParentStatus(tag,out status);
        if(status!=0)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum smart-object parent status is not clean");
        int count;Tag[] parents;int options=8|32|512|(recursive?16:0);
        uf.So.AskParents(tag,options,out count,out parents);
        if(count<0 || (parents==null ? count!=0 : parents.Length!=count))
            throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum parent list is unavailable");
        List<NXObject> result=new List<NXObject>();HashSet<string> seen=new HashSet<string>(StringComparer.Ordinal);
        if(parents!=null)foreach(Tag parent in parents)
        {
            NXObject item=F21DatumObject(part,parent,"datum parent"); string key=item.Tag.ToString();
            if(key==tag.ToString() || !seen.Add(key))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum has unknown, cyclic or duplicate parents");
            result.Add(item);
        }
        return result;
    }

    private static string F21EnumText(object value,string label)
    {
        if(value==null || !value.GetType().IsEnum || !Enum.IsDefined(value.GetType(),value))
            throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION",label+" is not a recognized enum value");
        return value.ToString();
    }

    private static Dictionary<string,object> F21DatumLeaf(Part part,NXObject item)
    {
        UFSession uf=UFSession.GetUFSession();bool isSo,isSubclass;
        uf.So.IsSo(item.Tag,out isSo);uf.So.IsSubclass(item.Tag,out isSubclass);
        if(!isSubclass)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source is not a smart-object subclass");
        int nativeType,nativeSubtype;uf.Obj.AskTypeAndSubtype(item.Tag,out nativeType,out nativeSubtype);
        Direction direction=item as Direction;
        if(direction!=null)
        {
            if(isSo)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source direction must be non-parameterized");
            double[] origin=F21Point(direction.Origin),vector=F21Vector(direction.Vector);
            F21DatumVector(origin,"source direction origin");F21DatumVector(vector,"source direction vector");
            string sense=F21EnumText(direction.Sense,"direction sense");
            if(Math.Abs(F21Dot(vector,vector)-1)>1e-9 || sense!="Forward")
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","source direction is not unit length");
            return new Dictionary<string,object>{{"kind","Direction"},{"tag",item.Tag.ToString()},
                {"is_so",isSo},{"is_subclass",isSubclass},{"native_type",nativeType},{"native_subtype",nativeSubtype},
                {"origin",origin},{"vector",vector},{"sense",sense},
                {"update",F21EnumText(direction.Update,"direction update")}};
        }
        Scalar scalar=item as Scalar;
        if(scalar!=null)
        {
            if(isSo)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source scalar must be non-parameterized");
            double nativeValue;uf.So.AskDoubleOfScalar(item.Tag,out nativeValue);
            string dimension=F21EnumText(scalar.Dimensionality,"scalar dimensionality");
            if(!IsFinite(scalar.Value) || !IsFinite(nativeValue) || dimension!="None" ||
               Math.Abs(nativeValue-1)>1e-9 || Math.Abs(nativeValue-scalar.Value)>1e-9 || !String.IsNullOrEmpty(scalar.MeasurementName))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","source scalar must be an unmeasured unit constant");
            return new Dictionary<string,object>{{"kind","Scalar"},{"tag",item.Tag.ToString()},
                {"is_so",isSo},{"is_subclass",isSubclass},{"native_type",nativeType},{"native_subtype",nativeSubtype},
                {"dimensionality",dimension},{"value",scalar.Value},{"uf_double",nativeValue},{"measurement_name",scalar.MeasurementName},
                {"update",F21EnumText(scalar.Update,"scalar update")}};
        }
        Plane plane=item as Plane;
        if(plane!=null)
        {
            if(!isSo || F21QueryDatumParents(part,item.Tag,false).Count!=0 || F21QueryDatumParents(part,item.Tag,true).Count!=0)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","source plane has an unsupported parent graph");
            NXObject[] geometry=plane.GetGeometry();
            if(plane.Method!=PlaneTypes.MethodType.Undefined || geometry==null || geometry.Length!=0 ||
               plane.Expression!=null || plane.OffsetExpression!=null || plane.Flip || plane.OffsetFlip)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","source plane is not an independent fixed plane");
            double[] origin=F21Point(plane.Origin),normal=F21Vector(plane.Normal);
            F21DatumVector(origin,"source plane origin");F21DatumVector(normal,"source plane normal");
            if(Math.Abs(F21Dot(normal,normal)-1)>1e-9)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","source plane normal is not unit length");
            return new Dictionary<string,object>{{"kind","Plane"},{"tag",item.Tag.ToString()},
                {"is_so",isSo},{"is_subclass",isSubclass},{"native_type",nativeType},{"native_subtype",nativeSubtype},
                {"method",F21EnumText(plane.Method,"plane method")},{"geometry",new object[0]},
                {"origin",origin},{"normal",normal},{"expression",null},{"offset_expression",null},{"flip",plane.Flip},{"offset_flip",plane.OffsetFlip},
                {"update",F21EnumText(plane.Update,"plane update")}};
        }
        NXOpen.Point point=item as NXOpen.Point;
        if(point!=null)
        {
            if(isSo || point.IsReference)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source point must be a non-reference constant");
            double[] coordinates=F21Point(point.Coordinates);F21DatumVector(coordinates,"source point");
            return new Dictionary<string,object>{{"kind","Point"},{"tag",item.Tag.ToString()},
                {"is_so",isSo},{"is_subclass",isSubclass},{"native_type",nativeType},{"native_subtype",nativeSubtype},
                {"coordinates",coordinates},{"is_reference",point.IsReference},{"update",F21EnumText(point.Update,"point update")}};
        }
        throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source type is not supported");
    }

    private static void F21DatumVisit(string node,Dictionary<string,HashSet<string>> edges,HashSet<string> visiting,HashSet<string> done)
    {
        if(done.Contains(node))return;
        if(!visiting.Add(node))throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum dependency graph contains a cycle");
        foreach(string parent in edges[node])F21DatumVisit(parent,edges,visiting,done);
        visiting.Remove(node);done.Add(node);
    }

    private static Dictionary<string,object> F21ReadSketchDatum(Part part,DatumCsys datum,Sketch sketch)
    {
        return F21AuditRead(part,delegate {return F21ReadSketchDatumCore(part,datum,sketch);});
    }

    // Callers of the core must supply an equivalent before/after state audit.
    private static Dictionary<string,object> F21ReadSketchDatumCore(Part part,DatumCsys datum,Sketch sketch)
    {
        Plane ignored;return F21ReadSketchDatumCore(part,datum,sketch,out ignored);
    }

    private static Dictionary<string,object> F21ReadSketchDatumCore(Part part,DatumCsys datum,Sketch sketch,out Plane sourcePlane)
    {
            sourcePlane=null;
            if(!F21InPart(part,datum) || !F21InPart(part,sketch) || sketch.Feature==null || !F21InPart(part,sketch.Feature))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum or sketch is not native to the work part");
            Feature[] parents=datum.GetParents(),children=datum.GetChildren(),sketchParents=sketch.Feature.GetParents();
            if(parents==null || parents.Length!=0 || children==null || children.Length!=1 || children[0]==null ||
               !children[0].Tag.Equals(sketch.Feature.Tag) || sketchParents==null || sketchParents.Length!=1 ||
               sketchParents[0]==null || !sketchParents[0].Tag.Equals(datum.Tag))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum is not the unique parent of one sketch feature");
            Expression[] expressions=datum.GetExpressions(); NXObject[] entities=datum.GetEntities();
            if(expressions==null || expressions.Length!=0 || entities==null)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum expressions or entities are not a fixed closed definition");
            // The observed sketch-owned internal datum reports associative even
            // when its complete, same-part smart-object graph is closed.
            bool associative=datum.IsAssociative();
            if(!associative)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","unsupported sketch datum association mode");
            UFSession uf=UFSession.GetUFSession();Tag csysTag,originTag;Tag[] axisTags,planeTags;
            uf.Modl.AskDatumCsysComponents(datum.Tag,out csysTag,out originTag,out axisTags,out planeTags);
            if(axisTags==null || axisTags.Length!=3 || planeTags==null || planeTags.Length!=3)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum component list is incomplete");
            Tag xformTag=uf.Modl.AskXformTagOfDatumCsys(datum.Tag);
            List<Tag> componentTags=new List<Tag>();componentTags.Add(originTag);componentTags.AddRange(axisTags);componentTags.AddRange(planeTags);
            List<Tag> allTags=new List<Tag>();allTags.Add(csysTag);allTags.Add(xformTag);allTags.AddRange(componentTags);
            HashSet<string> tags=new HashSet<string>(StringComparer.Ordinal);
            foreach(Tag tag in allTags){NXObject item=F21DatumObject(part,tag,"datum component");if(!tags.Add(item.Tag.ToString()))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum components do not have unique identities");}
            foreach(Tag tag in componentTags)
            {
                bool isSo;uf.So.IsSo(tag,out isSo);
                if(isSo)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum component must be non-parameterized");
            }
            HashSet<string> expectedEntities=new HashSet<string>(StringComparer.Ordinal);
            foreach(Tag tag in componentTags)expectedEntities.Add(tag.ToString());
            expectedEntities.Add(csysTag.ToString());
            HashSet<string> actualEntities=new HashSet<string>(StringComparer.Ordinal);
            foreach(NXObject entity in entities)
            {
                if(!F21InPart(part,entity) || !actualEntities.Add(entity.Tag.ToString()))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum entity is ambiguous or external");
            }
            if(!actualEntities.SetEquals(expectedEntities))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum entity set is not the supported component set");
            // Origin, datum axes and datum planes are not smart objects. Query
            // only the CSYS, Xform and the Xform's four smart source objects.
            List<NXObject> sources=F21QueryDatumParents(part,xformTag,false);
            if(sources.Count!=4)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum transform must have exactly four fixed sources");
            HashSet<string> sourceTags=new HashSet<string>(StringComparer.Ordinal),kinds=new HashSet<string>(StringComparer.Ordinal);
            Dictionary<string,object> sourceDefinitions=new Dictionary<string,object>(StringComparer.Ordinal);
            Direction sourceDirection=null;NXOpen.Point sourcePoint=null;
            foreach(NXObject source in sources)
            {
                string sourceTag=source.Tag.ToString();
                if(tags.Contains(sourceTag) || !sourceTags.Add(sourceTag))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source identity is ambiguous");
                Dictionary<string,object> sourceDefinition=F21DatumLeaf(part,source);
                if(!kinds.Add((string)sourceDefinition["kind"]))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source types are not unique");
                if(sourceDefinition["kind"].Equals("Plane"))sourcePlane=source as Plane;
                if(sourceDefinition["kind"].Equals("Direction"))sourceDirection=source as Direction;
                if(sourceDefinition["kind"].Equals("Point"))sourcePoint=source as NXOpen.Point;
                sourceDefinitions.Add(sourceTag,sourceDefinition);
            }
            if(sourcePlane==null || sourceDirection==null || sourcePoint==null || !kinds.SetEquals(new string[]{"Direction","Scalar","Plane","Point"}))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum transform source types are not supported");
            HashSet<string> csysDirect=new HashSet<string>(new string[]{xformTag.ToString()},StringComparer.Ordinal);
            if(!F21DatumParents(part,csysTag,csysDirect,false).SetEquals(csysDirect) ||
               !F21DatumParents(part,xformTag,sourceTags,true).SetEquals(sourceTags))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum transform parent graph differs from its fixed sources");
            HashSet<string> csysRecursive=new HashSet<string>(sourceTags,StringComparer.Ordinal);csysRecursive.Add(xformTag.ToString());
            if(!F21DatumParents(part,csysTag,csysRecursive,true).SetEquals(csysRecursive))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum coordinate system parent closure is incomplete");
            NXObject attached=sketch.AttachPlane as NXObject;
            if(!F21InPart(part,attached) || !attached.Tag.Equals(planeTags[0]))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","sketch is not attached to this datum's XY plane");
            double[] origin=new double[3],matrix=new double[16],x=new double[3],y=new double[3],z=new double[3];double scale;
            uf.So.AskPointOfXform(xformTag,origin);uf.So.AskMatrixOfXform(xformTag,matrix);uf.So.AskScaleOfXform(xformTag,out scale);
            uf.So.AskXDirectionOfXform(xformTag,x);uf.So.AskYDirectionOfXform(xformTag,y);uf.So.AskZDirectionOfXform(xformTag,z);
            F21DatumVector(origin,"datum origin");F21DatumVector(x,"datum x");F21DatumVector(y,"datum y");F21DatumVector(z,"datum z");
            foreach(double value in matrix)if(!IsFinite(value))throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum matrix is not finite");
            double[] matrixRotation=new double[9],matrixTranslation=new double[3];double matrixScale;
            uf.Mtx4.AskRotation(matrix,matrixRotation);uf.Mtx4.AskTranslation(matrix,matrixTranslation);uf.Mtx4.AskScale(matrix,out matrixScale);
            F21DatumVector(matrixTranslation,"datum matrix translation");
            foreach(double value in matrixRotation)if(!IsFinite(value))throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum matrix rotation is not finite");
            if(!IsFinite(scale) || Math.Abs(scale-1)>1e-9 || Math.Abs(F21Dot(x,x)-1)>1e-9 || Math.Abs(F21Dot(y,y)-1)>1e-9 ||
               Math.Abs(F21Dot(z,z)-1)>1e-9 || Math.Abs(F21Dot(x,y))>1e-9 || Math.Abs(F21Dot(x,z))>1e-9 ||
               Math.Abs(F21Dot(y,z))>1e-9 || F21Distance(F21Cross(x,y),z)>1e-9 || !IsFinite(matrixScale) ||
               Math.Abs(matrixScale-scale)>1e-9 || F21Distance(matrixTranslation,origin)>F21Tol)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum frame is not unit scale and right-handed orthonormal");
            NXOpen.CoordinateSystem csys=F21DatumObject(part,csysTag,"datum coordinate system") as NXOpen.CoordinateSystem;
            NXOpen.Point point=F21DatumObject(part,originTag,"datum origin point") as NXOpen.Point;
            if(csys==null || point==null)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum component types are unsupported");
            Matrix3x3 c=csys.Orientation.Element,s=sketch.Orientation.Element;
            double[][] frame=new double[][]{x,y,z};
            double[][] csysFrame=new double[][]{new double[]{c.Xx,c.Xy,c.Xz},new double[]{c.Yx,c.Yy,c.Yz},new double[]{c.Zx,c.Zy,c.Zz}};
            double[][] sketchFrame=new double[][]{new double[]{s.Xx,s.Xy,s.Xz},new double[]{s.Yx,s.Yy,s.Yz},new double[]{s.Zx,s.Zy,s.Zz}};
            double[] csysOrigin=F21Point(csys.Origin),pointOrigin=F21Point(point.Coordinates),sketchOrigin=F21Point(sketch.Origin);
            F21DatumVector(csysOrigin,"coordinate system origin");F21DatumVector(pointOrigin,"point origin");F21DatumVector(sketchOrigin,"sketch origin");
            double[] sourcePlaneOrigin=F21Point(sourcePlane.Origin),sourcePlaneNormal=F21Vector(sourcePlane.Normal);
            double[] sourceDirectionOrigin=F21Point(sourceDirection.Origin),sourceDirectionVector=F21Vector(sourceDirection.Vector),sourcePointOrigin=F21Point(sourcePoint.Coordinates);
            F21DatumVector(sourcePlaneOrigin,"source plane origin");F21DatumVector(sourcePlaneNormal,"source plane normal");
            F21DatumVector(sourceDirectionOrigin,"source direction origin");F21DatumVector(sourceDirectionVector,"source direction vector");F21DatumVector(sourcePointOrigin,"source point origin");
            if(F21Distance(sourcePlaneOrigin,origin)>F21Tol || F21Distance(sourcePlaneNormal,z)>1e-9 ||
               F21Distance(sourceDirectionOrigin,origin)>F21Tol || F21Distance(sourceDirectionVector,x)>1e-9 || F21Distance(sourcePointOrigin,origin)>F21Tol)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum sources do not match the native coordinate frame");
            if(F21Distance(origin,csysOrigin)>F21Tol || F21Distance(origin,pointOrigin)>F21Tol || F21Distance(origin,sketchOrigin)>F21Tol)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum origin differs from components or sketch");
            for(int i=0;i<3;i++)
            {
                F21DatumVector(csysFrame[i],"coordinate system direction");F21DatumVector(sketchFrame[i],"sketch direction");
                double[] rotationRow=new double[]{matrixRotation[3*i],matrixRotation[3*i+1],matrixRotation[3*i+2]};
                if(F21Distance(frame[i],csysFrame[i])>1e-9 || F21Distance(frame[i],sketchFrame[i])>1e-9 || F21Distance(frame[i],rotationRow)>1e-9)
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum frame differs from matrix, coordinate system or sketch");
            }
            List<object> components=new List<object>();
            for(int i=0;i<3;i++)
            {
                DatumAxis axis=F21DatumObject(part,axisTags[i],"datum axis") as DatumAxis;
                DatumPlane plane=F21DatumObject(part,planeTags[i],"datum plane") as DatumPlane;
                if(axis==null || plane==null)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum component type is unsupported");
                double[] ao=F21Point(axis.Origin),ad=F21Vector(axis.Direction),po=F21Point(plane.Origin),pn=F21Vector(plane.Normal);
                F21DatumVector(ao,"axis origin");F21DatumVector(ad,"axis direction");F21DatumVector(po,"plane origin");F21DatumVector(pn,"plane normal");
                if(F21Distance(ao,origin)>F21Tol || F21Distance(po,origin)>F21Tol ||
                   F21Distance(ad,frame[i])>1e-9 || F21Distance(pn,frame[(i+2)%3])>1e-9)
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum axis or plane differs from frame");
                components.Add(new object[]{axis.Tag.ToString(),ao,ad,plane.Tag.ToString(),po,pn});
            }
            return new Dictionary<string,object>{{"feature_id",RequiredJournalId(datum,"sketch datum")},{"feature_tag",datum.Tag.ToString()},
                {"sketch_id",RequiredJournalId(sketch,"sketch")},{"sketch_feature_tag",sketch.Feature.Tag.ToString()},
                {"associative",associative},
                {"csys_tag",csysTag.ToString()},{"xform_tag",xformTag.ToString()},{"origin_tag",originTag.ToString()},
                {"origin",origin},{"x",x},{"y",y},{"z",z},{"matrix",matrix},{"scale",scale},{"components",components},
                {"sources",sourceDefinitions},{"source_plane_tag",sourcePlane.Tag.ToString()},{"attach_plane_tag",attached.Tag.ToString()}};
    }

    private static Dictionary<string,object> F21CaptureSketchDatums(Part part)
    {
        return F21AuditRead(part,delegate
        {
            Dictionary<string,Sketch> sketches=new Dictionary<string,Sketch>(StringComparer.Ordinal);
            foreach(Sketch sketch in part.Sketches.ToArray())
            {
                if(!F21InPart(part,sketch) || sketch.Feature==null || !F21InPart(part,sketch.Feature) ||
                   sketches.ContainsKey(sketch.Feature.Tag.ToString()))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","sketch feature mapping is not unique and native");
                sketches.Add(sketch.Feature.Tag.ToString(),sketch);
            }
            Dictionary<string,object> result=new Dictionary<string,object>(StringComparer.Ordinal);
            HashSet<string> usedSketches=new HashSet<string>(StringComparer.Ordinal);
            foreach(Feature feature in part.Features)
            {
                DatumCsys datum=feature as DatumCsys;if(datum==null)continue;
                Feature[] children=datum.GetChildren();Sketch sketch;
                if(children==null || children.Length!=1 || children[0]==null || !sketches.TryGetValue(children[0].Tag.ToString(),out sketch))continue;
                if(!usedSketches.Add(children[0].Tag.ToString()))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","multiple datum features claim one sketch");
                string id=RequiredJournalId(datum,"sketch datum");
                if(result.ContainsKey(id))throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum feature identity is ambiguous");
                result.Add(id,F21ReadSketchDatum(part,datum,sketch));
            }
            return result;
        });
    }

    public M3PlanSnapshot PrepareSweep(M2ModelBinding binding,M3SweepRequest source)
    {
        string mode=String.IsNullOrEmpty(source==null?null:source.Mode)?"create":source.Mode;
        string targetBodyId=source==null?null:source.TargetBodyId;
        if(source==null || String.IsNullOrWhiteSpace(source.RevisionId) || String.IsNullOrWhiteSpace(source.SketchId) ||
           source.PathCurveIds==null || source.PathCurveIds.Length<1 || source.PathCurveIds.Length>64 ||
           (source.ProfileOutput!="solid" && source.ProfileOutput!="sheet") ||
           (source.OrientationMode!="transport" && source.OrientationMode!="linear_twist") || !IsFinite(source.TwistAngleDeg) ||
           Math.Abs(source.TwistAngleDeg)>3600.0 || (source.OrientationMode=="transport" && source.TwistAngleDeg!=0.0) ||
           (mode!="create" && mode!="unite" && mode!="subtract" && mode!="intersect") ||
           (mode=="create" && !String.IsNullOrEmpty(targetBodyId)) ||
           (mode!="create" && String.IsNullOrWhiteSpace(targetBodyId)) ||
           (mode!="create" && source.ProfileOutput=="sheet"))
            throw new M2ModelException("INVALID_REQUEST","invalid sweep request");
        BindingState state=RequireState(binding); Part part=state.WorkPart;
        RequireWritableSimplePart(part,true);RequireMillimeterPartAndUnit(part,"mm","mm");
        if(state.Session.ActiveSketch!=null)throw new M2ModelException("NX_BUSY","end active sketch");
        SnapshotResult capture=Capture(binding,state);
        if(!String.Equals(source.RevisionId,binding.RevisionId,StringComparison.Ordinal))throw new M2ModelException("STALE_REVISION","revision changed");
        Body targetBody=null;
        if(mode!="create")
        {
            targetBody=FindBody(part,targetBodyId);
            if(!F21InPart(part,targetBody) || !targetBody.IsSolidBody)
                throw new M2ModelException("INVALID_REQUEST","sweep boolean mode requires a solid native work-part target body");
        }
        Sketch sketch=FindSketch(part,source.SketchId);
        if(!F21InPart(part,sketch) || sketch.Feature==null)throw new M2ModelException("UNSUPPORTED_PROFILE","native work-part sketch is required");
        Curve[] path;double[][] points;double[] tangent;F21Path(part,sketch,source.PathCurveIds,out path,out points,out tangent);
        F21Profile(part,sketch,source.ProfileOutput,points[0],tangent);
        M3PlanState plan=CreateM3PlanState(binding,state,"create_sweep",capture,F12MassPropertyAccuracy);
        plan.F21Sweep=new F21SweepPlanData(); F21SweepPlanData data=plan.F21Sweep;
        data.Request=new M3SweepRequest
        {
            RevisionId=source.RevisionId,
            SketchId=source.SketchId,
            PathCurveIds=(string[])source.PathCurveIds.Clone(),
            ProfileOutput=source.ProfileOutput,
            OrientationMode=source.OrientationMode,
            TwistAngleDeg=source.TwistAngleDeg,
            Mode=mode,
            TargetBodyId=mode=="create"?null:targetBodyId,
            FeatureName=source.FeatureName
        };
        data.Path=path;data.Points=points;data.ProfileFingerprint=null;
        data.Mode=mode;data.TargetBodyId=data.Request.TargetBodyId;
        data.TargetBodyTag=targetBody==null?null:targetBody.Tag.ToString();
        data.IsLightS01=true;
        plan.Sketch=sketch;plan.SketchId=RequiredJournalId(sketch,"sweep sketch");
        plan.SketchRecordBefore=Clone(FindSketchRecord(capture.Snapshot,plan.SketchId));
        plan.F12SemanticBefore=capture.Snapshot;
        Dictionary<string,object> view=new Dictionary<string,object>
        {
            {"kind","create_sweep"},{"revision_id",binding.RevisionId},{"sketch_id",plan.SketchId},
            {"path_curve_ids",data.Request.PathCurveIds},{"path_points_mm",points},{"profile_output",source.ProfileOutput},
            {"orientation_mode",source.OrientationMode},{"twist_angle_deg",source.TwistAngleDeg},
            {"mode",mode},{"target_body_id",data.TargetBodyId},{"verification_mode","LIGHT_S01"},
            {"supported_domain","Active Line/Arc/Ellipse/Spline profile and non-self-sketch path curves (open or closed single curve), twist in [-3600, 3600] deg, modes create/unite/subtract/intersect."}
        };
        return new M3PlanSnapshot{Kind="create_sweep",RevisionId=binding.RevisionId,SketchId=plan.SketchId,PublicView=view,AdapterState=plan};
    }

    private M3ExecutionResult ExecuteF21SweepPlan(M2ModelBinding binding,M3PlanSnapshot prepared,M3PlanState plan)
    {
        if(binding==null || prepared==null || plan==null || plan.F21Sweep==null || prepared.Kind!="create_sweep" || !Object.ReferenceEquals(prepared.AdapterState,plan))
            return M3Execution("UNCHANGED",binding==null?null:binding.RevisionId,null,"INVALID_PLAN","sweep plan unavailable");
        BindingState state;try{state=RequireState(binding);}catch(M2ModelException ex){return M3Execution("UNCHANGED",binding.RevisionId,null,ex.Code,ex.Message);}
        if(plan.Execution!=null)
            return M3Execution("UNCHANGED",binding.RevisionId,null,"PLAN_ALREADY_USED","sweep plans are single-use");
        string reason;if(!Object.ReferenceEquals(state,plan.BindingState) || !String.Equals(prepared.RevisionId,plan.RevisionId,StringComparison.Ordinal) || !IsBindingCurrent(binding,out reason) || !String.Equals(binding.RevisionId,plan.RevisionId,StringComparison.Ordinal))
            return M3Execution("UNCHANGED",binding.RevisionId,null,"STALE_PLAN","binding or revision changed");
        F21SweepPlanData d=plan.F21Sweep;
        string mode=String.IsNullOrEmpty(d.Mode)?"create":d.Mode;
        Body targetBody=null;
        try
        {
            RequireWritableSimplePart(state.WorkPart,true);RequireMillimeterPartAndUnit(state.WorkPart,"mm","mm");
            if(state.Session.ActiveSketch!=null)throw new M2ModelException("NX_BUSY","end active sketch");
            SnapshotResult current=Capture(binding,state);
            if(!String.Equals(binding.RevisionId,plan.RevisionId,StringComparison.Ordinal) ||
                !String.Equals(plan.SemanticBefore,CanonicalSemanticSnapshot(current.Snapshot),StringComparison.Ordinal))
                throw new M2ModelException("STALE_PLAN","model changed since sweep preparation");
            if(mode!="create")
            {
                targetBody=FindBody(state.WorkPart,d.TargetBodyId);
                if(!F21InPart(state.WorkPart,targetBody) || !targetBody.IsSolidBody ||
                    (!String.IsNullOrEmpty(d.TargetBodyTag) && !String.Equals(targetBody.Tag.ToString(),d.TargetBodyTag,StringComparison.Ordinal)))
                    throw new M2ModelException("STALE_PLAN","sweep target body changed");
            }
        }
        catch(M2ModelException ex){return M3Execution("UNCHANGED",binding.RevisionId,null,ex.Code,ex.Message);}
        catch(Exception ex){M2ModelException unknown=F12AnalysisStateUnknownOrNull(ex,"sweep precondition cleanup failed");return unknown!=null?M3Execution("UNKNOWN",binding.RevisionId,null,unknown.Code,unknown.Message):M3Execution("UNCHANGED",binding.RevisionId,null,"MODEL_READ_FAILED","sweep precondition read failed ("+ex.GetType().Name+")");}
        Session.UndoMarkId mark;try{mark=state.Session.SetUndoMark(Session.MarkVisibility.Invisible,"F21 native sweep transaction");}
        catch(Exception ex){return M3Execution("UNCHANGED",binding.RevisionId,null,"UPDATE_FAILED","undo mark failed ("+ex.GetType().Name+")");}
        try
        {
            V2SweepFactory.NativeResult native=V2SweepFactory.Create(state.WorkPart,plan.Sketch,d.Path,d.Points,d.Request.ProfileOutput,d.Request.OrientationMode,d.Request.TwistAngleDeg,null,mode,targetBody);
            Swept feature=native.Feature;
            Feature booleanFeature=native.BooleanFeature;
            if(feature==null)throw new M2ModelException("M3_UPDATE_FAILED","sweep feature creation returned null");
            Feature namedFeature=booleanFeature!=null?booleanFeature:(Feature)feature;
            NxFeatureNameHelper.Apply(namedFeature,d.Request.FeatureName);
            plan.Feature=namedFeature;
            plan.FeatureId=RequiredJournalId(namedFeature,"sweep feature");
            d.SweptFeatureId=RequiredJournalId(feature,"sweep feature");
            d.BooleanFeatureId=booleanFeature==null?null:RequiredJournalId(booleanFeature,"sweep boolean feature");
            d.BooleanFeatureTag=booleanFeature==null?null:booleanFeature.Tag.ToString();
            int updateErrors=SimpleFeatureVerification.VerifyUpdate(state.Session,mark);
            if(updateErrors!=0)throw new M2ModelException("M3_UPDATE_FAILED","sweep update failed with "+updateErrors.ToString(CultureInfo.InvariantCulture)+" error(s)");
            Body outputBody=native.OutputBody;
            if(outputBody==null)
            {
                Body[] namedBodies=SimpleFeatureVerification.GetFeatureBodies(namedFeature);
                if(namedBodies.Length>0) outputBody=namedBodies[0];
                else if(booleanFeature!=null)
                {
                    Body[] sweptBodies=SimpleFeatureVerification.GetFeatureBodies(feature);
                    if(sweptBodies.Length>0) outputBody=sweptBodies[0];
                }
            }
            if(outputBody==null)throw new M2ModelException("F21_POSTCONDITION_FAILED","sweep output body is missing");
            SimpleFeatureVerification.VerifyBodiesConsistent(new Body[]{outputBody});
            SimpleFeatureVerification.VerifyBodiesConsistent(state.WorkPart.Bodies.ToArray());
            Dictionary<string,object> geometry=V2SweepGeometry.VerifyLight(state.WorkPart,outputBody,d.Request.ProfileOutput);
            bool coverage=geometry!=null && Object.Equals(geometry["status"],"LIGHT_VERIFIED_S01");
            plan.ExecutionFailureEvidence=new Dictionary<string,object>{{"geometry",geometry},{"mode",mode}};
            if(!coverage)throw new M2ModelException("F21_POSTCONDITION_FAILED","sweep light geometry verification failed");
            if(plan.ForcePostCommitVerificationFailureForTesting)throw new M2ModelException("F21_FORCED_POST_COMMIT_FAILURE","test-only sweep post-commit failure");
            d.OutputBodyTag=outputBody.Tag.ToString();
            string outputBodyId=RequiredJournalId(outputBody,"sweep output body");
            Dictionary<string,object> definition=new Dictionary<string,object>(StringComparer.Ordinal)
            {
                {"feature_id",plan.FeatureId},{"feature_tag",namedFeature.Tag.ToString()},
                {"feature_type",namedFeature.FeatureType},
                {"swept_feature_id",d.SweptFeatureId},{"swept_feature_tag",feature.Tag.ToString()},
                {"boolean_feature_id",d.BooleanFeatureId},{"boolean_feature_tag",d.BooleanFeatureTag},
                {"sketch_feature_id",RequiredJournalId(plan.Sketch.Feature,"sweep sketch feature")},
                {"path_curve_ids",d.Request.PathCurveIds},{"profile_output",d.Request.ProfileOutput},
                {"orientation_mode",d.Request.OrientationMode},{"requested_twist_deg",d.Request.TwistAngleDeg},
                {"mode",mode},{"target_body_id",d.TargetBodyId},
                {"body_id",outputBodyId},{"output_body_tag",d.OutputBodyTag},
                {"verification_mode","LIGHT_S01"}
            };
            d.DefinitionAfter=definition;d.GeometryAfter=geometry;
            Capture(binding,state);
            SimpleFeatureVerification.RefreshViews(state.WorkPart);
            Dictionary<string,object> result=new Dictionary<string,object>(StringComparer.Ordinal)
            {
                {"kind","create_sweep"},
                {"feature_id",plan.FeatureId},
                {"swept_feature_id",d.SweptFeatureId},
                {"mode",mode},
                {"body_id",outputBodyId},
                {"native_definition",definition},
                {"geometry",geometry},
                {"model_preservation",new Dictionary<string,object>{{"status","LIGHT_VERIFIED_S01"},{"mode",mode},{"verification_mode","LIGHT_S01"}}},
                {"revision_id",binding.RevisionId}
            };
            if(!String.IsNullOrEmpty(d.BooleanFeatureId))
                result["boolean_feature_id"]=d.BooleanFeatureId;
            plan.Execution=M3Execution("APPLIED",binding.RevisionId,result,null,null);return plan.Execution;
        }
        catch(Exception ex)
        {
            V2SweepGeometry.GeometryMismatchException mismatch=ex as V2SweepGeometry.GeometryMismatchException;
            if(mismatch!=null)
            {
                if(plan.ExecutionFailureEvidence==null)
                    plan.ExecutionFailureEvidence=new Dictionary<string,object>(StringComparer.Ordinal);
                plan.ExecutionFailureEvidence["geometry_mismatch"]=new Dictionary<string,object>(StringComparer.Ordinal)
                {
                    {"reason",mismatch.Message},
                    {"details",mismatch.Evidence==null?null:new Dictionary<string,object>(mismatch.Evidence,StringComparer.Ordinal)}
                };
            }
            bool cleanupUnknown=ex is V2SweepGeometry.CleanupException || ex is V2SweepFactory.ReadStateUnknownException ||
                (ex is M2ModelException && ((M2ModelException)ex).Code=="M3_ANALYSIS_STATE_UNKNOWN");
            M3ExecutionResult rolled=RestoreM3State(binding,state,plan,mark,ex);
            SimpleFeatureVerification.RefreshViews(state.WorkPart);
            plan.Execution=cleanupUnknown?M3Execution("UNKNOWN",binding.RevisionId,null,"M3_ANALYSIS_STATE_UNKNOWN","sweep cleanup state could not be proven"):rolled;
            return plan.Execution;
        }
        finally{try{state.Session.DeleteUndoMark(mark,"F21 native sweep transaction");}catch(Exception ex){throw M3AnalysisStateUnknown("sweep transaction mark cleanup failed",ex);}}
    }

    private M3VerificationResult VerifyF21SweepPlan(M2ModelBinding binding,M3PlanSnapshot prepared,M3PlanState plan)
    {
        if(binding==null || prepared==null || plan==null || plan.F21Sweep==null || plan.Execution==null || plan.Execution.State!="APPLIED")
            return M3VerificationFailure(binding==null?null:binding.RevisionId,"fresh sweep verification requires an applied plan");
        BindingState state=RequireState(binding);string reason;
        if(!Object.ReferenceEquals(state,plan.BindingState) || !IsBindingCurrent(binding,out reason))return M3VerificationFailure(binding.RevisionId,"sweep binding changed");
        Capture(binding,state);
        bool revisionCurrent=String.Equals(binding.RevisionId,plan.Execution.RevisionId,StringComparison.Ordinal);
        F21SweepPlanData d=plan.F21Sweep;
        string mode=String.IsNullOrEmpty(d.Mode)?"create":d.Mode;
        Feature feature=FindFeature(state.WorkPart,plan.FeatureId);
        if(feature==null)return M3VerificationFailure(binding.RevisionId,"sweep feature is missing");
        Body outputBody=null;
        object bodyIdObj;
        string bodyId=(d.DefinitionAfter!=null && d.DefinitionAfter.TryGetValue("body_id",out bodyIdObj))?bodyIdObj as string:null;
        if(!String.IsNullOrEmpty(bodyId))
        {
            try { outputBody=FindBody(state.WorkPart,bodyId); }
            catch(M2ModelException ex)
            {
                if(!String.Equals(ex.Code,"BODY_NOT_FOUND",StringComparison.Ordinal)) throw;
            }
        }
        if(outputBody==null)
        {
            Body[] featureBodies=SimpleFeatureVerification.GetFeatureBodies(feature);
            if(featureBodies.Length>0) outputBody=featureBodies[0];
        }
        if(outputBody==null)return M3VerificationFailure(binding.RevisionId,"sweep output body is missing");
        bool outputTagMatches=String.IsNullOrEmpty(d.OutputBodyTag) || String.Equals(outputBody.Tag.ToString(),d.OutputBodyTag,StringComparison.Ordinal);
        bool native=!feature.Tag.Equals(Tag.Null) && outputTagMatches &&
            String.Equals(RequiredJournalId(feature,"sweep feature"),plan.FeatureId,StringComparison.Ordinal);
        if(!String.IsNullOrEmpty(d.BooleanFeatureTag))
            native=native && String.Equals(feature.Tag.ToString(),d.BooleanFeatureTag,StringComparison.Ordinal);
        bool bodiesConsistent=false;
        string bodyError=null;
        Body[] workBodies=state.WorkPart.Bodies.ToArray();
        try
        {
            SimpleFeatureVerification.VerifyBodiesConsistent(new Body[]{outputBody});
            SimpleFeatureVerification.VerifyBodiesConsistent(workBodies);
            bodiesConsistent=true;
        }
        catch(M2ModelException ex)
        {
            bodyError=ex.Message;
        }
        Dictionary<string,object> geometry;
        bool coverage=false;
        if(bodiesConsistent)
        {
            geometry=V2SweepGeometry.VerifyLight(state.WorkPart,outputBody,d.Request.ProfileOutput);
            coverage=geometry!=null && Object.Equals(geometry["status"],"LIGHT_VERIFIED_S01");
        }
        else
        {
            geometry=new Dictionary<string,object>(StringComparer.Ordinal){{"status","MISMATCH"},{"error",bodyError}};
        }
        string resolvedBodyId=RequiredJournalId(outputBody,"sweep output body");
        Dictionary<string,object> definition=d.DefinitionAfter!=null
            ? new Dictionary<string,object>(d.DefinitionAfter,StringComparer.Ordinal)
            : new Dictionary<string,object>(StringComparer.Ordinal);
        definition["body_id"]=resolvedBodyId;
        definition["verification_mode"]="LIGHT_S01";
        bool verified=native && coverage && bodiesConsistent && revisionCurrent;
        Dictionary<string,object> checks=new Dictionary<string,object>(StringComparer.Ordinal)
        {
            {"sweep_definition",VerificationCheck(native?"VERIFIED":"MISMATCH",definition)},
            {"sweep_geometry",VerificationCheck(coverage?"VERIFIED":"MISMATCH",geometry)},
            {"model_preservation",VerificationCheck(bodiesConsistent?"VERIFIED":"MISMATCH",new Dictionary<string,object>{{"verification_mode","LIGHT_S01"},{"mode",mode},{"status",bodiesConsistent?"LIGHT_VERIFIED_S01":"MISMATCH"}})},
            {"body_effect",VerificationCheck(coverage && bodiesConsistent?"VERIFIED":"MISMATCH",new Dictionary<string,object>{{"matches",coverage && bodiesConsistent},{"mode",mode},{"output_body_id",resolvedBodyId},{"output_body_tag",outputBody.Tag.ToString()},{"verification_mode","LIGHT_S01"}})},
            {"geometry",VerificationCheck(coverage?"VERIFIED":"MISMATCH",new Dictionary<string,object>{{"verification_mode","LIGHT_S01"},{"matches_execute",coverage}})},
            {"bodies",VerificationCheck(bodiesConsistent?"VERIFIED":"MISMATCH",new Dictionary<string,object>{{"verification_mode","LIGHT_S01"},{"consistent",bodiesConsistent},{"body_count",workBodies.Length},{"error",bodyError}})},
            {"history",VerificationCheck((native && revisionCurrent)?"VERIFIED":"MISMATCH",new Dictionary<string,object>{{"verification_mode","LIGHT_S01"},{"feature_id",plan.FeatureId},{"feature_exists",native},{"revision_matches_execute",revisionCurrent}})},
            {"support_associations",VerificationCheck(bodiesConsistent?"VERIFIED":"MISMATCH",new Dictionary<string,object>{{"verification_mode","LIGHT_S01"},{"status","SKIPPED_LIGHT_VERIFICATION"}})}
        };
        Dictionary<string,object> verifyResult=new Dictionary<string,object>(StringComparer.Ordinal)
        {
            {"kind","create_sweep"},
            {"feature_id",plan.FeatureId},
            {"swept_feature_id",d.SweptFeatureId},
            {"mode",mode},
            {"body_id",resolvedBodyId},
            {"native_definition",definition},
            {"geometry",geometry}
        };
        if(!String.IsNullOrEmpty(d.BooleanFeatureId))
            verifyResult["boolean_feature_id"]=d.BooleanFeatureId;
        return new M3VerificationResult{Verified=verified,RevisionId=binding.RevisionId,Checks=checks,
            Result=verifyResult,
            ErrorCode=verified?null:"PART_VERIFICATION_FAILED",ErrorMessage=verified?null:"Fresh sweep light verification failed."};
    }
}
