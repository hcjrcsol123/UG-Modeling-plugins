#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

using Map = System.Collections.Generic.Dictionary<string, object>;
using Read = Ug11P2ReadSupport;
using Profiles = Ug11ExtrudeSupport;

namespace M2NxBridge
{
    internal sealed class Ug11SweepState
    {
        internal M2ModelBinding Binding;
        internal bool Consumed;
        internal M3SweepRequest Request;
        internal Curve[] Path;
        internal double[][] Points;
        internal string ProfileFingerprint, ExpressionsAfter;
        internal Map Booleans, PriorDefinitions, SketchDatumDefinitions, DefinitionAfter, GeometryAfter;
        internal List<object> SupportBefore;
        internal HashSet<Tag> FeatureTagsBefore, PointTagsBefore, DirectionTagsBefore, AxisTagsBefore, ExpressionTagsBefore;
        internal Ug11ThreadBaseline Threads;
        internal Ug11GrooveBaseline Grooves;
    }

    internal static partial class Ug11SweepSupport
    {
        private const double F21Tol = 1.0e-6;
        private const double F21TangentTol = 1.0e-7;
        private static double[] F21Point(Point3d p) { return new double[] { p.X, p.Y, p.Z }; }
        private static double F21Distance(double[] a, double[] b)
        { double x=a[0]-b[0],y=a[1]-b[1],z=a[2]-b[2]; return Math.Sqrt(x*x+y*y+z*z); }
        private static double F21Dot(double[] a,double[] b) { return a[0]*b[0]+a[1]*b[1]+a[2]*b[2]; }
        private static double[] F21Unit(double[] a)
        {
            double n=Math.Sqrt(F21Dot(a,a));
            if(!Read.IsFinite(n) || n<=1.0e-12) throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","path tangent is degenerate");
            return new double[]{a[0]/n,a[1]/n,a[2]/n};
        }
        internal static bool F21InPart(Part part,NXObject item)
        { return item!=null && !item.IsOccurrence && item.OwningPart!=null && item.OwningPart.Tag.Equals(part.Tag); }

        private static void F21Ends(Curve curve,out double[][] ends,out double[][] tangents)
        {
            UFSession uf=UFSession.GetUFSession(); IntPtr ev=IntPtr.Zero;
            try
            {
                uf.Eval.Initialize2(curve.Tag,out ev);
                if(ev==IntPtr.Zero) throw new InvalidOperationException("path evaluator unavailable");
                double[] limits=new double[2]; uf.Eval.AskLimits(ev,limits);
                if(!Read.IsFinite(limits[0]) || !Read.IsFinite(limits[1]) || limits[0]>=limits[1]) throw new InvalidOperationException("invalid path domain");
                ends=new double[2][]; tangents=new double[2][];
                for(int i=0;i<2;i++)
                {
                    double[] p=new double[3],d=new double[3]; uf.Eval.Evaluate(ev,1,limits[i],p,d);
                    for(int j=0;j<3;j++) if(!Read.IsFinite(p[j]) || !Read.IsFinite(d[j])) throw new InvalidOperationException("nonfinite path geometry");
                    ends[i]=p; tangents[i]=F21Unit(d);
                }
                if(F21Distance(ends[0],ends[1])<=F21Tol) throw new M2ModelException("UNSUPPORTED_SWEEP_PATH", "closed or degenerate path element");
            }
            finally
            {
                if(ev!=IntPtr.Zero) try { uf.Eval.Free(ev); }
                catch(Exception ex) { throw Profiles.AnalysisStateUnknown("sweep path evaluator cleanup failed",ex); }
            }
        }

