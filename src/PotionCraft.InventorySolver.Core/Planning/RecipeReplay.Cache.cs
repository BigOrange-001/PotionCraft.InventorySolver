using System;
using System.Collections.Generic;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class RecipeReplay
{
    // Local to one stability screen. Different cadences and disturbed
    // controls often use the same immutable path. Reuse only the exact
    // operation on the same input object, including every float bit.
    internal sealed class ReplayCache
    {
        private sealed class PathEntry
        {
            internal readonly object Source;
            internal readonly int Parameter;
            internal readonly bool Rotation;
            internal readonly Polyline Result;
            internal PathEntry(object source, int parameter, bool rotation, Polyline result)
            { Source=source; Parameter=parameter; Rotation=rotation; Result=result; }
        }

        private readonly PathEntry?[] _grinds, _paths, _joins;
        private readonly object?[] _motions;
        internal readonly Action? Checkpoint;
        // At most 3 MiB of point/arc payload per active screen. Charge
        // references too, even if a prior slot already retains the path.
        private const int MaxPoints=262144;
        private int _points;
        internal ReplayCache(int count,Action? checkpoint)
        {
            Checkpoint=checkpoint;
            _grinds=new PathEntry?[count];
            _paths=new PathEntry?[count];
            _joins=new PathEntry?[count];
            _motions=new object?[count];
        }

        internal Polyline Grind(int index, IngredientPathProfile profile, float value) =>
            Apply(_grinds,index,profile,value,false);
        internal Polyline Rotate(int index, Polyline source, float degrees) =>
            Apply(_paths,index,source,degrees,true);
        internal Polyline Tail(int index, Polyline source, float distance) =>
            Apply(_paths,index,source,distance,false);

        private Polyline Apply(PathEntry?[] slots, int index, object source, float value, bool rotation)
        {
            int bits=BitConverter.SingleToInt32Bits(value);
            var cached=index<slots.Length ? Volatile.Read(ref slots[index]) : null;
            if (cached!=null && cached.Source==source && cached.Parameter==bits && cached.Rotation==rotation)
                return cached.Result;
            var result=source is IngredientPathProfile profile ? profile.AtGrind(value) :
                rotation ? ((Polyline)source).Rotate(value) : ((Polyline)source).TailRelative(value);
            // One nominal value per operation. Bound retained geometry even
            // on very long queues; every miss executes the original code.
            if (cached==null && index<slots.Length)
                Admit(slots,index,source,bits,rotation,result);
            return result;
        }

        internal Polyline Join(int index,List<Polyline> queue)
        {
            var cached=index<_joins.Length ? Volatile.Read(ref _joins[index]) : null;
            if (cached?.Source is Polyline[] parts && parts.Length==queue.Count)
            {
                int i=0;
                while (i<parts.Length && parts[i]==queue[i]) i++;
                if (i==parts.Length) return cached.Result;
            }
            var result=Polyline.JoinQueued(queue);
            if (cached==null && index<_joins.Length)
                Admit(_joins,index,queue.ToArray(),0,false,result);
            return result;
        }

        private bool Reserve(int count) =>
            Volatile.Read(ref _points)<MaxPoints && Interlocked.Add(ref _points,count)<=MaxPoints;

        private void Admit(PathEntry?[] slots,int index,object source,int parameter,bool rotation,Polyline result)
        {
            int count=result.Points.Count;
            if (source is Polyline path) count+=path.Points.Count;
            else if (source is Polyline[] parts) foreach (var part in parts) count+=part.Points.Count;
            if (Reserve(count))
                Interlocked.CompareExchange(ref slots[index],new PathEntry(source,parameter,rotation,result),null);
        }

        // A local control test changes one input at a time. Reuse a prior
        // transition only for bit-identical inputs on the same simulator.
        // A changed path, angle, health, heat or starting point forces full
        // simulation. No clock, phase or jitter probe uses this shortcut.
        private sealed class Motion<T> where T : struct
        {
            private readonly BrewingSimulator _simulator;
            private readonly object _subject;
            private readonly Point2 _start;
            private readonly float _angle, _health, _control;
            private int _swamp, _strong, _checks;
            internal T Result { get; private set; }
            internal Motion(BrewingSimulator simulator,object subject,Point2 start,float angle,float health,float control)
            {
                _simulator=simulator; _subject=subject; _start=start;
                _angle=angle; _health=health; _control=control;
                _swamp=simulator.SwampFrames;
                _strong=simulator.StrongIntervals;
            }

            internal Action Count(Action checkpoint) => () => { _checks++; checkpoint(); };

            internal void Publish(ref object? slot,T result)
            {
                _swamp=_simulator.SwampFrames-_swamp;
                _strong=_simulator.StrongIntervals-_strong;
                Result=result;
                Interlocked.CompareExchange(ref slot,this,null);
            }

            internal bool Matches(BrewingSimulator simulator,object subject,Point2 start,float angle,float health,float control)
            {
                static bool Same(float x,float y) => BitConverter.SingleToInt32Bits(x)==BitConverter.SingleToInt32Bits(y);
                return _simulator==simulator && _subject==subject && Same(_start.X,start.X) && Same(_start.Y,start.Y) &&
                    Same(_angle,angle) && Same(_health,health) && Same(_control,control);
            }

            internal void Repeat(Action? checkpoint)
            {
                // Preserve all of the searcher's cancellation and budget polls.
                for (int i=0;i<_checks;i++) checkpoint!.Invoke();
                _simulator.CountRepeatedMotion(_swamp,_strong);
            }
        }

        private bool Lookup<T>(int index,int unchanged,BrewingSimulator simulator,object subject,Point2 start,
            float angle,float health,float control,ref Action? checkpoint,out Motion<T>? motion) where T : struct
        {
            motion=null;
            if (index>=_motions.Length) return false;
            var cached=Volatile.Read(ref _motions[index]);
            if (cached is Motion<T> hit && hit.Matches(simulator,subject,start,angle,health,control))
            {
                hit.Repeat(checkpoint);
                motion=hit;
                return true;
            }
            if (cached==null && index<unchanged && Reserve(subject is Polyline p ? p.Points.Count : 0))
            {
                motion=new Motion<T>(simulator,subject,start,angle,health,control);
                if (checkpoint!=null) checkpoint=motion.Count(checkpoint);
            }
            return false;
        }

        internal TravelResult Vortex(int index,int unchanged,BrewingSimulator simulator,
            Point2 start,float angle,float health,VortexDefinition gate,float heat,Action? checkpoint)
        {
            if (Lookup<TravelResult>(index,unchanged,simulator,gate,start,angle,health,heat,ref checkpoint,out var motion))
                return motion!.Result;
            var result=simulator.SimulateVortex(gate,start,angle,health,heat,out _,checkpoint:checkpoint);
            motion?.Publish(ref _motions[index],result);
            return result;
        }

        internal StirResult Stroke(int index,int unchanged,BrewingSimulator simulator,PhysicsSettings physics,
            Point2 start,float angle,float health,Polyline path,in Polyline.StrokeView stroke,float control,Action? checkpoint)
        {
            if (Lookup<StirResult>(index,unchanged,simulator,path,start,angle,health,control,ref checkpoint,out var motion))
                return motion!.Result;
            var result=Stir(physics,simulator,start,stroke,angle,health,checkpoint);
            motion?.Publish(ref _motions[index],result);
            return result;
        }
    }
}
