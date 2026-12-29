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
        internal string Mode;
        internal Body TargetBody;
        internal string TargetBodyId, TargetBodyTag;
        internal Swept SweptFeature;
        internal string SweptFeatureId;
        internal Feature BooleanFeature;
        internal string BooleanFeatureId;
        internal string OutputBodyId, OutputBodyTag;
        internal Curve[] Path;
        internal double[][] Points;
        internal string ExpressionsAfter;
        internal Map DefinitionAfter, GeometryAfter;
        internal List<object> SupportBefore;
        internal HashSet<Tag> FeatureTagsBefore;
    }

    internal static partial class Ug11SweepSupport
    {
        private const double F21Tol = 1.0e-6;
        private const double F21ChainTol = 1.0e-2;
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
                if(F21Distance(ends[0],ends[1])<=F21Tol)
                {
                    double length=curve.GetLength();
                    if(!Read.IsFinite(length) || length<=F21Tol)
                        throw new M2ModelException("UNSUPPORTED_SWEEP_PATH", "degenerate path element");
                }
            }
            finally
            {
                if(ev!=IntPtr.Zero) try { uf.Eval.Free(ev); }
                catch(Exception ex) { throw Profiles.AnalysisStateUnknown("sweep path evaluator cleanup failed",ex); }
            }
        }

        private static bool IsAllowedSweepCurve(Curve c)
        {
            return c is Line || c is Arc || c is Ellipse || c is Spline;
        }

        private static bool IsAllowedSweepCurveTypeName(string typeName)
        {
            return String.Equals(typeName, "Line", StringComparison.Ordinal) ||
                String.Equals(typeName, "Arc", StringComparison.Ordinal) ||
                String.Equals(typeName, "Ellipse", StringComparison.Ordinal) ||
                String.Equals(typeName, "Spline", StringComparison.Ordinal);
        }

        internal static void F21Path(Part part,Sketch sketch,string[] ids,out Curve[] path,out double[][] points,out double[] firstTangent)
        {
            HashSet<string> sectionSketchTags=new HashSet<string>(StringComparer.Ordinal);
            NXObject[] sectionGeometry=sketch.GetAllGeometry();
            if(sectionGeometry==null) throw new M2ModelException("MODEL_READ_FAILED","sketch geometry unavailable");
            foreach(NXObject obj in sectionGeometry) if(obj!=null) sectionSketchTags.Add(obj.Tag.ToString());

            List<Curve> candidates=new List<Curve>();
            Curve[] partCurves=part.Curves.ToArray();
            if(partCurves!=null) candidates.AddRange(partCurves);
            foreach(Sketch s in part.Sketches.ToArray())
            {
                if(s==null) throw new M2ModelException("MODEL_READ_FAILED","sketch inventory unavailable");
                if(s.Tag.Equals(sketch.Tag)) continue;
                NXObject[] geometry=s.GetAllGeometry();
                if(geometry==null) throw new M2ModelException("MODEL_READ_FAILED","sketch geometry unavailable");
                foreach(NXObject obj in geometry)
                {
                    Curve otherCurve=obj as Curve;
                    if(otherCurve!=null) candidates.Add(otherCurve);
                }
            }

            Dictionary<string,Curve> available=new Dictionary<string,Curve>(StringComparer.Ordinal);
            HashSet<Tag> seenCurveTags=new HashSet<Tag>();
            foreach(Curve c in candidates)
            {
                if(c==null || !seenCurveTags.Add(c.Tag) || sectionSketchTags.Contains(c.Tag.ToString()) ||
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
                    !F21InPart(part,c) || !IsAllowedSweepCurve(c))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","path requires unique work-part Line, Arc, Ellipse or Spline IDs not in the section sketch");
                path[i]=c; F21Ends(c,out ends[i],out tangents[i]);
            }

            double[] sketchOrigin=F21Point(sketch.Origin);
            points=new double[ids.Length+1][];
            if(path.Length==1)
            {
                points[0]=ends[0][0];
                points[1]=ends[0][1];
                firstTangent=tangents[0][0];
                return;
            }
            int startEnd=0;
            {
                double d00=F21Distance(ends[0][0],ends[1][0]);
                double d01=F21Distance(ends[0][0],ends[1][1]);
                double d10=F21Distance(ends[0][1],ends[1][0]);
                double d11=F21Distance(ends[0][1],ends[1][1]);
                double bestFrom0=Math.Min(d00,d01);
                double bestFrom1=Math.Min(d10,d11);
                if(bestFrom0<=F21ChainTol && bestFrom1<=F21ChainTol)
                {
                    double o0=F21Distance(sketchOrigin,ends[0][0]);
                    double o1=F21Distance(sketchOrigin,ends[0][1]);
                    startEnd=o0<=o1?0:1;
                }
                else
                {
                    // Start from the end of path[0] that does NOT attach to path[1].
                    startEnd=bestFrom1<=bestFrom0?0:1;
                }
            }
            points[0]=ends[0][startEnd];
            points[1]=ends[0][1-startEnd];
            double sign0=startEnd==0?1.0:-1.0;
            firstTangent=new double[]{sign0*tangents[0][startEnd][0],sign0*tangents[0][startEnd][1],sign0*tangents[0][startEnd][2]};
            for(int i=1;i<path.Length;i++)
            {
                double d0=F21Distance(points[i],ends[i][0]);
                double d1=F21Distance(points[i],ends[i][1]);
                int matchEnd=d0<=d1?0:1;
                double gap=matchEnd==0?d0:d1;
                if(gap>F21ChainTol)
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PATH","ordered path elements must connect within 0.01 mm");
                points[i+1]=ends[i][1-matchEnd];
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
            NXObject[] geometry=sketch.GetAllGeometry();
            if(geometry==null) throw new M2ModelException("UNSUPPORTED_PROFILE","sketch geometry unavailable");
            int activeCount=0;
            UFSession uf=UFSession.GetUFSession();
            foreach(NXObject item in geometry)
            {
                Curve curve=item as Curve;
                if(curve==null) continue;
                UFSket.ReferenceStatus status;
                uf.Sket.AskReferenceStatus(sketch.Tag,curve.Tag,out status);
                if(status==UFSket.ReferenceStatus.Reference) continue;
                if(status!=UFSket.ReferenceStatus.Active || !F21InPart(part,curve) || !IsAllowedSweepCurve(curve))
                    throw new M2ModelException("UNSUPPORTED_PROFILE","only active same-part Line, Arc, Ellipse or Spline profile geometry is supported");
                activeCount++;
            }
            if(activeCount==0)
                throw new M2ModelException("UNSUPPORTED_PROFILE","sketch has no active profile curves");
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

        private static bool IsLightSweepRecord(Map row)
        {
            object value;
            return row == null || (row.TryGetValue("light_record", out value) && Object.Equals(value, true));
        }

        private static Map ReadLightSweepDefinition(Part part, Feature feature, Body[] bodies)
        {
            string id = feature.JournalIdentifier;
            List<object> bodySummaries = new List<object>();
            int solidCount = 0;
            int sheetCount = 0;
            if (bodies != null)
            {
                foreach (Body body in bodies)
                {
                    if (body == null) continue;
                    bool isSolid = body.IsSolidBody;
                    bool isSheet = body.IsSheetBody;
                    if (isSolid) solidCount++;
                    if (isSheet) sheetCount++;
                    Face[] faces = body.GetFaces();
                    Edge[] edges = body.GetEdges();
                    bodySummaries.Add(new Map {
                        { "is_solid", isSolid },
                        { "is_sheet", isSheet },
                        { "face_count", faces == null ? 0 : faces.Length },
                        { "edge_count", edges == null ? 0 : edges.Length }
                    });
                }
                bodySummaries.Sort(delegate(object a, object b) {
                    return String.CompareOrdinal(M2Json.CanonicalText(a), M2Json.CanonicalText(b));
                });
            }
            List<string> parentTypes = new List<string>();
            Feature[] parents = feature.GetParents();
            if (parents != null)
            {
                foreach (Feature parent in parents)
                    if (parent != null) parentTypes.Add(parent.FeatureType ?? String.Empty);
                parentTypes.Sort(StringComparer.Ordinal);
            }
            List<double> exprValues = new List<double>();
            Expression[] expressions = feature.GetExpressions();
            if (expressions != null)
            {
                foreach (Expression expr in expressions)
                    if (expr != null && Read.IsFinite(expr.Value)) exprValues.Add(expr.Value);
                exprValues.Sort();
            }
            string output = solidCount > 0 && sheetCount == 0 ? "solid"
                : sheetCount > 0 && solidCount == 0 ? "sheet" : "unknown";
            string primaryBodyId = null;
            if (bodies != null && bodies.Length == 1 && bodies[0] != null && !String.IsNullOrEmpty(bodies[0].JournalIdentifier))
                primaryBodyId = bodies[0].JournalIdentifier;
            return new Map {
                { "light_record", true },
                { "feature_id", id },
                { "feature_type", feature.FeatureType ?? String.Empty },
                { "body_id", primaryBodyId },
                { "profile_output", output },
                { "body_count", bodySummaries.Count },
                { "solid_count", solidCount },
                { "sheet_count", sheetCount },
                { "body_summaries", bodySummaries },
                { "parent_feature_types", parentTypes },
                { "expression_values", exprValues }
            };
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
                string id = feature.JournalIdentifier;
                if (String.IsNullOrEmpty(id) || result.ContainsKey(id))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", "Swept identity is missing or ambiguous");
                Body[] bodies = SimpleFeatureVerification.GetFeatureBodies(feature);
                Swept swept = feature as Swept;
                if (swept != null && bodies.Length == 1)
                {
                    try
                    {
                        result.Add(id, V2SweepFactory.ReadDiscoveredIsolated(Session.GetSession(), part, swept,
                            delegate { return Inventory(part); }));
                        continue;
                    }
                    catch (V2SweepFactory.ReadStateUnknownException ex)
                    { throw Profiles.AnalysisStateUnknown("Swept reader could not prove state restoration", ex); }
                    catch
                    {
                        // Newly unlocked sweeps (circle/arc/ellipse/spline/centered/sketch-path/closed/twist>90/boolean)
                        // fall back to a light read-only record.
                    }
                }
                result.Add(id, ReadLightSweepDefinition(part, feature, bodies));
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
            var curves = new Map(StringComparer.Ordinal);
            foreach (Map row in Read.BuildSpatialCurves(part, false))
            {
                string nativeType = row["native_type"] as string;
                if (!IsAllowedSweepCurveTypeName(nativeType)) continue;
                string id = (string)row["journal_id"];
                if (String.IsNullOrEmpty(id) || curves.ContainsKey(id)) continue;
                row.Remove("journal_id");
                row.Remove("v3_persistent_id");
                curves.Add(id, row);
            }
            var sketchCurves = new Map(StringComparer.Ordinal);
            foreach (Sketch sketch in part.Sketches.ToArray())
            {
                if (sketch == null) continue;
                NXObject[] members = sketch.GetAllGeometry();
                if (members == null) continue;
                foreach (NXObject member in members)
                {
                    Curve curve = member as Curve;
                    if (curve == null) continue;
                    string nativeType = curve.GetType().Name;
                    if (!IsAllowedSweepCurveTypeName(nativeType)) continue;
                    string id = curve.JournalIdentifier;
                    if (String.IsNullOrEmpty(id) || curves.ContainsKey(id) || sketchCurves.ContainsKey(id)) continue;
                    List<object> built = Read.BuildSketchGeometry(null, new NXObject[] { curve }, "mm");
                    if (built == null || built.Count == 0) continue;
                    Map row = built[0] as Map;
                    if (row == null) continue;
                    row["native_type"] = nativeType;
                    row.Remove("journal_id");
                    row.Remove("v3_persistent_id");
                    sketchCurves.Add(id, row);
                }
            }
            foreach (KeyValuePair<string, object> entry in definitions)
            {
                Map row = entry.Value as Map;
                if (IsLightSweepRecord(row))
                {
                    Map lightEvidence = null;
                    string lightBodyId = row == null ? null : row["body_id"] as string;
                    string lightOutput = row == null ? null : row["profile_output"] as string;
                    if (!String.IsNullOrEmpty(lightBodyId) && (lightOutput == "solid" || lightOutput == "sheet"))
                    {
                        try
                        {
                            Body lightOutputBody = Read.FindBody(part, lightBodyId);
                            lightEvidence = V2SweepGeometry.VerifyLight(part, lightOutputBody, lightOutput);
                        }
                        catch (V2SweepGeometry.CleanupException ex)
                        { throw Profiles.AnalysisStateUnknown("Swept persistence geometry cleanup failed", ex); }
                        catch (Exception ex)
                        { lightEvidence = new Map { { "status", "LIGHT_CHECK_SKIPPED" }, { "reason", ex.Message } }; }
                    }
                    Map lightSignature = new Map {
                        { "light_record", true },
                        { "feature_type", row == null ? null : row["feature_type"] },
                        { "profile_output", lightOutput },
                        { "body_count", row == null ? 0 : row["body_count"] },
                        { "solid_count", row == null ? 0 : row["solid_count"] },
                        { "sheet_count", row == null ? 0 : row["sheet_count"] },
                        { "body_summaries", row == null ? new List<object>() : row["body_summaries"] },
                        { "parent_feature_types", row == null ? new List<string>() : row["parent_feature_types"] },
                        { "expression_values", row == null ? new List<double>() : row["expression_values"] }
                    };
                    result.Add(entry.Key, new Map { { "signature", lightSignature }, { "sampled_output_geometry", lightEvidence } });
                    continue;
                }

                Map section = row["section_evidence"] as Map;
                Map guide = row["guide_evidence"] as Map;
                string fingerprint = section == null ? null : section["input_geometry_domain_fingerprint"] as string;
                string[] ids = row["path_curve_ids"] as string[];
                List<object> path = new List<object>();
                bool resolvedAll = ids != null && ids.Length > 0 && guide != null && !String.IsNullOrEmpty(fingerprint);
                if (resolvedAll)
                {
                    foreach (string id in ids)
                    {
                        object geometry;
                        if (curves.TryGetValue(id, out geometry) || sketchCurves.TryGetValue(id, out geometry))
                            path.Add(geometry);
                        else
                        {
                            resolvedAll = false;
                            break;
                        }
                    }
                }
                double[][] nativeStarts = guide == null ? null : guide["element_start_points_mm"] as double[][];
                double[][] nativeEnds = guide == null ? null : guide["element_end_points_mm"] as double[][];
                if (!resolvedAll || nativeStarts == null || nativeEnds == null ||
                    nativeStarts.Length != ids.Length || nativeEnds.Length != ids.Length)
                {
                    Feature fallbackFeature = Read.FindFeature(part, entry.Key);
                    Map fallbackRow = ReadLightSweepDefinition(part, fallbackFeature, SimpleFeatureVerification.GetFeatureBodies(fallbackFeature));
                    Map fallbackSignature = new Map {
                        { "light_record", true },
                        { "feature_type", fallbackRow["feature_type"] },
                        { "profile_output", fallbackRow["profile_output"] },
                        { "body_count", fallbackRow["body_count"] },
                        { "solid_count", fallbackRow["solid_count"] },
                        { "sheet_count", fallbackRow["sheet_count"] },
                        { "body_summaries", fallbackRow["body_summaries"] },
                        { "parent_feature_types", fallbackRow["parent_feature_types"] },
                        { "expression_values", fallbackRow["expression_values"] }
                    };
                    result.Add(entry.Key, new Map { { "signature", fallbackSignature }, { "sampled_output_geometry", null } });
                    continue;
                }
                List<object> starts = new List<object>(), ends = new List<object>();
                for (int i = 0; i < ids.Length; i++) { starts.Add(Read.NumberList(nativeStarts[i])); ends.Add(Read.NumberList(nativeEnds[i])); }
                Map geometryEvidence = null;
                string outputBodyId = row["body_id"] as string;
                string outputMode = row["profile_output"] as string;
                if (!String.IsNullOrEmpty(outputBodyId) && (outputMode == "solid" || outputMode == "sheet"))
                {
                    try
                    {
                        Body output = Read.FindBody(part, outputBodyId);
                        geometryEvidence = V2SweepGeometry.VerifyLight(part, output, outputMode);
                    }
                    catch (V2SweepGeometry.CleanupException ex)
                    { throw Profiles.AnalysisStateUnknown("Swept persistence geometry cleanup failed", ex); }
                    catch (Exception ex)
                    { geometryEvidence = new Map { { "status", "LIGHT_CHECK_SKIPPED" }, { "reason", ex.Message } }; }
                }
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
                result.Add(entry.Key, new Map { { "signature", signature }, { "sampled_output_geometry", geometryEvidence } });
            }
            return result;
        }

        internal static bool PersistentSweepsMatch(Dictionary<string, object> before, Dictionary<string, object> after, out List<object> identityMappings, out string reason)
        {
            identityMappings = new List<object>();
            reason = null;
            if (before.Count != after.Count) { reason = "Swept feature count changed"; return false; }
            List<string> beforeKeys = new List<string>(before.Keys);
            beforeKeys.Sort(StringComparer.Ordinal);
            List<string> afterKeys = new List<string>(after.Keys);
            afterKeys.Sort(StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (string sourceKey in beforeKeys)
            {
                object sourceSignature = ((Map)before[sourceKey])["signature"];
                int beforeCount = 0;
                foreach (string otherKey in beforeKeys)
                    if (Equivalent(sourceSignature, ((Map)before[otherKey])["signature"])) beforeCount++;
                int afterCount = 0;
                string match = null;
                foreach (string targetKey in afterKeys)
                {
                    if (!Equivalent(sourceSignature, ((Map)after[targetKey])["signature"])) continue;
                    afterCount++;
                    if (!used.Contains(targetKey))
                    {
                        if (match == null || String.Equals(targetKey, sourceKey, StringComparison.Ordinal))
                            match = targetKey;
                    }
                }
                var mapping = new Map { { "before_id", sourceKey } };
                identityMappings.Add(mapping);
                if (beforeCount == afterCount && match != null)
                {
                    used.Add(match);
                    mapping["after_id"] = match;
                    if (beforeCount > 1) mapping["signature_group_size"] = beforeCount;
                }
                else
                {
                    mapping["matching_before_count"] = beforeCount;
                    mapping["matching_after_count"] = afterCount;
                    reason = "Swept source or controls changed after reopen";
                }
            }
            return reason == null;
        }
    }
}
#endif