        internal static void F21Path(Part part,Sketch sketch,string[] ids,out Curve[] path,out double[][] points,out double[] firstTangent)
        {
            HashSet<string> sketchTags=new HashSet<string>(StringComparer.Ordinal);
            foreach(Sketch s in part.Sketches.ToArray())
            {
                if(s==null) throw new M2ModelException("MODEL_READ_FAILED","sketch inventory unavailable");
                NXObject[] geometry=s.GetAllGeometry(); if(geometry==null) throw new M2ModelException("MODEL_READ_FAILED","sketch geometry unavailable");
                foreach(NXObject obj in geometry) if(obj!=null) sketchTags.Add(obj.Tag.ToString());
            }
            Dictionary<string,Curve> available=new Dictionary<string,Curve>(StringComparer.Ordinal);
            foreach(Curve c in part.Curves.ToArray())
            {
                if(c==null || sketchTags.Contains(c.Tag.ToString()) ||
                    c.HasUserAttribute("M7_NATIVE_THREAD_KEY", NXObject.AttributeType.String, -1) ||
                    c.HasUserAttribute("M7_NATIVE_GROOVE_KEY", NXObject.AttributeType.String, -1)) continue;
                string id=Read.RequiredJournalId(c,"path curve");
                if(available.ContainsKey(id)) throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","ambiguous curve identifier");
                available.Add(id,c);
            }
            path=new Curve[ids.Length]; double[][][] ends=new double[ids.Length][][],tangents=new double[ids.Length][][];
            HashSet<string> seen=new HashSet<string>(StringComparer.Ordinal);
            for(int i=0;i<ids.Length;i++)
            {
                Curve c;
                if(String.IsNullOrWhiteSpace(ids[i]) || ids[i].Length>4096 || !seen.Add(ids[i]) || !available.TryGetValue(ids[i],out c) ||
                    !F21InPart(part,c) || (!(c is Line) && !(c is Arc)))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","path requires unique work-part non-sketch Line or Arc IDs");
                path[i]=c; F21Ends(c,out ends[i],out tangents[i]);
            }
            points=new double[ids.Length+1][]; points[0]=F21Point(sketch.Origin);
            firstTangent=null; double[] lastTangent=null;
            for(int i=0;i<path.Length;i++)
            {
                int match=-1,matchEnd=-1,count=0;
                for(int j=i;j<path.Length;j++) for(int k=0;k<2;k++)
                    if(F21Distance(points[i],ends[j][k])<=F21Tol) {match=j;matchEnd=k;count++;}
                if(count!=1 || match!=i) throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","ordered path must connect uniquely from sketch origin within 1e-6 mm");
                double sign=matchEnd==0?1.0:-1.0;
                double[] start=new double[]{sign*tangents[i][matchEnd][0],sign*tangents[i][matchEnd][1],sign*tangents[i][matchEnd][2]};
                double[] end=new double[]{sign*tangents[i][1-matchEnd][0],sign*tangents[i][1-matchEnd][1],sign*tangents[i][1-matchEnd][2]};
                if(lastTangent!=null && F21Distance(lastTangent,start)>F21TangentTol)
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","path elements must be tangent-continuous");
                if(firstTangent==null) firstTangent=start;
                lastTangent=end; points[i+1]=ends[i][1-matchEnd];
                for(int k=0;k<=i;k++) if(F21Distance(points[i+1],points[k])<=F21Tol)
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","closed or self-connected path is unsupported");
            }
            // Only consecutive elements may meet, and only at their shared endpoint.
            UFSession uf = UFSession.GetUFSession();
            for (int i = 0; i < path.Length; i++)
            for (int j = i + 1; j < path.Length; j++)
            {
                int count;
                double[] hits;
                uf.Modl.IntersectCurveToCurve(path[i].Tag, path[j].Tag, out count, out hits);
                if (count < 0 || (count > 0 && (hits == null || hits.Length < 5 * count)))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PATH", "path intersections unavailable");
                for (int k = 0; k < count * 5; k += 5)
                    if (j != i + 1 || !(F21Distance(new[] { hits[k], hits[k+1], hits[k+2] }, points[j]) <= F21Tol))
                        throw new M2ModelException("UNSUPPORTED_SWEEP_PATH", "path intersects itself");
            }
        }

        private static int F21Vertex(List<double[]> vertices,double[] p)
        {
            int found=-1;
            for(int i=0;i<vertices.Count;i++) if(F21Distance(vertices[i],p)<=F21Tol)
            { if(found>=0) throw new M2ModelException("UNSUPPORTED_PROFILE","ambiguous profile vertex"); found=i; }
            if(found>=0)return found; vertices.Add(p); return vertices.Count-1;
        }

