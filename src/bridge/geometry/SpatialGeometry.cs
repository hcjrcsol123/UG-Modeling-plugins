using System;

namespace NxSketchMcp.M2
{
    // Pure world-coordinate geometry shared by the protocol validator and NX adapter.
    public sealed class F20SpatialGeometry
    {
        public string Type;
        public double[] Start, End, Through, Center, Normal, X, Y;
        public double Radius, StartRadians, SweepRadians;
        public double[][] Points;
        public double[] Parameters;
        public int Degree;
        public double Pitch, Turns, AxialHeight, ExpectedLength;
        public string Handedness;
        private static double[] Sub(double[] a,double[] b) { return new double[]{a[0]-b[0],a[1]-b[1],a[2]-b[2]}; }
        private static double Dot(double[] a,double[] b) { return a[0]*b[0]+a[1]*b[1]+a[2]*b[2]; }
        private static double[] Cross(double[] a,double[] b) { return new double[]{a[1]*b[2]-a[2]*b[1],a[2]*b[0]-a[0]*b[2],a[0]*b[1]-a[1]*b[0]}; }
        private static double Norm(double[] a) { return Math.Sqrt(Dot(a,a)); }
        private static double SafeNorm(double[] a)
        {
            double max=Math.Max(Math.Abs(a[0]),Math.Max(Math.Abs(a[1]),Math.Abs(a[2])));
            if(max==0.0) return 0.0;
            double s0=a[0]/max,s1=a[1]/max,s2=a[2]/max;
            return max*Math.Sqrt(s0*s0+s1*s1+s2*s2);
        }
        private static double[] Unit(double[] a) { double n=Norm(a); return new double[]{a[0]/n,a[1]/n,a[2]/n}; }
        private static void Vector(double[] a,string name,bool coordinate)
        {
            if(a==null || a.Length!=3) throw new ArgumentException(name+" must have three components");
            foreach(double v in a) if(Double.IsNaN(v)||Double.IsInfinity(v)||(coordinate && Math.Abs(v)>1e9)) throw new ArgumentException(name+" is outside the finite coordinate range");
        }
        private static double[] NormalizeOrReject(double[] v,string name)
        {
            Vector(v,name,false);
            double max=Math.Max(Math.Abs(v[0]),Math.Max(Math.Abs(v[1]),Math.Abs(v[2])));
            if(max==0.0) throw new ArgumentException(name+" length must be greater than 1e-9");
            double s0=v[0]/max,s1=v[1]/max,s2=v[2]/max;
            double scaledNorm=Math.Sqrt(s0*s0+s1*s1+s2*s2);
            double norm=max*scaledNorm;
            if(Double.IsNaN(norm) || !(norm>1e-9)) throw new ArgumentException(name+" length must be greater than 1e-9");
            if(!Double.IsInfinity(norm) && Math.Abs(norm-1.0)<=1e-12) return (double[])v.Clone();
            return new double[]{s0/scaledNorm,s1/scaledNorm,s2/scaledNorm};
        }
        private static double[] SynthesizeOrthogonalAxis(double[] normalUnit)
        {
            double[] r=Math.Abs(normalUnit[0])<0.9 ? new double[]{1.0,0.0,0.0} : new double[]{0.0,1.0,0.0};
            double d=Dot(r,normalUnit);
            double[] proj=new double[]{r[0]-d*normalUnit[0],r[1]-d*normalUnit[1],r[2]-d*normalUnit[2]};
            double n=SafeNorm(proj);
            return new double[]{proj[0]/n,proj[1]/n,proj[2]/n};
        }
        private static double[] OrthogonalizeXAxis(double[] rawX,double[] normalUnit)
        {
            Vector(rawX,"x_axis",false);
            double max=Math.Max(Math.Abs(rawX[0]),Math.Max(Math.Abs(rawX[1]),Math.Abs(rawX[2])));
            if(max==0.0) throw new ArgumentException("x_axis length must be greater than 1e-9");
            double[] scaledX=new double[]{rawX[0]/max,rawX[1]/max,rawX[2]/max};
            double scaledNorm=Math.Sqrt(Dot(scaledX,scaledX));
            double rawNorm=max*scaledNorm;
            if(Double.IsNaN(rawNorm) || !(rawNorm>1e-9)) throw new ArgumentException("x_axis length must be greater than 1e-9");
            double nDotN=Dot(normalUnit,normalUnit);
            double scaledDot=Dot(scaledX,normalUnit);
            double coeff=scaledDot/nDotN;
            double[] proj=new double[]{scaledX[0]-coeff*normalUnit[0],scaledX[1]-coeff*normalUnit[1],scaledX[2]-coeff*normalUnit[2]};
            double projNorm=SafeNorm(proj);
            if(Double.IsNaN(projNorm) || !(projNorm>1e-9*scaledNorm)) throw new ArgumentException("x_axis is collinear with normal");
            double rawDot=max*scaledDot;
            if(!Double.IsInfinity(rawNorm) && !Double.IsInfinity(rawDot) && Math.Abs(rawNorm-1.0)<=1e-12 && Math.Abs(rawDot)<=1e-12) return (double[])rawX.Clone();
            double reCoeff=Dot(proj,normalUnit)/nDotN;
            proj=new double[]{proj[0]-reCoeff*normalUnit[0],proj[1]-reCoeff*normalUnit[1],proj[2]-reCoeff*normalUnit[2]};
            projNorm=SafeNorm(proj);
            if(Double.IsNaN(projNorm) || !(projNorm>1e-9*scaledNorm)) throw new ArgumentException("x_axis is collinear with normal");
            return new double[]{proj[0]/projNorm,proj[1]/projNorm,proj[2]/projNorm};
        }
        private static void Empty(double[] a,string name) { if(a!=null) throw new ArgumentException(name+" conflicts with curve mode"); }
        private static void EmptyExtendedFields(M3SpatialCurveRequest r)
        {
            if(r.PointsMm!=null) throw new ArgumentException("points_mm conflicts with curve mode");
            if(r.Degree!=0) throw new ArgumentException("degree conflicts with curve mode");
            if(r.PitchMm!=0) throw new ArgumentException("pitch_mm conflicts with curve mode");
            if(r.Turns!=0) throw new ArgumentException("turns conflicts with curve mode");
            if(r.Handedness!=null) throw new ArgumentException("handedness conflicts with curve mode");
        }
        public double[] Point(double angle)
        {
            double c=Math.Cos(angle),s=Math.Sin(angle);
            return new double[]{Center[0]+Radius*(X[0]*c+Y[0]*s),Center[1]+Radius*(X[1]*c+Y[1]*s),Center[2]+Radius*(X[2]*c+Y[2]*s)};
        }
        public double[] HelixPoint(double u)
        {
            double sign=Handedness=="left" ? -1.0 : 1.0;
            double theta=sign*2.0*Math.PI*Turns*u;
            double c=Math.Cos(theta),s=Math.Sin(theta);
            double z=AxialHeight*u;
            return new double[]
            {
                Center[0]+z*Normal[0]+Radius*(c*X[0]+s*Y[0]),
                Center[1]+z*Normal[1]+Radius*(c*X[1]+s*Y[1]),
                Center[2]+z*Normal[2]+Radius*(c*X[2]+s*Y[2])
            };
        }
        public static F20SpatialGeometry FromRequest(M3SpatialCurveRequest r)
        {
            if(r==null || String.IsNullOrWhiteSpace(r.RevisionId)) throw new ArgumentException("spatial curve request and revision are required");
            F20SpatialGeometry g=new F20SpatialGeometry(); g.Type=r.CurveType;
            if(r.CurveType=="line" || (r.CurveType=="arc" && r.DefinitionMode=="three_points"))
            {
                if(r.CurveType=="line" && r.DefinitionMode!=null) throw new ArgumentException("line has no definition mode");
                EmptyExtendedFields(r);
                Vector(r.StartMm,"start_mm",true); Vector(r.EndMm,"end_mm",true); Empty(r.CenterMm,"center_mm"); Empty(r.Normal,"normal"); Empty(r.XAxis,"x_axis");
                if(r.RadiusMm!=0 || r.StartAngleDeg!=0 || r.EndAngleDeg!=0) throw new ArgumentException("unexpected circular parameters");
                g.Start=(double[])r.StartMm.Clone(); g.End=(double[])r.EndMm.Clone();
                double[] b=Sub(g.End,g.Start); if(Norm(b)<=1e-6) throw new ArgumentException("endpoints must differ by more than 1e-6 mm");
                if(r.CurveType=="line") { Empty(r.ThroughMm,"through_mm"); return g; }
                Vector(r.ThroughMm,"through_mm",true); g.Through=(double[])r.ThroughMm.Clone();
                double[] a=Sub(g.Through,g.Start), n=Cross(a,b); double na=Norm(a), nb=Norm(b), nn=Norm(n);
                if(na<=1e-6 || Norm(Sub(g.Through,g.End))<=1e-6 || nn<=1e-8*na*nb) throw new ArgumentException("three points are coincident or nearly collinear");
                double[] u=Cross(b,n),v=Cross(n,a); double denom=2*nn*nn;
                g.Center=new double[3]; for(int i=0;i<3;i++)g.Center[i]=g.Start[i]+(Dot(a,a)*u[i]+Dot(b,b)*v[i])/denom;
                Vector(g.Center,"computed center",true); g.Radius=Norm(Sub(g.Start,g.Center));
                if(!(g.Radius>1e-6 && g.Radius<=1e9)) throw new ArgumentException("computed radius is outside (1e-6,1e9] mm");
                g.Normal=Unit(n); g.X=Unit(Sub(g.Start,g.Center)); g.Y=Cross(g.Normal,g.X); g.StartRadians=0;
                double[] end=Sub(g.End,g.Center),middle=Sub(g.Through,g.Center);
                double endAngle=Math.Atan2(Dot(end,g.Y),Dot(end,g.X)); if(endAngle<=0)endAngle+=2*Math.PI;
                double midAngle=Math.Atan2(Dot(middle,g.Y),Dot(middle,g.X)); if(midAngle<=0)midAngle+=2*Math.PI;
                if(!(midAngle<endAngle && endAngle<2*Math.PI && endAngle>1e-7*Math.PI/180)) throw new ArgumentException("three-point arc is numerically degenerate");
                g.SweepRadians=endAngle; return g;
            }
            if(r.CurveType=="spline")
            {
                if(r.DefinitionMode!=null) throw new ArgumentException("spline has no definition mode");
                Empty(r.StartMm,"start_mm"); Empty(r.ThroughMm,"through_mm"); Empty(r.EndMm,"end_mm");
                Empty(r.CenterMm,"center_mm"); Empty(r.Normal,"normal"); Empty(r.XAxis,"x_axis");
                if(r.RadiusMm!=0 || r.StartAngleDeg!=0 || r.EndAngleDeg!=0 || r.PitchMm!=0 || r.Turns!=0 || r.Handedness!=null) throw new ArgumentException("unexpected non-spline parameters");
                if(r.PointsMm==null || r.PointsMm.Length<2 || r.PointsMm.Length>256) throw new ArgumentException("points_mm must contain between 2 and 256 points");
                int nPts=r.PointsMm.Length;
                g.Points=new double[nPts][];
                double[] cumLen=new double[nPts];
                for(int i=0;i<nPts;i++)
                {
                    Vector(r.PointsMm[i],"points_mm",true);
                    g.Points[i]=(double[])r.PointsMm[i].Clone();
                    if(i>0)
                    {
                        double seg=SafeNorm(Sub(g.Points[i],g.Points[i-1]));
                        if(Double.IsNaN(seg) || Double.IsInfinity(seg) || !(seg>1e-6)) throw new ArgumentException("consecutive spline points must differ by more than 1e-6 mm");
                        cumLen[i]=cumLen[i-1]+seg;
                    }
                }
                double totalLen=cumLen[nPts-1];
                if(Double.IsNaN(totalLen) || Double.IsInfinity(totalLen) || !(totalLen>0.0)) throw new ArgumentException("spline total chord length must be finite and positive");
                g.Parameters=new double[nPts];
                g.Parameters[0]=0.0;
                for(int i=1;i<nPts-1;i++) g.Parameters[i]=cumLen[i]/totalLen;
                g.Parameters[nPts-1]=1.0;
                for(int i=1;i<nPts;i++) if(Double.IsNaN(g.Parameters[i]) || !(g.Parameters[i]>g.Parameters[i-1])) throw new ArgumentException("spline chord-length parameters are not strictly increasing");
                int maxDeg=Math.Min(5,nPts-1);
                if(r.Degree==0) g.Degree=Math.Min(3,nPts-1);
                else if(r.Degree>=1 && r.Degree<=maxDeg) g.Degree=r.Degree;
                else throw new ArgumentException("spline degree must be in [1,"+maxDeg+"]");
                g.Start=(double[])g.Points[0].Clone();
                g.End=(double[])g.Points[nPts-1].Clone();
                g.ExpectedLength=totalLen;
                return g;
            }
            if(r.CurveType=="helix")
            {
                if(r.DefinitionMode!=null) throw new ArgumentException("helix has no definition mode");
                Empty(r.StartMm,"start_mm"); Empty(r.ThroughMm,"through_mm"); Empty(r.EndMm,"end_mm");
                if(r.StartAngleDeg!=0 || r.EndAngleDeg!=0 || r.PointsMm!=null || r.Degree!=0) throw new ArgumentException("unexpected non-helix parameters");
                Vector(r.CenterMm,"center_mm",true);
                g.Center=(double[])r.CenterMm.Clone();
                g.Normal=NormalizeOrReject(r.Normal,"normal");
                g.X=r.XAxis==null ? SynthesizeOrthogonalAxis(g.Normal) : OrthogonalizeXAxis(r.XAxis,g.Normal);
                g.Y=Cross(g.Normal,g.X);
                if(Double.IsNaN(r.RadiusMm)||Double.IsInfinity(r.RadiusMm)||!(r.RadiusMm>1e-6 && r.RadiusMm<=1e9)) throw new ArgumentException("radius must be in (1e-6,1e9] mm");
                if(Double.IsNaN(r.PitchMm)||Double.IsInfinity(r.PitchMm)||!(r.PitchMm>1e-6 && r.PitchMm<=1e9)) throw new ArgumentException("pitch_mm must be in (1e-6,1e9] mm");
                if(Double.IsNaN(r.Turns)||Double.IsInfinity(r.Turns)||!(r.Turns>0.0 && r.Turns<=200.0)) throw new ArgumentException("turns must be in (0,200]");
                double axialHeight=r.PitchMm*r.Turns;
                if(Double.IsNaN(axialHeight)||Double.IsInfinity(axialHeight)||!(axialHeight<=1e9)) throw new ArgumentException("helix axial height must be finite and <= 1e9 mm");
                if(r.Handedness==null || r.Handedness=="right") g.Handedness="right";
                else if(r.Handedness=="left") g.Handedness="left";
                else throw new ArgumentException("handedness must be 'right' or 'left'");
                g.Radius=r.RadiusMm;
                g.Pitch=r.PitchMm;
                g.Turns=r.Turns;
                g.AxialHeight=axialHeight;
                g.Degree=3;
                int count=Math.Max(4,Math.Min(4801,(int)Math.Ceiling(r.Turns*48.0)+1));
                g.Points=new double[count][];
                g.Parameters=new double[count];
                for(int i=0;i<count;i++)
                {
                    double u=(double)i/(count-1);
                    double[] pt=g.HelixPoint(u);
                    Vector(pt,"helix sample point",true);
                    if(i>0 && !(SafeNorm(Sub(pt,g.Points[i-1]))>1e-6)) throw new ArgumentException("helix sample points must differ by more than 1e-6 mm");
                    g.Parameters[i]=u;
                    g.Points[i]=pt;
                }
                g.Start=(double[])g.Points[0].Clone();
                g.End=(double[])g.Points[count-1].Clone();
                g.ExpectedLength=r.Turns*Math.Sqrt(Math.Pow(2.0*Math.PI*r.RadiusMm,2.0)+r.PitchMm*r.PitchMm);
                return g;
            }
            if(r.CurveType!="circle" && !(r.CurveType=="arc" && r.DefinitionMode=="center")) throw new ArgumentException("unsupported spatial curve mode");
            if(r.CurveType=="circle" && r.DefinitionMode!=null) throw new ArgumentException("circle has no definition mode");
            EmptyExtendedFields(r);
            Empty(r.StartMm,"start_mm"); Empty(r.ThroughMm,"through_mm"); Empty(r.EndMm,"end_mm");
            Vector(r.CenterMm,"center_mm",true);
            g.Center=(double[])r.CenterMm.Clone();
            g.Normal=NormalizeOrReject(r.Normal,"normal");
            g.X=r.CurveType=="circle" && r.XAxis==null ? SynthesizeOrthogonalAxis(g.Normal) : OrthogonalizeXAxis(r.XAxis,g.Normal);
            g.Y=Cross(g.Normal,g.X);
            if(Double.IsNaN(r.RadiusMm)||Double.IsInfinity(r.RadiusMm)||!(r.RadiusMm>1e-6 && r.RadiusMm<=1e9)) throw new ArgumentException("radius must be in (1e-6,1e9] mm");
            g.Radius=r.RadiusMm;
            if(r.CurveType=="circle")
            {
                if(r.StartAngleDeg!=0 || r.EndAngleDeg!=0) throw new ArgumentException("circle has no angles");
                g.StartRadians=0; g.SweepRadians=2*Math.PI;
            }
            else
            {
                double sweep=r.EndAngleDeg-r.StartAngleDeg;
                if(Double.IsNaN(sweep)||Double.IsInfinity(sweep)||Math.Abs(r.StartAngleDeg)>1e9||Math.Abs(r.EndAngleDeg)>1e9||!(Math.Abs(sweep)>1e-7 && Math.Abs(sweep)<360)) throw new ArgumentException("arc angles or signed sweep are outside the supported range");
                g.StartRadians=(r.StartAngleDeg%360)*Math.PI/180; g.SweepRadians=sweep*Math.PI/180;
            }
            g.Start=g.Point(g.StartRadians);g.End=g.Point(g.StartRadians+g.SweepRadians); return g;
        }
    }
}
