using System.Text.Json;
using J=System.Text.Json.JsonElement;
using P=System.Numerics.Complex;

// Historical Water plot format. Work in map units, with double precision and
// a local (bottle-relative) queue. Never correct a missed gate or stop.
sealed record State(P At, double Angle, P[] Tail, double Hp=1)
{
    public double Length => Plot.Length(Tail);
}
sealed record Gate(P Center,double Radius,P[] Flight);
sealed record Step(string Op, string Id="", double Value=0);
sealed record Motion(State End,P[] Trail,int FlightAt=-1,int Gate=-1,double Minimum=1,P? Weakest=null);
sealed class Plot
{
    public readonly Dictionary<string,(P[] Path,double Raw)> Herbs=new();
    public readonly List<Gate> Gates=new();
    public readonly List<(string Name,P At)> Effects=new();
    public readonly List<double[]> Bones=new();
    readonly Dictionary<(int,int),List<double[]>> bins=new();
    public readonly double Bottle,Damage,Penalty,Salt;
    public static P Point(J j)=>new(j.GetProperty("x").GetDouble(),j.GetProperty("y").GetDouble());
    public static double Length(P[] path)
    {
        double s=0;
        for(int i=1;i<path.Length;i++) s+=P.Abs(path[i]-path[i-1]);
        return s;
    }
    public Plot(J data)
    {
        var constants=data.GetProperty("gameConstants");
        double Get(string k)=>constants.GetProperty(k).GetDouble();
        Bottle=Get("potionBottleRadius"); Damage=Get("strongDangerHealthPerDistance");
        Penalty=Get("strongDangerTeleportPenalty"); Salt=Get("sunMoonSaltDegreesPerGrain");
        if(Get("pathSpacingPhysics")!=.05 || Get("bezierCurveLengthResolution")!=200)
            throw new InvalidDataException("Unsupported path spacing");
        foreach(var herb in data.GetProperty("ingredients").EnumerateArray())
            if(!herb.GetProperty("teleports").GetBoolean())
                Herbs.Add(herb.GetProperty("id").GetString()!,(Sample(herb.GetProperty("path")),herb.GetProperty("preGrindPercent").GetDouble()));
        var map=data.GetProperty("potionBases").EnumerateArray().Single(x=>x.GetProperty("id").GetString()=="water");
        foreach(var obj in map.GetProperty("entities").EnumerateArray())
        {
            var p=Point(obj);
            switch(obj.GetProperty("entityType").GetString())
            {
                case "Vortex":
                    Gates.Add(new Gate(p,obj.GetProperty("radius").GetDouble(),
                        obj.TryGetProperty("teleportPath",out var curve) && curve.ValueKind==JsonValueKind.Array ? Sample(curve):[]));
                    break;
                case "PotionEffect": Effects.Add((obj.GetProperty("effect").GetString()!,p)); break;
                case "StrongDangerZonePart":
                    var rect=data.GetProperty("entityData").GetProperty("StrongDangerZonePart").GetProperty(obj.GetProperty("prefab").GetString()!);
                    double R(string k)=>rect.GetProperty(k).GetDouble();
                    var rot=P.FromPolarCoordinates(1,obj.GetProperty("angle").GetDouble()*Math.PI/180);
                    bool circle=rect.GetProperty("type").GetString()=="circular";
                    if(!circle)p+=rot*new P(R("offsetX"),R("offsetY"));
                    double[] bone=[p.Real,p.Imaginary,rot.Real,rot.Imaginary,circle?R("radius"):R("width")/2,circle?0:R("height")/2];
                    Bones.Add(bone);
                    double r=Bottle+bone[4]+bone[5];
                    for(int x=(int)Math.Floor(p.Real-r);x<=p.Real+r;x++)
                        for(int y=(int)Math.Floor(p.Imaginary-r);y<=p.Imaginary+r;y++)
                        {
                            if(!bins.TryGetValue((x,y),out var group)) bins[(x,y)]=group=[];
                            group.Add(bone);
                        }
                    break;
                case "ExperienceBonus": case "ForcefieldZonePart": break;
                default: throw new InvalidDataException("Unsupported Water zone");
            }
        }
    }