        internal static void F21Profile(Part part,Sketch sketch,string output,double[] start,double[] tangent)
        {
            NXObject[] geometry=sketch.GetAllGeometry(); if(geometry==null) throw new M2ModelException("UNSUPPORTED_PROFILE","sketch geometry unavailable");
            List<double[]> vertices=new List<double[]>(); List<int[]> segments=new List<int[]>(); UFSession uf=UFSession.GetUFSession();
            foreach(NXObject item in geometry)
            {
                Curve curve=item as Curve; if(curve==null) throw new M2ModelException("UNSUPPORTED_PROFILE","sketch contains non-curve geometry");
                UFSket.ReferenceStatus status; uf.Sket.AskReferenceStatus(sketch.Tag,curve.Tag,out status);
                if(status==UFSket.ReferenceStatus.Reference)continue;
                Line line=curve as Line;
                if(status!=UFSket.ReferenceStatus.Active || line==null || !F21InPart(part,line))
                    throw new M2ModelException("UNSUPPORTED_PROFILE","only active same-part Line profile geometry is supported");
                int a=F21Vertex(vertices,F21Point(line.StartPoint)),b=F21Vertex(vertices,F21Point(line.EndPoint));
                if(a==b) throw new M2ModelException("UNSUPPORTED_PROFILE","degenerate profile line");
                foreach(int[] s in segments) if((s[0]==a && s[1]==b)||(s[0]==b && s[1]==a))
                    throw new M2ModelException("UNSUPPORTED_PROFILE","duplicate profile line");
                segments.Add(new int[]{a,b});
            }
            int n=vertices.Count,m=segments.Count;
            if(m==0 || n>256 || (output=="solid" && (n<3 || m!=n)) || (output=="sheet" && m!=n-1 && !(n>=3 && m==n)))
                throw new M2ModelException("UNSUPPORTED_PROFILE","solid requires one closed polygon; sheet requires one open or closed line chain");
            int[] degree=new int[n]; foreach(int[] s in segments){degree[s[0]]++;degree[s[1]]++;}
            int endpoints=0; foreach(int d in degree) {if(d==1)endpoints++;else if(d!=2)throw new M2ModelException("UNSUPPORTED_PROFILE","profile branches");}
            if(endpoints!=(m==n?0:2))throw new M2ModelException("UNSUPPORTED_PROFILE","profile connectivity is invalid");
            bool[] reached=new bool[n];reached[0]=true;
            for(int pass=0;pass<n;pass++)foreach(int[] s in segments)if(reached[s[0]]||reached[s[1]]){reached[s[0]]=true;reached[s[1]]=true;}
            int anchors=0; foreach(bool ok in reached)if(!ok)throw new M2ModelException("UNSUPPORTED_PROFILE","profile must be connected");
            foreach(double[] v in vertices)
            {
                if(F21Distance(v,start)<=F21Tol)anchors++;
                double[] offset=new double[]{v[0]-start[0],v[1]-start[1],v[2]-start[2]};
                if(Math.Abs(F21Dot(offset,tangent))>F21Tol)throw new M2ModelException("UNSUPPORTED_PROFILE","profile plane must be normal to the initial path tangent");
            }
            if(anchors!=1)throw new M2ModelException("UNSUPPORTED_PROFILE","path origin must match one profile vertex");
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
            if(value==null || value.Length!=3 || !Read.IsFinite(value[0]) || !Read.IsFinite(value[1]) || !Read.IsFinite(value[2]))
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

        private static Map F21DatumLeaf(Part part,NXObject item)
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
                return new Map{{"kind","Direction"},{"tag",item.Tag.ToString()},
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
                if(!Read.IsFinite(scalar.Value) || !Read.IsFinite(nativeValue) || dimension!="None" ||
                   Math.Abs(nativeValue-1)>1e-9 || Math.Abs(nativeValue-scalar.Value)>1e-9 || !String.IsNullOrEmpty(scalar.MeasurementName))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","source scalar must be an unmeasured unit constant");
                return new Map{{"kind","Scalar"},{"tag",item.Tag.ToString()},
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
                return new Map{{"kind","Plane"},{"tag",item.Tag.ToString()},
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
                return new Map{{"kind","Point"},{"tag",item.Tag.ToString()},
                    {"is_so",isSo},{"is_subclass",isSubclass},{"native_type",nativeType},{"native_subtype",nativeSubtype},
                    {"coordinates",coordinates},{"is_reference",point.IsReference},{"update",F21EnumText(point.Update,"point update")}};
            }
            throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source type is not supported");
        }

        private static Map ReadSketchDatum(Part part, DatumCsys datum, Sketch sketch)
        {
            Plane sourcePlane = null;
            // UG11 exposes the datum dependency graph through UFModl and UFSo.
            if(!F21InPart(part,datum) || !F21InPart(part,sketch) || sketch.Feature==null || !F21InPart(part,sketch.Feature))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum or sketch is not native to the work part");
            Feature[] parents=datum.GetParents(),children=datum.GetChildren(),sketchParents=sketch.Feature.GetParents();
            if(parents==null || parents.Length!=0 || children==null || children.Length!=1 || children[0]==null ||
               !children[0].Tag.Equals(sketch.Feature.Tag) || sketchParents==null || sketchParents.Length!=1 ||
               sketchParents[0]==null || !sketchParents[0].Tag.Equals(datum.Tag))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum is not the unique parent of one sketch feature");
            Expression[] expressions=datum.GetExpressions(); NXObject[] entities=datum.GetEntities();
            if(expressions==null || expressions.Length!=0 || entities==null || entities.Length!=8 || !datum.IsInternal)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum expressions or entities are not a fixed closed definition");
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
            // only the CSYS, Xform and the Xform's fixed smart source objects
            // (UG11 11.0.0.33 emits 1 Point source; NX2506 emits 4 fixed sources).
            List<NXObject> sources=F21QueryDatumParents(part,xformTag,false);
            if(sources.Count!=1 && sources.Count!=4)throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum transform must have one UG11 point source or four fixed sources");
            HashSet<string> sourceTags=new HashSet<string>(StringComparer.Ordinal),kinds=new HashSet<string>(StringComparer.Ordinal);
            Map sourceDefinitions=new Map(StringComparer.Ordinal);
            Direction sourceDirection=null;NXOpen.Point sourcePoint=null;
            foreach(NXObject source in sources)
            {
                string sourceTag=source.Tag.ToString();
                if(tags.Contains(sourceTag) || !sourceTags.Add(sourceTag))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source identity is ambiguous");
                Map sourceDefinition=F21DatumLeaf(part,source);
                if(!kinds.Add((string)sourceDefinition["kind"]))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum source types are not unique");
                if(sourceDefinition["kind"].Equals("Plane"))sourcePlane=source as Plane;
                if(sourceDefinition["kind"].Equals("Direction"))sourceDirection=source as Direction;
                if(sourceDefinition["kind"].Equals("Point"))sourcePoint=source as NXOpen.Point;
                sourceDefinitions.Add(sourceTag,sourceDefinition);
            }
            bool ug11SinglePointSource = sources.Count == 1;
            if(ug11SinglePointSource)
            {
                if(sourcePoint==null || !kinds.SetEquals(new string[]{"Point"}))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum transform source types are not supported");
                if(!F21DatumParents(part,xformTag,sourceTags,true).SetEquals(sourceTags) ||
                   !F21DatumParents(part,csysTag,sourceTags,false).SetEquals(sourceTags) ||
                   !F21DatumParents(part,csysTag,sourceTags,true).SetEquals(sourceTags))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum coordinate system parent closure is incomplete");
            }
            else
            {
                if(sourcePlane==null || sourceDirection==null || sourcePoint==null || !kinds.SetEquals(new string[]{"Direction","Scalar","Plane","Point"}))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum transform source types are not supported");
                HashSet<string> csysDirect=new HashSet<string>(new string[]{xformTag.ToString()},StringComparer.Ordinal);
                if(!F21DatumParents(part,csysTag,csysDirect,false).SetEquals(csysDirect) ||
                   !F21DatumParents(part,xformTag,sourceTags,true).SetEquals(sourceTags))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum transform parent graph differs from its fixed sources");
                HashSet<string> csysRecursive=new HashSet<string>(sourceTags,StringComparer.Ordinal);csysRecursive.Add(xformTag.ToString());
                if(!F21DatumParents(part,csysTag,csysRecursive,true).SetEquals(csysRecursive))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum coordinate system parent closure is incomplete");
            }
            NXObject attached=sketch.AttachPlane as NXObject;
            if(!F21InPart(part,attached) || !attached.Tag.Equals(planeTags[0]))
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","sketch is not attached to this datum's XY plane");
            double[] origin=new double[3],matrix=new double[16],x=new double[3],y=new double[3],z=new double[3];double scale;
            uf.So.AskPointOfXform(xformTag,origin);uf.So.AskMatrixOfXform(xformTag,matrix);uf.So.AskScaleOfXform(xformTag,out scale);
            uf.So.AskXDirectionOfXform(xformTag,x);uf.So.AskYDirectionOfXform(xformTag,y);uf.So.AskZDirectionOfXform(xformTag,z);
            F21DatumVector(origin,"datum origin");F21DatumVector(x,"datum x");F21DatumVector(y,"datum y");F21DatumVector(z,"datum z");
            foreach(double value in matrix)if(!Read.IsFinite(value))throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum matrix is not finite");
            double[] matrixRotation=new double[9],matrixTranslation=new double[3];double matrixScale;
            uf.Mtx4.AskRotation(matrix,matrixRotation);uf.Mtx4.AskTranslation(matrix,matrixTranslation);uf.Mtx4.AskScale(matrix,out matrixScale);
            F21DatumVector(matrixTranslation,"datum matrix translation");
            foreach(double value in matrixRotation)if(!Read.IsFinite(value))throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum matrix rotation is not finite");
            if(!Read.IsFinite(scale) || Math.Abs(scale-1)>1e-9 || Math.Abs(F21Dot(x,x)-1)>1e-9 || Math.Abs(F21Dot(y,y)-1)>1e-9 ||
               Math.Abs(F21Dot(z,z)-1)>1e-9 || Math.Abs(F21Dot(x,y))>1e-9 || Math.Abs(F21Dot(x,z))>1e-9 ||
               Math.Abs(F21Dot(y,z))>1e-9 || F21Distance(F21Cross(x,y),z)>1e-9 || !Read.IsFinite(matrixScale) ||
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
            double[] sourcePointOrigin=F21Point(sourcePoint.Coordinates);
            F21DatumVector(sourcePointOrigin,"source point origin");
            if(F21Distance(sourcePointOrigin,origin)>F21Tol)
                throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum sources do not match the native coordinate frame");
            if(!ug11SinglePointSource)
            {
                double[] sourcePlaneOrigin=F21Point(sourcePlane.Origin),sourcePlaneNormal=F21Vector(sourcePlane.Normal);
                double[] sourceDirectionOrigin=F21Point(sourceDirection.Origin),sourceDirectionVector=F21Vector(sourceDirection.Vector);
                F21DatumVector(sourcePlaneOrigin,"source plane origin");F21DatumVector(sourcePlaneNormal,"source plane normal");
                F21DatumVector(sourceDirectionOrigin,"source direction origin");F21DatumVector(sourceDirectionVector,"source direction vector");
                if(F21Distance(sourcePlaneOrigin,origin)>F21Tol || F21Distance(sourcePlaneNormal,z)>1e-9 ||
                   F21Distance(sourceDirectionOrigin,origin)>F21Tol || F21Distance(sourceDirectionVector,x)>1e-9)
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum sources do not match the native coordinate frame");
            }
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
            return new Map{{"feature_id",Read.RequiredJournalId(datum,"sketch datum")},{"feature_tag",datum.Tag.ToString()},
                {"sketch_id",Read.RequiredJournalId(sketch,"sketch")},{"sketch_feature_tag",sketch.Feature.Tag.ToString()},
                {"csys_tag",csysTag.ToString()},{"xform_tag",xformTag.ToString()},{"origin_tag",originTag.ToString()},
                {"origin",origin},{"x",x},{"y",y},{"z",z},{"matrix",matrix},{"scale",scale},{"components",components},
                {"sources",sourceDefinitions},{"source_plane_tag",sourcePlane==null?null:sourcePlane.Tag.ToString()},{"attach_plane_tag",attached.Tag.ToString()}};
        }

        internal static Map F21CaptureSketchDatums(Part part)
        {
        
            Dictionary<string,Sketch> sketches=new Dictionary<string,Sketch>(StringComparer.Ordinal);
            foreach(Sketch sketch in part.Sketches.ToArray())
            {
                if(!F21InPart(part,sketch) || sketch.Feature==null || !F21InPart(part,sketch.Feature) ||
                   sketches.ContainsKey(sketch.Feature.Tag.ToString()))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","sketch feature mapping is not unique and native");
                sketches.Add(sketch.Feature.Tag.ToString(),sketch);
            }
            Map result=new Map(StringComparer.Ordinal);
            HashSet<string> usedSketches=new HashSet<string>(StringComparer.Ordinal);
            foreach(Feature feature in part.Features)
            {
                DatumCsys datum=feature as DatumCsys;if(datum==null)continue;
                Feature[] children=datum.GetChildren();Sketch sketch;
                if(children==null || children.Length!=1 || children[0]==null || !sketches.TryGetValue(children[0].Tag.ToString(),out sketch))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", "unsupported datum coordinate system");
                if(!usedSketches.Add(children[0].Tag.ToString()))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","multiple datum features claim one sketch");
                string id=Read.RequiredJournalId(datum,"sketch datum");
                if(result.ContainsKey(id))throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION","datum feature identity is ambiguous");
                result.Add(id,ReadSketchDatum(part,datum,sketch));
            }
            return result;
        }

        internal static string Inventory(Part part)
        {
            var tags = new List<string>();
            foreach (Tag tag in Read.SnapshotPartObjectTags(part, UFSession.GetUFSession()))
                tags.Add(tag.ToString());
            tags.Sort(StringComparer.Ordinal);
            return M2Json.CanonicalText(new object[] { tags, Read.BuildExpressions(part),
                Ug11NativeInventory.Features(part), Read.CapturePartCurvesSignature(part, null) });
        }

        internal static T Audit<T>(Part part, Func<T> read)
        {
            UFSession uf = UFSession.GetUFSession();
            bool dirty = uf.Part.IsModified(part.Tag);
            string before = Inventory(part);
            try { return read(); }
            finally
            {
                try
                {
                    if (before != Inventory(part) || dirty != uf.Part.IsModified(part.Tag))
                        throw new InvalidOperationException("Sweep read changed model state.");
                }
                catch (Exception ex) { throw Profiles.AnalysisStateUnknown("Sweep read restoration unconfirmed", ex); }
            }
        }

        internal static Map CaptureSweepDefinitions(Part part, string excludedFeatureId)
        {
            Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (Feature feature in part.Features.GetFeatures())
            {
                if (feature == null) throw new M2ModelException("MODEL_READ_FAILED", "null feature in Swept inventory");
                if (Ug11P2ReadSupport.IsHelicalThreadFeature(feature) ||
                    (!(feature is Swept) && !String.Equals(feature.FeatureType, "SKIN", StringComparison.OrdinalIgnoreCase)) ||
                    (excludedFeatureId != null && feature.JournalIdentifier == excludedFeatureId)) continue;
                Swept swept = feature as Swept;
                if (swept == null) throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", "SKIN feature is not a readable native Swept");
                string id = swept.JournalIdentifier;
                if (String.IsNullOrEmpty(id) || result.ContainsKey(id))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", "Swept identity is missing or ambiguous");
                try
                {
                    result.Add(id, V2SweepFactory.ReadDiscoveredIsolated(Session.GetSession(), part, swept,
                        delegate { return Inventory(part); }));
                }
                catch (V2SweepFactory.ReadStateUnknownException ex)
                { throw Profiles.AnalysisStateUnknown("Swept reader could not prove state restoration", ex); }
                catch (Exception ex)
                { throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", "existing Swept definition could not be read (" + ex.GetType().Name + ")"); }
            }
            return result;
        }

        // Compare geometry and control values only. Journal IDs label the mapping.
        private static bool Equivalent(object left, object right)
        {
            Map a = left as Map, b = right as Map;
            if (a != null && b != null)
            {
                if (a.Count != b.Count) return false;
                foreach (var field in a)
                    if (!b.ContainsKey(field.Key) || !Equivalent(field.Value, b[field.Key])) return false;
                return true;
            }
            var x = left as System.Collections.IList;
            var y = right as System.Collections.IList;
            if (x != null && y != null)
            {
                if (x.Count != y.Count) return false;
                for (int i = 0; i < x.Count; i++)
                    if (!Equivalent(x[i], y[i])) return false;
                return true;
            }
            return left is double && right is double
                ? Read.NearlyEqual((double)left, (double)right) : Object.Equals(left, right);
        }

        internal static Dictionary<string, object> CapturePersistentSweeps(Part part)
        {
            Map definitions = CaptureSweepDefinitions(part, null);
            if (definitions.Count == 0) return definitions;
            return Audit(part, delegate { return PersistentDefinitions(part, definitions); });
        }

        private static Map PersistentDefinitions(Part part, Map definitions)
        {
            var result = new Map(StringComparer.Ordinal);
            try { F21SweepDefinitionComparison.Normalize(definitions); }
            catch (F21SweepDefinitionComparison.UnsupportedDefinitionException ex)
            { throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept Section identity cannot be established for SaveCopy: " + ex.Message); }
            var curves = new Map(StringComparer.Ordinal);
            foreach (Map row in Read.BuildSpatialCurves(part, false))
            {
                if (!Object.Equals(row["native_type"], "Line") && !Object.Equals(row["native_type"], "Arc")) continue;
                string id = (string)row["journal_id"];
                row.Remove("journal_id");
                row.Remove("v3_persistent_id");
                foreach (object other in curves.Values)
                    if (Equivalent(other, row))
                        throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept guide geometry is ambiguous");
                curves.Add(id, row);
            }
            Dictionary<string, int> profileCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (Sketch sketch in part.Sketches.ToArray())
            {
                Map analysis;
                try { analysis = V2SketchProfileAnalyzer.AnalyzeF12WholeSketchSection(part, sketch); }
                catch (V2SketchProfileAnalyzer.SectionCleanupException ex)
                { throw Profiles.AnalysisStateUnknown("Swept persistence profile analysis cleanup failed", ex); }
                if (!Profiles.IsWholeSketchSectionVerified(analysis))
                    throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "a Sketch cannot be uniquely compared with the Swept profile");
                string fingerprint = (string)analysis["input_geometry_domain_fingerprint"];
                int count; profileCounts.TryGetValue(fingerprint, out count); profileCounts[fingerprint] = count + 1;
            }
            foreach (KeyValuePair<string, object> entry in definitions)
            {
                Map row = entry.Value as Map;
                Map section = row == null ? null : row["section_evidence"] as Map;
                Map guide = row == null ? null : row["guide_evidence"] as Map;
                string fingerprint = section == null ? null : section["input_geometry_domain_fingerprint"] as string;
                int profileCount;
                if (String.IsNullOrEmpty(fingerprint) || !profileCounts.TryGetValue(fingerprint, out profileCount) || profileCount != 1 || guide == null)
                    throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept source Sketch is geometrically ambiguous");
                string[] ids = row["path_curve_ids"] as string[];
                if (ids == null || ids.Length == 0) throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept path identity is unavailable");
                List<object> path = new List<object>();
                Curve[] nativePath = new Curve[ids.Length];
                int pathIndex = 0;
                foreach (string id in ids)
                {
                    object geometry;
                    if (!curves.TryGetValue(id, out geometry)) throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept path is not a uniquely identified independent curve");
                    path.Add(geometry);
                    foreach (Curve curve in part.Curves.ToArray()) if (curve != null && String.Equals(curve.JournalIdentifier, id, StringComparison.Ordinal))
                    { if (nativePath[pathIndex] != null) throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept path id is ambiguous"); nativePath[pathIndex] = curve; }
                    if (nativePath[pathIndex] == null) throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept path curve is missing");
                    pathIndex++;
                }
                List<object> starts = new List<object>(), ends = new List<object>();
                double[][] nativeStarts = guide["element_start_points_mm"] as double[][], nativeEnds = guide["element_end_points_mm"] as double[][];
                if (nativeStarts == null || nativeEnds == null || nativeStarts.Length != ids.Length || nativeEnds.Length != ids.Length)
                    throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept directed path evidence is incomplete");
                for (int i = 0; i < ids.Length; i++) { starts.Add(Read.NumberList(nativeStarts[i])); ends.Add(Read.NumberList(nativeEnds[i])); }
                double[][] directed = new double[ids.Length + 1][];
                for (int i = 0; i < ids.Length; i++) directed[i] = nativeStarts[i];
                directed[ids.Length] = nativeEnds[ids.Length - 1];
                Sketch sourceSketch = null;
                foreach (Sketch candidate in part.Sketches.ToArray())
                    if (candidate != null && candidate.Feature != null && String.Equals(candidate.Feature.JournalIdentifier, row["sketch_feature_id"] as string, StringComparison.Ordinal))
                    { if (sourceSketch != null) throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept Sketch feature is ambiguous"); sourceSketch = candidate; }
                Body output = Read.FindBody(part, row["body_id"] as string);
                if (sourceSketch == null || output == null) throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "Swept source Sketch or output body is unavailable");
                Map geometryEvidence;
                try
                {
                    geometryEvidence = V2SweepGeometry.Verify(part, sourceSketch, nativePath, directed,
                        (string)row["orientation_mode"], Convert.ToDouble(row["requested_twist_deg"], CultureInfo.InvariantCulture), (string)row["profile_output"], output);
                    if (geometryEvidence == null || !Object.Equals(geometryEvidence["status"], "SAMPLED_GEOMETRY_AND_TOPOLOGY_MATCH"))
                        throw new InvalidOperationException("Swept sampled geometry did not verify");
                }
                catch (V2SweepGeometry.CleanupException ex) { throw Profiles.AnalysisStateUnknown("Swept persistence geometry cleanup failed", ex); }
                catch (Exception ex) { throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", "Swept output geometry could not be verified (" + ex.GetType().Name + ")"); }
                Map signature = new Map {
                    { "profile_domain", fingerprint }, { "path", path }, { "start", starts }, { "end", ends },
                    { "profile_output", row["profile_output"] }, { "orientation_mode", row["orientation_mode"] },
                    { "native_law_type", row["native_law_type"] }, { "native_end_deg", row["native_end_deg"] },
                    { "alignment_type", row["alignment_type"] }, { "scaling_option", row["scaling_option"] },
                    { "scale_factor", row["scale_factor"] }, { "section_location", row["section_location"] },
                    { "interpolation_option", row["interpolation_option"] }, { "g0_tolerance", row["g0_tolerance"] },
                    { "g1_tolerance", row["g1_tolerance"] }, { "preserve_shape", row["preserve_shape"] },
                    { "preserve_guide_shape", row["preserve_guide_shape"] }
                };
                foreach (Map existing in result.Values)
                    if (Equivalent(existing["signature"], signature))
                        throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE", "multiple Swept definitions are geometrically indistinguishable");
                result.Add(entry.Key, new Map { { "signature", signature }, { "sampled_output_geometry", geometryEvidence } });
            }
            return result;
        }

        internal static bool PersistentSweepsMatch(Dictionary<string, object> before, Dictionary<string, object> after, out List<object> identityMappings, out string reason)
        {
            identityMappings = new List<object>();
            reason = null;
            if (before.Count != after.Count) { reason = "Swept feature count changed"; return false; }
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in before)
            {
                int count = 0;
                string match = null;
                foreach (var target in after)
                    if (!used.Contains(target.Key) && Equivalent(((Map)source.Value)["signature"], ((Map)target.Value)["signature"]))
                    {
                        match = target.Key;
                        count++;
                    }
                var mapping = new Map { { "before_id", source.Key } };
                identityMappings.Add(mapping);
                if (count == 1)
                {
                    used.Add(match);
                    mapping["after_id"] = match;
                }
                else
                {
                    mapping["matching_after_count"] = count;
                    reason = "Swept source or controls changed or are ambiguous after reopen";
                }
            }
            return reason == null;
        }
    }
}
#endif
