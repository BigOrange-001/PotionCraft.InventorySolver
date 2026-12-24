using P=System.Numerics.Complex;

// A finite collection of witnesses, not a polygon fill or an impossibility
// test. Every child uses the same action integrator as the historical record.
static class Reach
{
    public static double[][] Explore(Plot plot, State initial)
    {
        var states=new List<State>{initial};
        var nodes=new List<double[]>();
        var seen=new HashSet<(int,int,int,int)>();
        var layer=new List<int>{0};
        // [x,y,remaining,hp,parent,action,command,depth,minimum,gate,flight]
        nodes.Add([initial.At.Real,initial.At.Imaginary,initial.Length,initial.Hp,-1,-1,0,0,initial.Hp,-1,0]);
        if(initial.Hp<=0)return nodes.ToArray();
        for(int depth=1;depth<=4 && layer.Count>0;depth++)
        {
            var next=new List<int>();
            foreach(int parent in layer)
            {
                var state=states[parent];
                void Offer(int kind,double amount)
                {
                    if(amount<1e-5)return;
                    string op=kind switch {0=>"pour-solvent",1=>"stir-cauldron",_=>"heat-vortex"};
                    var m=plot.Apply(state,new Step(op,"",amount));
                    var z=m.End;
                    if(m.Minimum<=0 || z.At.Magnitude>79.2 || m.Trail.Length==0 ||
                        m.Trail.Any(p=>p.Magnitude>79.2))return;
                    double left=z.Length;
                    if((z.At-state.At).Magnitude<1e-6 && Math.Abs(left-nodes[parent][2])<1e-6)return;
                    var key=((int)Math.Round(z.At.Real*5),(int)Math.Round(z.At.Imaginary*5),
                        (int)Math.Round(left*5),(int)Math.Round(z.Hp*10));
                    if(!seen.Add(key))return;
                    next.Add(states.Count);states.Add(z);
                    nodes.Add([z.At.Real,z.At.Imaginary,left,z.Hp,parent,kind,amount,depth,
                        Math.Min(nodes[parent][8],m.Minimum),plot.AtGate(z.At),m.FlightAt<0?0:1]);
                }
                var radius=state.At.Magnitude;
                int gate=plot.AtGate(state.At);
                if(nodes[parent][5]!=0 && radius>.001)
                {
                    int n=depth==1?16:5;
                    for(int j=1;j<=n;j++) Offer(0,j*radius/n);
                    if(gate>=0 || depth==1)
                        foreach(var pull in new[]{.24,.6,1.2,2.0})if(pull<radius)Offer(0,pull);
                }
                if(state.Tail.Length>1 && nodes[parent][5]!=1)
                {
                    double len=nodes[parent][2];
                    int n=depth==1?28:6;
                    for(int j=1;j<=n;j++)Offer(1,j*len/n);
                    if(depth==1)foreach(var dist in new[]{.12,.4,.8,1.5,2.5})if(dist<len)Offer(1,dist);
                }
                if(gate>=0)
                {
                    foreach(var turn in new[]{.2,.6,1.2,2.4,4.5,8,16,32})
                        Offer(2,turn);
                }
            }
            // Rotate through separated endpoints, retaining exits and both
            // sides of the gate. This only bounds exploratory work.
            layer=next.GroupBy(i=>((int)Math.Floor(nodes[i][0]/1.5),(int)Math.Floor(nodes[i][1]/1.5),
                nodes[i][9], nodes[i][10]))
                .Select(g=>g.OrderByDescending(i=>nodes[i][8]).ThenByDescending(i=>nodes[i][2]).First())
                .OrderByDescending(i=>nodes[i][10]).ThenByDescending(i=>nodes[i][9]>=0)
                .ThenBy(i=>(i*2654435761u)%2147483647u).Take(22).ToList();
        }
        return nodes.ToArray();
    }
}