    // Estimate the old plot's cubic lengths first. Resample the resulting
    // polyline every .05, carrying the residual across cubic boundaries.
    static P[] Sample(J curve)
    {
        var result=new List<P>();
        double need=.05;
        foreach(var seg in curve.EnumerateArray())
        {
            var a=Point(seg.GetProperty("start"));var b=Point(seg.GetProperty("p1"));
            var c=Point(seg.GetProperty("p2"));var d=Point(seg.GetProperty("end"));
            P Eval(double t){double u=1-t;return a*(u*u*u)+b*(3*t*u*u)+c*(3*t*t*u)+d*(t*t*t);}
            var q=a;
            double arc=0;
            for(int i=1;i<=200;i++){var next=Eval(i/200d);arc+=(next-q).Magnitude;q=next;}
            if(result.Count==0)result.Add(a);
            int parts=(int)Math.Ceiling(10*arc);
            q=a;
            for(int i=1;i<=parts;i++)
            {
                var next=Eval((double)i/parts);
                double len=(next-q).Magnitude;
                while(len>=need)
                {
                    q+=(next-q)*(need/len);
                    result.Add(q); len-=need; need=.05;
                }
                need-=len; q=next;
            }
        }
        if(result.Count>0 && need<.05) result.Add(Point(curve[curve.GetArrayLength()-1].GetProperty("end")));
        return result.ToArray();
    }
    static (P[] front,P[] back) Split(P[] path,double distance,bool stir=false)
    {
        for(int i=1;i<path.Length;i++)
        {
            var delta=path[i]-path[i-1];
            double len=delta.Magnitude;
            if(distance>len || len==0){distance-=len;continue;}
            var at=path[i-1]+delta*(distance/len);
            var lead=new P[i+1];Array.Copy(path,lead,i);lead[i]=at;
            // In the original stir format the intersected edge is consumed.
            // Connect the new start directly to the next *following* sample.
            int first=stir?i+1:i;
            var tail=new P[path.Length-first+1];
            for(int j=first;j<path.Length;j++) tail[j-first+1]=path[j]-at;
            return (lead,tail);
        }
        return (path,[]);
    }

