using System;
using System.Threading;
using PotionCraftInventorySolver.Core.Geometry;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

public static partial class CompoundPlanner
{
    internal sealed partial class EffectTour
    {
        // On two different orders the same stir can be proposed from the
        // exact same exit. Memoize only the deterministic cold motion. A
        // slot never holds a path, a prefix, a price or a safety verdict.
        internal sealed class MotionCache
        {
            internal readonly WorldSnapshot World;
            internal readonly bool Vortex;
            private readonly Slot[] _slots;
            private struct Slot
            {
                internal int Busy;
                internal IngredientDefinition? Definition;
                internal Point2 At;
                internal float Angle, Health, Grind, Cut;
                internal StirResult Result;
            }

            internal MotionCache(WorldSnapshot world,bool vortex,int memoryMiB)
            {
                World=world;
                Vortex=vortex;
                // Below 1% of the compound budget, capped at 65536 slots.
                int count=1024;
                while (count<65536 && count<=memoryMiB*32L) count*=2;
                _slots=new Slot[count];
            }

            internal StirResult Stir(BrewingSimulator simulator,Stop p,Material item,
                in Polyline.StrokeView stroke,float grind,float cut,out bool reused)
            {
                var definition=item.Profile.Definition;
                var hash=HashCode.Combine(definition,p.At.X,p.At.Y,p.Angle,p.Health,grind,cut);
                ref var slot=ref _slots[hash&(_slots.Length-1)];
                // A collision or another worker writing this slot simply
                // costs another simulation. Never wait for another move.
                bool own=Interlocked.CompareExchange(ref slot.Busy,1,0)==0;
                try
                {
                    reused=own && slot.Definition==definition && slot.At.X==p.At.X &&
                        slot.At.Y==p.At.Y && slot.Angle==p.Angle && slot.Health==p.Health &&
                        slot.Grind==grind && slot.Cut==cut;
                    if (reused) return slot.Result;
                    var moved=RecipeReplay.Stir(World.Physics,simulator,p.At,stroke,p.Angle,p.Health,null);
                    if (own)
                    {
                        slot.Definition=definition;
                        slot.At=p.At;
                        slot.Health=p.Health;
                        slot.Angle=p.Angle;
                        slot.Grind=grind;
                        slot.Cut=cut;
                        slot.Result=moved;
                    }
                    return moved;
                }
                finally
                {
                    if (own) Volatile.Write(ref slot.Busy,0);
                }
            }
        }
    }
}
