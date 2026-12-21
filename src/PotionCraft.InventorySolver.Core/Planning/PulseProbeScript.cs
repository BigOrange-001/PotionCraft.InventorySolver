using System;
using System.Globalization;
using System.IO;
using PotionCraftInventorySolver.Core.Model;
using PotionCraftInventorySolver.Core.Simulation;

namespace PotionCraftInventorySolver.Core.Planning;

// A diagnostic action sequence only. Never inserted into the route index.
public static class PulseProbeScript
{
    public static RecipeRouteLibrary.StoredRoute Parse(string line)
    {
        var f = line.Trim().Split('|');
        if (f.Length != 9 || f[0] != "Water" || f[1].Length == 0 || f[2] != "3")
            throw new InvalidDataException("Invalid pulse probe header");
        float Number(int i, float limit)
        {
            if (!float.TryParse(f[i], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ||
                !(n > 0 && n <= limit)) throw new InvalidDataException("Invalid pulse parameter");
            return n;
        }
        RecipeStep Add(int i) => new RecipeStep(f[i], f[i], Number(i+1,100)/100f, "", null,
            stirToEnd:false, queueOnly:true);
        return new RecipeRouteLibrary.StoredRoute(f[0], f[1], 3, false, new[]
        {
            Add(3), Add(5),
            new RecipeStep("", "", 0, "", null, RecipeAction.Stir, travelDistance:Number(7,100), stirToEnd:false),
            new RecipeStep("", "", 0, "", null, RecipeAction.VortexPulse,
                targetHeat:VortexPulsePhysics.Heat(Number(8,50))),
            new RecipeStep("", "", 0, "", null, RecipeAction.Stir, stirToEnd:true),
            new RecipeStep(f[1], "", 0, "", null, RecipeAction.Collect)
        });
    }
}