    public int AtGate(P at)
    {
        for(int i=0;i<Gates.Count;i++)
            if((at-Gates[i].Center).Magnitude<=Gates[i].Radius+Bottle)return i;
        return -1;
    }
    public bool InBone(P at)
    {
        if(!bins.TryGetValue(((int)Math.Floor(at.Real),(int)Math.Floor(at.Imaginary)),out var group))return false;
        foreach(var b in group)
        {
            double x=at.Real-b[0],y=at.Imaginary-b[1];
            if(b[5]==0){if(x*x+y*y<=Math.Pow(Bottle+b[4],2))return true;continue;}
            double dx=Math.Max(0,Math.Abs(x*b[2]+y*b[3])-b[4]);
            double dy=Math.Max(0,Math.Abs(y*b[2]-x*b[3])-b[5]);
            if(dx*dx+dy*dy<=Bottle*Bottle)return true;
        }
        return false;
    }
    public Motion Apply(State s,Step action)
    {
        var p=s.At;
        var v=action.Value;
        if(!double.IsFinite(v) || v<0)throw new InvalidDataException("Invalid amount");
        switch(action.Op)
        {
            case "add-ingredient":
                var herb=Herbs[action.Id];
                if(v>1)throw new InvalidDataException("Invalid grind");
                var prefix=Split(herb.Path,Length(herb.Path)*(herb.Raw+v*(1-herb.Raw))).front;
                var tip=s.Tail.LastOrDefault();
                var queue=s.Tail.Concat(prefix.Select(o=>tip+o)).ToArray();
                return new(s with{Tail=queue},[],Minimum:s.Hp);
            case "add-rotation-salt":
                double turn=Salt*v*(action.Id switch {"sun"=>-1,"moon"=>1,_=>throw new InvalidDataException("salt")});
                var rotation=P.FromPolarCoordinates(1,turn*Math.PI/180);
                return new(s with{Angle=Math.IEEERemainder(s.Angle+turn,360),Tail=s.Tail.Select(o=>o*rotation).ToArray()},[],Minimum:s.Hp);
            case "stir-cauldron":
                if(v==0 || s.Tail.Length<2)return new(s,[],Minimum:s.Hp);
                var (front,back)=Split(s.Tail,v,true);
                return Travel(s with{Tail=back},front.Select(o=>p+o).ToArray());
            case "pour-solvent":
                // The player's solvent marks are v0, translating the tail
                // without the newer game's rotation recovery.
                double actual=Math.Min(v,p.Magnitude);
                if(actual<=0)return new(s,[],Minimum:s.Hp);
                var radial=new P[(int)Math.Ceiling(actual/.05)+1];
                for(int i=0;i<radial.Length;i++)radial[i]=p*(1-Math.Min(i*.05,actual)/p.Magnitude);
                return Travel(s,radial);
            case "heat-vortex":
                int gate=AtGate(p);
                if(gate<0)return new(s,[],Minimum:s.Hp);
                var whirl=Gates[gate];
                var track=new List<P>();
                int launch=-1;
                const double frame=.19*2.5/60;
                while(v>0)
                {
                    var radius=(p-whirl.Center).Magnitude;
                    if(radius<.001)
                    {
                        if(whirl.Flight.Length!=0){launch=track.Count;track.AddRange(whirl.Flight.Select(o=>whirl.Center+o));}
                        break;
                    }
                    // One inward spiral update, then cap the chord by the frame travel.
                    double angle=2*Math.PI*radius;
                    double next=Math.Max(0,angle-frame);
                    double diff=(p-whirl.Center).Phase-angle;
                    double offset=Math.IEEERemainder(diff,Math.Tau)*57.29578*Math.PI/180;
                    var target=whirl.Center+P.FromPolarCoordinates(next/Math.Tau,next+offset);
                    var delta=target-p;double len=delta.Magnitude;
                    if(len<1e-12 || track.Count>100000)throw new InvalidDataException("Non-progressing heat");
                    var amount=Math.Min(len,frame);
                    var old=p;
                    p+=delta*(amount/len);track.Add(p);
                    double dx=p.Real-old.Real,dy=p.Imaginary-old.Imaginary;
                    v-=Math.Sqrt(dx*dx+dy*dy);
                }
                return Travel(s,track.ToArray(),launch,gate);
            default: throw new InvalidDataException(action.Op);
        }
    }
    Motion Travel(State s,P[] trail,int flight=-1,int gate=-1)
    {
        double hp=s.Hp,minimum=hp;
        var last=s.At;
        var lowest=last;
        bool danger=InBone(last);
        for(int i=0;i<trail.Length;i++)
        {
            var e=trail[i];bool inside=InBone(e);
            if(flight>=0 && i>=flight)
            {
                if(i==flight || i==trail.Length-1) hp=inside?hp-Penalty:1;
            }
            else
            {
                if(danger!=inside)
                {
                    var a=last;var b=e;
                    for(int k=0;k<4;k++)
                    {
                        var mid=(a+b)/2;
                        if(InBone(mid)==danger)a=mid;else b=mid;
                    }
                    hp=danger?hp-(a-last).Magnitude*Damage:1;
                    if(hp<minimum){minimum=hp;lowest=a;}
                    last=a;
                }
                hp=inside?hp-(e-last).Magnitude*Damage:1;
            }
            if(hp<minimum){minimum=hp;lowest=e;}
            last=e;danger=inside;
        }
        return new(s with {At=last,Hp=hp},trail,flight,gate,minimum,lowest);
    }
}
